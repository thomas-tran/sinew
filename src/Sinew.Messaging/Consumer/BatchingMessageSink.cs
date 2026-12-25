using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

/// <summary>Settings of a batch subscription. Passed to <see cref="SinewMessagingBuilder.SubscribeBatch{T}"/>.</summary>
public sealed class BatchOptions
{
    /// <summary>The most messages in one batch. A batch is closed as soon as it holds this many. Default 100.</summary>
    public int MaxSize { get; set; } = 100;

    /// <summary>
    /// The longest a message waits for its batch to fill. The wait counts from the first message of the batch, so it is the most latency
    /// batching adds to any message. Default one second.
    /// </summary>
    public TimeSpan MaxWait { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The most batches handled at the same time. The receiver holds <see cref="MaxSize"/> times this many messages, so with 1 the
    /// next batch cannot start filling until the current one has finished. Default 1.
    /// </summary>
    public int MaxConcurrentBatches { get; set; } = 1;

    /// <summary>
    /// What a failing batch does. <see langword="true"/> (the default) rolls it back and runs each message alone, so only the message
    /// that fails is retried or rejected. <see langword="false"/> gives every message the same failure. See <see cref="MessageConsumer.OnBatchAsync"/>.
    /// </summary>
    public bool IsolateFailures { get; set; } = true;

    /// <summary>
    /// How often the lease of every message held for a batch is extended, from the moment the message arrives until its batch is
    /// settled. Set it well below the broker's lock duration. Default 10 seconds.
    /// </summary>
    public TimeSpan LeaseRenewInterval { get; set; } = TimeSpan.FromSeconds(10);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxSize, 1, nameof(MaxSize));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(MaxWait, TimeSpan.Zero, nameof(MaxWait));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxConcurrentBatches, 1, nameof(MaxConcurrentBatches));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LeaseRenewInterval, TimeSpan.Zero, nameof(LeaseRenewInterval));
    }
}

/// <summary>
/// Turns the transport's one-message calls into batches. Each call waits until its message's batch has been handled and then returns that
/// message's own decision, so the transport settles per message and needs no batch support. A batch is closed by size or by time, and
/// holds messages of one tenant only, because a handler runs with one tenant's caller identity. While a message waits or its batch runs
/// its lease is renewed. The receiver must be allowed to hold <see cref="BatchOptions.MaxSize"/> times
/// <see cref="BatchOptions.MaxConcurrentBatches"/> messages at once, or a batch could never fill.
/// </summary>
#pragma warning disable CA1001 // SemaphoreSlim allocates a wait handle only when AvailableWaitHandle is read, which nothing here does, so there is nothing to dispose. Receivers do not dispose sinks.
internal sealed class BatchingMessageSink : IMessageSink
#pragma warning restore CA1001
{
    // Messages the wire profile cannot read have no tenant. They share one bucket and the consumer rejects them there.
    private const string UnreadableTenant = "unreadable";

    private readonly MessageConsumer _consumer;
    private readonly IWireProfile _profile;
    private readonly BatchOptions _options;
    private readonly TimeProvider _time;
    private readonly string _name;
    private readonly MessagingTelemetry _telemetry;
    private readonly LeaseKeeper _leases;
    private readonly SemaphoreSlim _slots;

    // Protects _open and the Items of every open batch. A batch leaves _open under this lock before it is flushed, so no message is
    // added to a batch that has been handed to the consumer.
    private readonly object _gate = new();
    private readonly Dictionary<string, OpenBatch> _open = new(StringComparer.Ordinal);
    private int _waiting;

    public BatchingMessageSink(MessageConsumer consumer, IWireProfile profile, BatchOptions options, TimeProvider time, string name, IMeterFactory? meterFactory = null, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentException.ThrowIfNullOrEmpty(name);
        options.Validate();
        _consumer = consumer;
        _profile = profile;
        _options = options;
        _time = time;
        _name = name;
        _telemetry = new MessagingTelemetry(meterFactory);
        _leases = new LeaseKeeper(time, options.LeaseRenewInterval, logger, name);
        _slots = new SemaphoreSlim(options.MaxConcurrentBatches, options.MaxConcurrentBatches);
    }

    /// <summary>Batches that are closed and waiting for a free slot to run. For tests.</summary>
    internal int BatchesWaiting => Volatile.Read(ref _waiting);

    public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        // Tenants are compared as given; the prefix keeps a tenant that is literally named "unreadable" apart from the bucket for bad envelopes.
        var tenant = _profile.TryReadChecked(envelope, out var received, out _) ? "t:" + received.Header.Tenant : UnreadableTenant;
        var pending = new Pending(this, envelope, ct);
        OpenBatch? full = null;
        lock (_gate)
        {
            if (!_open.TryGetValue(tenant, out var open))
            {
                open = new OpenBatch(tenant, _time.GetTimestamp());
                var created = open;
                open.Timer = _time.CreateTimer(_ => OnTimer(created), null, _options.MaxWait, Timeout.InfiniteTimeSpan);
                _open[tenant] = open;
            }

            open.Items.Add(pending);
            pending.Batch = open;
            if (open.Items.Count >= _options.MaxSize)
            {
                _open.Remove(tenant);
                full = open;
            }
        }

        _leases.Add(envelope.Received);
        if (full is not null)
        {
            Flush(full, "size");
        }

        return WaitAsync(pending);
    }

    private async ValueTask<SettlementDecision> WaitAsync(Pending pending)
    {
        // A token that is cancelled while the message is still in an open batch takes it out, so a stopping receiver does not have its
        // message handled after the transport already considers it unfinished. A message already in a running batch cannot be taken
        // back; it is committed, and its redelivery is a duplicate for the inbox.
        using var registration = pending.Token.Register(static state => ((Pending)state!).Cancel(), pending);
        try
        {
            return await pending.Done.Task.ConfigureAwait(false);
        }
        finally
        {
            _leases.Remove(pending.Envelope.Received);
        }
    }

    private void Withdraw(Pending pending)
    {
        lock (_gate)
        {
            if (pending.Batch is { } batch && _open.TryGetValue(batch.Tenant, out var open) && ReferenceEquals(open, batch))
            {
                batch.Items.Remove(pending);
                if (batch.Items.Count == 0)
                {
                    batch.Timer?.Dispose();
                    _open.Remove(batch.Tenant);
                }
            }
        }
    }

    private void OnTimer(OpenBatch batch)
    {
        lock (_gate)
        {
            if (!_open.TryGetValue(batch.Tenant, out var open) || !ReferenceEquals(open, batch))
            {
                // Closed by size, or emptied by cancellation, between the timer firing and getting here.
                return;
            }

            _open.Remove(batch.Tenant);
        }

        Flush(batch, "time");
    }

    private void Flush(OpenBatch batch, string trigger)
    {
        batch.Timer?.Dispose();
        _telemetry.BatchClosed(_name, trigger, batch.Items.Count, _time.GetElapsedTime(batch.Started).TotalSeconds);
        _ = RunAsync(batch.Items.ToArray());
    }

    // Never throws: every outcome is delivered through the pending messages' tasks.
    private async Task RunAsync(Pending[] members)
    {
        // The batch stops when every member's token has been cancelled (the receiver is stopping), not when one is: a member that lost
        // its lease leaves a batch the others can still finish, and its message is redelivered.
        using var stop = new AllCancelled(members.Select(m => m.Token).ToArray());
        var token = stop.Token;
        Interlocked.Increment(ref _waiting);
        try
        {
            await _slots.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            foreach (var member in members)
            {
                member.Done.TrySetCanceled(token);
            }

            return;
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }

        try
        {
            // A member whose token was cancelled has already left; the rest are handled together.
            var live = members.Where(m => !m.Done.Task.IsCompleted).ToArray();
            if (live.Length == 0)
            {
                return;
            }

            var decisions = await _consumer.OnBatchAsync(live.Select(m => m.Envelope).ToArray(), token).ConfigureAwait(false);
            for (var i = 0; i < live.Length; i++)
            {
                live[i].Done.TrySetResult(decisions[i]);
            }
        }
        catch (OperationCanceledException)
        {
            foreach (var member in members)
            {
                member.Done.TrySetCanceled(token);
            }
        }
#pragma warning disable CA1031 // The failure goes to the receiver through each message's task: none is settled and the broker redelivers them.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            foreach (var member in members)
            {
                member.Done.TrySetException(ex);
            }
        }
        finally
        {
            _slots.Release();
        }
    }

    // Cancelled once every token it was given is cancelled. A token that cannot be cancelled keeps it from ever being cancelled.
    private sealed class AllCancelled : IDisposable
    {
        private readonly CancellationTokenSource _source = new();
        private readonly CancellationTokenRegistration[] _registrations;
        private int _remaining;

        public AllCancelled(CancellationToken[] tokens)
        {
            _remaining = tokens.Length;
            _registrations = new CancellationTokenRegistration[tokens.Length];
            for (var i = 0; i < tokens.Length; i++)
            {
                _registrations[i] = tokens[i].Register(static state => ((AllCancelled)state!).OneCancelled(), this);
            }
        }

        public CancellationToken Token => _source.Token;

        public void Dispose()
        {
            // The registrations go first: a callback that is running finishes before they are disposed, and none starts afterwards.
            foreach (var registration in _registrations)
            {
                registration.Dispose();
            }

            _source.Dispose();
        }

        private void OneCancelled()
        {
            if (Interlocked.Decrement(ref _remaining) == 0)
            {
                _source.Cancel();
            }
        }
    }

    private sealed class Pending(BatchingMessageSink owner, IncomingEnvelope envelope, CancellationToken token)
    {
        public IncomingEnvelope Envelope { get; } = envelope;

        public CancellationToken Token { get; } = token;

        public TaskCompletionSource<SettlementDecision> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public OpenBatch? Batch { get; set; }

        public void Cancel()
        {
            owner.Withdraw(this);
            Done.TrySetCanceled(Token);
        }
    }

    private sealed class OpenBatch(string tenant, long started)
    {
        public string Tenant { get; } = tenant;

        public long Started { get; } = started;

        public List<Pending> Items { get; } = [];

        public ITimer? Timer { get; set; }
    }
}
