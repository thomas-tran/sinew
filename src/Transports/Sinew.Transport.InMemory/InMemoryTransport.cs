using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Messaging;

namespace Sinew.Transport.InMemory;

/// <summary>Settings for <see cref="InMemoryTransport"/>.</summary>
public sealed class InMemoryTransportOptions
{
    /// <summary>The largest accepted message in bytes. Larger payloads are refused by the sender. At least 1.</summary>
    public int MaxMessageBytes { get; set; } = 1024 * 1024;
}

/// <summary>A message the receiver refused. Kept so tests can assert on refusals; a real broker would dead-letter it.</summary>
/// <param name="Headers">The headers as sent.</param>
/// <param name="Payload">The payload as sent.</param>
/// <param name="Reason">The reason code.</param>
/// <param name="Description">The description the settlement carried, or <see langword="null"/>.</param>
/// <param name="Properties">The properties the settlement carried, or <see langword="null"/>.</param>
public sealed record RejectedMessage(
    IReadOnlyDictionary<string, string> Headers,
    ReadOnlyMemory<byte> Payload,
    string Reason,
    string? Description = null,
    IReadOnlyDictionary<string, string>? Properties = null);

/// <summary>A settlement the receiver applied. Kept so tests can assert on what a consumer decided and the details it attached.</summary>
/// <param name="Headers">The headers of the message as sent.</param>
/// <param name="Kind">What was decided: <see cref="SettlementKind.Complete"/>, <see cref="SettlementKind.RetryLater"/> or <see cref="SettlementKind.Reject"/>.</param>
/// <param name="Delay">The redelivery delay, for <see cref="SettlementKind.RetryLater"/>.</param>
/// <param name="Reason">The reason code, for <see cref="SettlementKind.Reject"/>.</param>
/// <param name="Description">The description the settlement carried, or <see langword="null"/>.</param>
/// <param name="Properties">The properties the settlement carried, or <see langword="null"/>.</param>
public sealed record SettledMessage(
    IReadOnlyDictionary<string, string> Headers,
    SettlementKind Kind,
    TimeSpan? Delay,
    string? Reason,
    string? Description,
    IReadOnlyDictionary<string, string>? Properties)
{
    /// <summary>The destination the message was taken from.</summary>
    public string Source { get; init; } = "";
}

/// <summary>
/// An in-process transport for tests and local development. Each destination is a queue; receivers of one source compete
/// for its messages. Messages live in memory only: nothing survives the process. Delays use the supplied
/// <see cref="TimeProvider"/>, so a test that advances a fake clock controls redelivery.
/// </summary>
/// <remarks>
/// Not supported, and refused with <see cref="NotSupportedException"/>: topic patterns, and consumer modes other than
/// <see cref="ConsumerMode.Competing"/>. Declared capabilities are limited to what the conformance kit verifies.
/// <para>
/// Ordering: a queue serves an ordered subscription (<see cref="SubscriptionDescriptor.Ordered"/>) to one receiver only, and starting a
/// second receiver on it, ordered or not, fails with <see cref="InvalidOperationException"/>: competing receivers would split a key
/// between them. That is why the transport declares <see cref="OrderingModel.SingleActiveConsumer"/> and nothing finer. Messages reach
/// the sink in send order. When the sink throws for a message, the receiver takes nothing new until every delivery in flight has been
/// returned, so the messages that were queued behind the failed one come back in their original order and none overtakes it. This
/// waits for the slowest delivery in flight, including one of another key.
/// </para>
/// </remarks>
public sealed class InMemoryTransport : ITransport
{
    private readonly TimeProvider _time;
    private readonly InMemoryTransportOptions _options;
    private readonly object _queuesGate = new();
    private readonly Dictionary<string, MemoryQueue> _queues = new(StringComparer.Ordinal);
    private readonly object _rejectedGate = new();
    private readonly List<RejectedMessage> _rejected = [];
    private readonly List<SettledMessage> _settlements = [];
    private TaskCompletionSource _settlementAdded = NewSignal();
    private long _sequence;

    /// <summary>Creates a transport with its own, empty broker.</summary>
    /// <param name="name">The configured transport name.</param>
    /// <param name="time">The clock used for redelivery delays.</param>
    /// <param name="options">Settings; defaults when <see langword="null"/>.</param>
    public InMemoryTransport(string name, TimeProvider time, InMemoryTransportOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(time);
        Name = name;
        _time = time;
        _options = options ?? new InMemoryTransportOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.MaxMessageBytes, 1, nameof(options.MaxMessageBytes));
        Capabilities = new TransportCapabilities(
            SettlementModel.PerMessage, OrderingModel.SingleActiveConsumer, NativeDeduplication: false, DeduplicationWindow: null,
            NativeDelayedDelivery: false, MaxDelay: null, NativeDeadLetter: false, LeaseRenewal: false,
            MaxMessageBytes: _options.MaxMessageBytes, BrokerSideFiltering: false, PerKeyOrderingAcrossConsumers: false);
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public TransportCapabilities Capabilities { get; }

    /// <summary>The messages receivers refused, oldest first.</summary>
    public IReadOnlyList<RejectedMessage> Rejected
    {
        get
        {
            lock (_rejectedGate)
            {
                return _rejected.ToArray();
            }
        }
    }

    /// <summary>Every settlement a receiver applied, oldest first. Unlike a real broker this keeps the description and properties of each one.</summary>
    public IReadOnlyList<SettledMessage> Settlements
    {
        get
        {
            lock (_rejectedGate)
            {
                return _settlements.ToArray();
            }
        }
    }

    /// <summary>
    /// Waits until a receiver has settled a message that <paramref name="match"/> accepts, and returns that settlement. One that was
    /// recorded before the call counts. A consumer settles after its transaction committed, so what the handler wrote is visible then.
    /// </summary>
    /// <param name="match">Chooses the settlement, for example by <see cref="SettledMessage.Source"/>, <see cref="SettledMessage.Kind"/> or a header.</param>
    /// <param name="timeout">How long to wait on the system clock, not on the clock of this transport, so a test with a fake clock does not hang.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <returns>The first settlement that matches, oldest first.</returns>
    /// <exception cref="TimeoutException">No settlement matched in time. The message lists what was settled, without payloads.</exception>
    public async Task<SettledMessage> WaitForSettlementAsync(Func<SettledMessage, bool> match, TimeSpan timeout, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(match);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var seen = 0;
        while (true)
        {
            SettledMessage[] added;
            Task next;
            lock (_rejectedGate)
            {
                added = _settlements[seen..].ToArray();
                next = _settlementAdded.Task;
            }

            if (Array.Find(added, match.Invoke) is { } found)
            {
                return found;
            }

            seen += added.Length;
            try
            {
                await next.WaitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"No settlement matched within {timeout}. {DescribeSettlements()}");
            }
        }
    }

    /// <inheritdoc />
    public ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(route);
        ct.ThrowIfCancellationRequested();
        return new ValueTask<ITransportSender>(new Sender(this, GetQueue(route.Destination)));
    }

    /// <inheritdoc />
    public ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(sink);
        ct.ThrowIfCancellationRequested();
        if (subscription.Mode != ConsumerMode.Competing)
        {
            throw new NotSupportedException(
                $"The in-memory transport supports only {nameof(ConsumerMode.Competing)} subscriptions, not {subscription.Mode}. Use a broker adapter for that mode.");
        }

        if (subscription.TopicPatterns.Count > 0)
        {
            throw new NotSupportedException("The in-memory transport has no topics. Leave TopicPatterns empty and filter in the consumer.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(subscription.MaxInFlight, 1);
        return new ValueTask<IReceiver>(new Receiver(this, GetQueue(subscription.Source), sink, subscription.MaxInFlight, subscription.Ordered));
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => default;

    private MemoryQueue GetQueue(string name)
    {
        lock (_queuesGate)
        {
            if (!_queues.TryGetValue(name, out var queue))
            {
                queue = new MemoryQueue(name);
                _queues[name] = queue;
            }

            return queue;
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private string DescribeSettlements()
    {
        const int Shown = 20;
        var settlements = Settlements;
        if (settlements.Count == 0)
        {
            return "No message was settled.";
        }

        var last = settlements.TakeLast(Shown).Select(static m =>
            $"{m.Headers.GetValueOrDefault("ce_type", "a message with no type")} from '{m.Source}': {m.Kind}{(m.Reason is null ? "" : $" ({m.Reason})")}");
        return $"Settled so far: {settlements.Count}, the last {Math.Min(Shown, settlements.Count)} being {string.Join("; ", last)}.";
    }

    // One gate for both lists so a reader never sees a rejection without its settlement.
    private void Record(string source, Entry entry, SettlementDecision decision)
    {
        TaskCompletionSource waiting;
        lock (_rejectedGate)
        {
            _settlements.Add(new SettledMessage(entry.Headers, decision.Kind, decision.Delay, decision.Reason, decision.Description, decision.Properties) { Source = source });
            if (decision.Kind == SettlementKind.Reject)
            {
                _rejected.Add(new RejectedMessage(entry.Headers, entry.Payload, decision.Reason ?? "Rejected", decision.Description, decision.Properties));
            }

            waiting = _settlementAdded;
            _settlementAdded = NewSignal();
        }

        waiting.SetResult();
    }

    private sealed class Entry(long sequence, IReadOnlyDictionary<string, string> headers, byte[] payload, DateTimeOffset enqueuedAt)
    {
        public long Sequence { get; } = sequence;

        public IReadOnlyDictionary<string, string> Headers { get; } = headers;

        public byte[] Payload { get; } = payload;

        public DateTimeOffset EnqueuedAt { get; } = enqueuedAt;

        // The broker's native properties, kept so a wire profile that writes them can be tested without a real broker.
        public string? NativeMessageId { get; init; }

        public string? NativeCorrelationId { get; init; }

        public string? NativeSubject { get; init; }

        public string? NativeContentType { get; init; }

        public int Deliveries { get; set; }

        public DateTimeOffset VisibleAt { get; set; }

        public bool InFlight { get; set; }
    }

    /// <summary>One destination. The lock protects the entry list and every entry's state.</summary>
    private sealed class MemoryQueue(string name)
    {
        private readonly object _gate = new();
        private readonly List<Entry> _entries = [];
        private readonly List<SemaphoreSlim> _wakers = [];
        private bool _ordered;

        public string Name => name;

        public void Add(IEnumerable<Entry> entries)
        {
            lock (_gate)
            {
                _entries.AddRange(entries);
            }

            WakeAll();
        }

        public void Subscribe(SemaphoreSlim waker, bool ordered)
        {
            lock (_gate)
            {
                // One receiver serves an ordered queue and nothing else shares it: a second receiver would take part of a key's messages.
                if (_wakers.Count > 0 && (ordered || _ordered))
                {
                    throw new InvalidOperationException(
                        "An ordered subscription of the in-memory transport needs the queue to itself: the queue already has a receiver, or an ordered receiver holds it. Competing receivers would split an ordering key. Use one receiver, or a broker adapter with sessions or partitions.");
                }

                _ordered = ordered;
                _wakers.Add(waker);
            }
        }

        public void Unsubscribe(SemaphoreSlim waker)
        {
            lock (_gate)
            {
                _wakers.Remove(waker);
                if (_wakers.Count == 0)
                {
                    _ordered = false;
                }
            }
        }

        /// <summary>Takes the oldest visible entry, or reports when the next one becomes visible.</summary>
        public bool TryTake(DateTimeOffset now, out Entry? taken, out DateTimeOffset? nextVisibleAt)
        {
            lock (_gate)
            {
                taken = null;
                nextVisibleAt = null;
                foreach (var entry in _entries)
                {
                    if (entry.InFlight)
                    {
                        continue;
                    }

                    if (entry.VisibleAt <= now)
                    {
                        entry.InFlight = true;
                        entry.Deliveries++;
                        taken = entry;
                        return true;
                    }

                    nextVisibleAt = nextVisibleAt is { } current && current <= entry.VisibleAt ? current : entry.VisibleAt;
                }

                return false;
            }
        }

        public void Remove(Entry entry)
        {
            lock (_gate)
            {
                _entries.Remove(entry);
            }
        }

        /// <summary>Returns an entry to the queue at its original position, visible from <paramref name="visibleAt"/>.</summary>
        public void Return(Entry entry, DateTimeOffset visibleAt)
        {
            lock (_gate)
            {
                entry.InFlight = false;
                entry.VisibleAt = visibleAt;
            }

            WakeAll();
        }

        private void WakeAll()
        {
            SemaphoreSlim[] wakers;
            lock (_gate)
            {
                wakers = _wakers.ToArray();
            }

            foreach (var waker in wakers)
            {
                waker.Release();
            }
        }
    }

    private sealed class Sender(InMemoryTransport transport, MemoryQueue queue) : ITransportSender
    {
        public ValueTask SendBatchAsync(ReadOnlyMemory<OutgoingEnvelope> batch, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var span = batch.Span;
            var max = transport._options.MaxMessageBytes;
            foreach (var envelope in span)
            {
                if (envelope.Payload.Length > max)
                {
                    throw new ArgumentException(
                        $"Message {envelope.MessageId} has a {envelope.Payload.Length}-byte payload; the in-memory transport accepts at most {max}. Use a claim check for larger payloads (UseClaimCheck).",
                        nameof(batch));
                }
            }

            var now = transport._time.GetUtcNow();
            var entries = new List<Entry>(span.Length);
            foreach (var envelope in span)
            {
                // Copied so a caller that reuses its buffer cannot change a queued message.
                var entry = new Entry(
                    Interlocked.Increment(ref transport._sequence),
                    new Dictionary<string, string>(envelope.Headers, StringComparer.Ordinal),
                    envelope.Payload.ToArray(),
                    now)
                {
                    VisibleAt = now,
                    NativeMessageId = envelope.MessageId,
                    NativeCorrelationId = envelope.CorrelationId,
                    NativeSubject = envelope.Subject,
                    NativeContentType = envelope.ContentType,
                };
                entries.Add(entry);
            }

            queue.Add(entries);
            return default;
        }
    }

    private sealed class Receiver : IReceiver
    {
        private readonly InMemoryTransport _transport;
        private readonly MemoryQueue _queue;
        private readonly IMessageSink _sink;
        private readonly int _maxInFlight;
        private readonly bool _ordered;
        private readonly SemaphoreSlim _slots;
        private readonly SemaphoreSlim _rewound = new(0);
        private bool _rewinding;
        private readonly SemaphoreSlim _wake = new(0);
        private readonly CancellationTokenSource _stopFetching = new();
        private readonly CancellationTokenSource _handlers = new();
        private readonly object _gate = new();
        private readonly HashSet<Delivery> _inFlight = [];
        private Task? _pump;

        public Receiver(InMemoryTransport transport, MemoryQueue queue, IMessageSink sink, int maxInFlight, bool ordered)
        {
            _transport = transport;
            _queue = queue;
            _sink = sink;
            _maxInFlight = maxInFlight;
            _ordered = ordered;
            _slots = new SemaphoreSlim(maxInFlight, maxInFlight);
        }

        public ValueTask StartAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_pump is not null)
            {
                throw new InvalidOperationException("The receiver is already started.");
            }

            _queue.Subscribe(_wake, _ordered);
            _pump = Task.Run(() => PumpAsync(_stopFetching.Token), CancellationToken.None);
            return default;
        }

        public async ValueTask StopAsync(DrainOptions drain, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(drain);
            if (_pump is null)
            {
                return;
            }

            await _stopFetching.CancelAsync().ConfigureAwait(false);
            await _pump.ConfigureAwait(false);
            _queue.Unsubscribe(_wake);

            await DrainAsync(drain, ct).ConfigureAwait(false);
            await _handlers.CancelAsync().ConfigureAwait(false);
            _pump = null;
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync(new DrainOptions(TimeSpan.Zero), CancellationToken.None).ConfigureAwait(false);
        }

        private async Task DrainAsync(DrainOptions drain, CancellationToken ct)
        {
            using var expiry = new CancellationTokenSource(drain.Timeout, _transport._time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);
            var taken = 0;
            try
            {
                for (; taken < _maxInFlight; taken++)
                {
                    await _slots.WaitAsync(linked.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (expiry.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // Handlers did not finish in time: unfinished messages go back to the queue when asked to.
            }
            finally
            {
                // Put back what was taken: a stop that follows a cancelled one takes every slot again.
                if (taken > 0)
                {
                    _slots.Release(taken);
                }
            }

            Delivery[] unfinished;
            lock (_gate)
            {
                unfinished = _inFlight.ToArray();
            }

            foreach (var delivery in unfinished)
            {
                delivery.Abandon(drain.RetryUnfinished);
            }
        }

        private async Task PumpAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await _slots.WaitAsync(ct).ConfigureAwait(false);
                    var taken = await TakeAsync(ct).ConfigureAwait(false);
                    var delivery = new Delivery(this, taken);
                    lock (_gate)
                    {
                        _inFlight.Add(delivery);
                    }

                    _ = delivery.RunAsync(_sink, _handlers.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // Stopping: the slot taken before cancellation is released by whoever holds it.
            }
        }

        private async Task<Entry> TakeAsync(CancellationToken ct)
        {
            try
            {
                while (true)
                {
                    // After a sink failure nothing is taken until the deliveries in flight are back in the queue: taking the
                    // first message that returns could take a later message of a key before an earlier one has returned.
                    while (Volatile.Read(ref _rewinding))
                    {
                        await _rewound.WaitAsync(ct).ConfigureAwait(false);
                    }

                    var now = _transport._time.GetUtcNow();
                    if (_queue.TryTake(now, out var entry, out var nextVisibleAt))
                    {
                        return entry!;
                    }

                    ITimer? timer = null;
                    if (nextVisibleAt is { } at)
                    {
                        timer = _transport._time.CreateTimer(_ => _wake.Release(), null, at - now, Timeout.InfiniteTimeSpan);
                    }

                    try
                    {
                        await _wake.WaitAsync(ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        timer?.Dispose();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                _slots.Release();
                throw;
            }
        }

        private void Finished(Delivery delivery)
        {
            lock (_gate)
            {
                _inFlight.Remove(delivery);
                if (_rewinding && _inFlight.Count == 0)
                {
                    Volatile.Write(ref _rewinding, false);
                    _rewound.Release();
                }
            }

            _slots.Release();
        }

        private sealed class Delivery(Receiver receiver, Entry entry) : IReceivedMessage
        {
            private int _settled;

            public async Task RunAsync(IMessageSink sink, CancellationToken ct)
            {
                var envelope = new IncomingEnvelope
                {
                    Headers = entry.Headers,
                    Payload = entry.Payload,
                    DeliveryCount = entry.Deliveries,
                    EnqueuedAt = entry.EnqueuedAt,
                    NativeMessageId = entry.NativeMessageId,
                    NativeCorrelationId = entry.NativeCorrelationId,
                    NativeSubject = entry.NativeSubject,
                    NativeContentType = entry.NativeContentType,
                    Received = this,
                };

                SettlementDecision decision;
                try
                {
                    decision = await sink.OnMessageAsync(envelope, ct).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // A sink that throws failed before settling: redeliver, as a broker does when a consumer dies.
                    if (receiver._ordered)
                    {
                        lock (receiver._gate)
                        {
                            Volatile.Write(ref receiver._rewinding, true);
                        }
                    }

                    Settle(() => receiver._queue.Return(entry, receiver._transport._time.GetUtcNow()));
                    return;
                }

                if (decision.Kind == SettlementKind.Deferred)
                {
                    return;
                }

                if (decision.Kind is not (SettlementKind.Complete or SettlementKind.RetryLater or SettlementKind.Reject))
                {
                    throw new InvalidOperationException($"Unknown settlement kind {decision.Kind}.");
                }

                Settle(() => Apply(decision));
            }

            public ValueTask CompleteAsync(CancellationToken ct) => SettleAsync(SettlementDecision.Complete, ct);

            public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => SettleAsync(SettlementDecision.RetryLater(delay), ct);

            public ValueTask RejectAsync(string reason, CancellationToken ct) => SettleAsync(SettlementDecision.Reject(reason), ct);

            public ValueTask SettleAsync(SettlementDecision decision, CancellationToken ct)
            {
                if (decision.Kind is not (SettlementKind.Complete or SettlementKind.RetryLater or SettlementKind.Reject))
                {
                    throw new ArgumentException($"A {decision.Kind} decision does not settle the message; give Complete, RetryLater or Reject.", nameof(decision));
                }

                return SettleOnce(() => Apply(decision));
            }

            public ValueTask RenewLeaseAsync(CancellationToken ct) => default;

            public void Abandon(bool retry)
            {
                if (Interlocked.Exchange(ref _settled, 1) == 0)
                {
                    if (retry)
                    {
                        receiver._queue.Return(entry, receiver._transport._time.GetUtcNow());
                    }
                    else
                    {
                        receiver._queue.Remove(entry);
                    }

                    receiver.Finished(this);
                }
            }

            private ValueTask SettleOnce(Action apply)
            {
                if (Interlocked.Exchange(ref _settled, 1) != 0)
                {
                    throw new InvalidOperationException("The message was already settled.");
                }

                apply();
                receiver.Finished(this);
                return default;
            }

            private void Settle(Action apply)
            {
                if (Interlocked.Exchange(ref _settled, 1) == 0)
                {
                    apply();
                    receiver.Finished(this);
                }
            }

            private void Apply(SettlementDecision decision)
            {
                using var span = TransportActivities.StartSettle(receiver._transport.Name, entry.Headers, decision.Kind);
                receiver._transport.Record(receiver._queue.Name, entry, decision);
                switch (decision.Kind)
                {
                    case SettlementKind.Complete:
                    case SettlementKind.Reject:
                        receiver._queue.Remove(entry);
                        break;
                    default:
                        receiver._queue.Return(entry, receiver._transport._time.GetUtcNow() + (decision.Delay ?? TimeSpan.Zero));
                        break;
                }
            }
        }
    }
}
