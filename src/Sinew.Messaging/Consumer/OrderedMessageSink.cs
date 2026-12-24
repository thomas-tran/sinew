using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

/// <summary>
/// Thrown to the receiver for a message that was queued behind another message of its ordering key when that message failed to settle.
/// Nothing was handled, so the receiver leaves the message unsettled and the broker redelivers it. Running it instead would let it
/// overtake the message ahead, which the broker is about to redeliver.
/// </summary>
internal sealed class OrderedKeyInterruptedException(string message) : Exception(message);

/// <summary>
/// Handles the messages of one ordering key one at a time, in the order the transport delivered them to this process, and different keys
/// at the same time. A message the consumer wants retried is retried here, after its delay, while it still holds its key: handing it back
/// to the broker would let the next message of the key overtake it. The order is only as good as the transport's: it must deliver one key
/// to one receiver in order (see <see cref="OrderingModel"/>), and this sink adds the serialization the transport cannot see.
/// Messages without an ordering key are not serialized. The same key of two tenants is two keys.
/// <para>
/// When the consumer throws instead of deciding (its failure policy or store is down, or the call is cancelled) the message is not
/// settled and the broker redelivers it. Until then the key is held: its other messages are sent back unhandled, and the failed message
/// goes first when it returns. Without the hold, a message that arrives between the failure and the redelivery would run first. The hold
/// ends when the failed message returns or after the fault hold time, so a message that never returns (dead-lettered by the broker)
/// blocks its key for at most that long.
/// </para>
/// </summary>
internal sealed class OrderedMessageSink : IMessageSink
{
    private readonly IMessageSink _inner;
    private readonly IWireProfile _profile;
    private readonly TimeProvider _time;
    private readonly TimeSpan _fallbackDelay;
    private readonly string _name;
    private readonly MessagingTelemetry _telemetry;
    private readonly LeaseKeeper _leases;

    // Protects _lanes and every lane. A lane exists only while a message of its key is running or waiting.
    private readonly object _gate = new();
    private readonly Dictionary<string, Lane> _lanes = new(StringComparer.Ordinal);

    // Keys whose last holder threw: the message to wait for and when it failed. Under the same gate.
    private readonly Dictionary<string, (string MessageId, long At)> _faulted = new(StringComparer.Ordinal);
    private readonly TimeSpan _faultHold;

    // How many times each message was sent back unhandled, by key and message ID, and when last. The broker counts each of those as a
    // delivery, so the consumer is told the count without them. Under the same gate. A message that never returns (dead-lettered by
    // the broker) is forgotten after BounceMemory.
    private static readonly TimeSpan BounceMemory = TimeSpan.FromHours(1);
    private readonly Dictionary<string, (int Count, long At)> _bounced = new(StringComparer.Ordinal);

    public OrderedMessageSink(IMessageSink inner, IWireProfile profile, TimeProvider time, TimeSpan fallbackDelay, TimeSpan leaseRenewInterval, string name, IMeterFactory? meterFactory = null, ILogger? logger = null, TimeSpan? faultHold = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentException.ThrowIfNullOrEmpty(name);
        _inner = inner;
        _profile = profile;
        _time = time;
        _fallbackDelay = fallbackDelay;
        _faultHold = faultHold ?? TimeSpan.FromSeconds(30);
        _name = name;
        _telemetry = new MessagingTelemetry(meterFactory);
        _leases = new LeaseKeeper(time, leaseRenewInterval, logger, name);
    }

    /// <summary>Keys with a message running or waiting. For tests.</summary>
    internal int ActiveKeys
    {
        get
        {
            lock (_gate)
            {
                return _lanes.Count;
            }
        }
    }

    /// <summary>Messages sent back unhandled that this sink still remembers. For tests.</summary>
    internal int BouncedMessages
    {
        get
        {
            lock (_gate)
            {
                return _bounced.Count;
            }
        }
    }

    /// <summary>Keys held until a failed message returns. For tests.</summary>
    internal int FaultedKeys
    {
        get
        {
            lock (_gate)
            {
                return _faulted.Count;
            }
        }
    }

    public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        if (!_profile.TryRead(envelope, out var received, out _) || received.Header.OrderingKey is not { } orderingKey)
        {
            // Nothing to order by. An unreadable message is rejected by the consumer; it needs no place in a line.
            return _inner.OnMessageAsync(envelope, ct);
        }

        var key = (received.Header.Tenant ?? string.Empty) + "\n" + orderingKey;

        // The place in line is taken here, before the first await, so messages queue in the order the transport called. Taking it
        // later would let the scheduler reorder two calls that arrived one after the other.
        var ticket = Enter(key, received.Header.Id);
        return RunAsync(key, received.Header.Id, ticket, envelope, ct);
    }

    private Ticket Enter(string key, string messageId)
    {
        lock (_gate)
        {
            if (_faulted.TryGetValue(key, out var fault))
            {
                if (fault.MessageId == messageId || _time.GetElapsedTime(fault.At) >= _faultHold)
                {
                    // The failed message is back and goes first, or it is not coming back soon enough to keep waiting for.
                    _faulted.Remove(key);
                }
                else
                {
                    RecordBounce(key, messageId);
                    return new Ticket(this, null, queued: false, _time.GetTimestamp(), messageId) { Bounced = true };
                }
            }

            if (!_lanes.TryGetValue(key, out var lane))
            {
                lane = new Lane();
                _lanes[key] = lane;
                return new Ticket(this, lane, queued: false, _time.GetTimestamp(), messageId);
            }

            var ticket = new Ticket(this, lane, queued: true, _time.GetTimestamp(), messageId);
            lane.Waiting.AddLast(ticket.Node);
            return ticket;
        }
    }

    private async ValueTask<SettlementDecision> RunAsync(string key, string messageId, Ticket ticket, IncomingEnvelope envelope, CancellationToken ct)
    {
        if (ticket.Bounced)
        {
            _telemetry.OrderedInterrupted(_name);
            throw new OrderedKeyInterruptedException(
                "An earlier message of this ordering key failed to settle and has not come back yet, so this one was returned unhandled for the broker to redeliver after it.");
        }

        _leases.Add(envelope.Received);
        var holdsKey = false;
        try
        {
            if (ticket.Queued)
            {
                using var registration = ct.Register(static state => ((Ticket)state!).Cancel(), ticket);
                await ticket.Turn.Task.ConfigureAwait(false);
                _telemetry.OrderedWaited(_name, _time.GetElapsedTime(ticket.Enqueued).TotalSeconds);
            }

            holdsKey = true;
            var attempt = WithoutBounces(envelope, key, messageId);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var decision = await _inner.OnMessageAsync(attempt, ct).ConfigureAwait(false);
                if (decision.Kind != SettlementKind.RetryLater)
                {
                    holdsKey = false;
                    ForgetBounces(key, messageId);
                    Release(key, messageId, ticket.Lane!, interrupt: false);
                    return decision;
                }

                // Parked: the key stays held through the delay, so nothing behind this message runs before it succeeds or is rejected.
                _telemetry.OrderedRetried(_name);
                await Task.Delay(decision.Delay ?? _fallbackDelay, _time, ct).ConfigureAwait(false);
                attempt = WithDelivery(attempt, attempt.DeliveryCount + 1);
            }
        }
        catch when (holdsKey)
        {
            // The broker will redeliver this message, so the messages queued behind it must come back after it, not run now.
            holdsKey = false;
            Release(key, messageId, ticket.Lane!, interrupt: true);
            throw;
        }
        finally
        {
            _leases.Remove(envelope.Received);
        }
    }

    // Under the gate. Also forgets what is too old to matter.
    private void RecordBounce(string key, string messageId)
    {
        foreach (var stale in _bounced.Where(b => _time.GetElapsedTime(b.Value.At) >= BounceMemory).Select(b => b.Key).ToList())
        {
            _bounced.Remove(stale);
        }

        var id = key + "\n" + messageId;
        _bounced[id] = (_bounced.TryGetValue(id, out var seen) ? seen.Count + 1 : 1, _time.GetTimestamp());
    }

    // The broker counts each return of a message unhandled as a delivery. A failure policy that limits attempts must not, or a message
    // sent back a few times is rejected as RetriesExhausted before it has had its attempts. Never below the first delivery.
    private IncomingEnvelope WithoutBounces(IncomingEnvelope envelope, string key, string messageId)
    {
        int bounces;
        lock (_gate)
        {
            bounces = _bounced.TryGetValue(key + "\n" + messageId, out var seen) ? seen.Count : 0;
        }

        return bounces == 0 ? envelope : WithDelivery(envelope, Math.Max(1, envelope.DeliveryCount - bounces));
    }

    private void ForgetBounces(string key, string messageId)
    {
        lock (_gate)
        {
            _bounced.Remove(key + "\n" + messageId);
        }
    }

    // Passes the key to the next waiter, or frees it. With interrupt the waiters are sent back instead: the holder will be redelivered.
    private void Release(string key, string messageId, Lane lane, bool interrupt)
    {
        List<Ticket>? interrupted = null;
        lock (_gate)
        {
            if (interrupt)
            {
                foreach (var stale in _faulted.Where(f => _time.GetElapsedTime(f.Value.At) >= _faultHold).Select(f => f.Key).ToList())
                {
                    _faulted.Remove(stale);
                }

                _faulted[key] = (messageId, _time.GetTimestamp());
                interrupted = [];
                foreach (var waiting in lane.Waiting)
                {
                    interrupted.Add(waiting);
                    RecordBounce(key, waiting.MessageId);
                }

                lane.Waiting.Clear();
            }

            if (lane.Waiting.First is { } next)
            {
                lane.Waiting.RemoveFirst();
                next.Value.Turn.TrySetResult();
            }
            else
            {
                _lanes.Remove(key);
            }
        }

        if (interrupted is not null)
        {
            foreach (var ticket in interrupted)
            {
                _telemetry.OrderedInterrupted(_name);
                ticket.Turn.TrySetException(new OrderedKeyInterruptedException(
                    "A message ahead of this one in the same ordering key was not settled, so this one was returned unhandled for the broker to redeliver after it."));
            }
        }
    }

    private static IncomingEnvelope WithDelivery(IncomingEnvelope source, int deliveryCount) => new()
    {
        Headers = source.Headers,
        Payload = source.Payload,
        Partition = source.Partition,
        Offset = source.Offset,
        DeliveryCount = deliveryCount,
        EnqueuedAt = source.EnqueuedAt,
        NativeMessageId = source.NativeMessageId,
        NativeCorrelationId = source.NativeCorrelationId,
        NativeSubject = source.NativeSubject,
        NativeRoutingKey = source.NativeRoutingKey,
        NativeContentType = source.NativeContentType,
        Received = source.Received,
    };

    private sealed class Lane
    {
        public LinkedList<Ticket> Waiting { get; } = new();
    }

    private sealed class Ticket
    {
        private readonly OrderedMessageSink _owner;

        public Ticket(OrderedMessageSink owner, Lane? lane, bool queued, long enqueued, string messageId)
        {
            _owner = owner;
            MessageId = messageId;
            Lane = lane;
            Queued = queued;
            Enqueued = enqueued;
            Node = new LinkedListNode<Ticket>(this);
        }

        public Lane? Lane { get; }

        public string MessageId { get; }

        public bool Bounced { get; init; }

        public bool Queued { get; }

        public long Enqueued { get; }

        public LinkedListNode<Ticket> Node { get; }

        public TaskCompletionSource Turn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // A waiter whose token is cancelled leaves the line, so the key is not passed to a message that is no longer there.
        public void Cancel()
        {
            lock (_owner._gate)
            {
                if (Node.List is not null)
                {
                    Node.List.Remove(Node);
                }
            }

            Turn.TrySetCanceled();
        }
    }
}
