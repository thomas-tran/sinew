using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Processor;
using Sinew.Messaging;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>
/// Delivers the events of one partition while this instance owns it. Events start in partition order as slots become free. An event that
/// waits for a retry gives its slot back and later ones pass it, except, on an ordered subscription, events with its partition key. The
/// position that may be saved is always the one before the oldest unsettled event.
/// </summary>
#pragma warning disable CA1001 // Not disposed on purpose: a handler may settle after the pump ended, and none of these fields holds more than memory.
internal sealed class PartitionPump
#pragma warning restore CA1001
{
    private static readonly TimeSpan LongestTimer = TimeSpan.FromDays(40);

    private readonly ConsumerContext _context;
    private readonly Action<Exception> _faulted;

    // Protects the state of every held event and the fields up to _drained.
    private readonly Lock _gate = new();
    private readonly LinkedList<HeldEvent> _held = [];
    private CheckpointPosition? _accepted;
    private CheckpointPosition? _saved;
    private int _running;
    private bool _dispatching = true;
    private bool _closed;
    private TaskCompletionSource? _drained;

    private readonly SemaphoreSlim _window;
    private readonly Channel<bool> _work = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource _stopDispatching = new();
    private readonly CancellationTokenSource _handlers = new();
    private readonly Task _dispatcher;

    public PartitionPump(ConsumerContext context, string partition, Action<Exception> faulted)
    {
        _context = context;
        _faulted = faulted;
        Partition = partition;
        _window = new SemaphoreSlim(context.Options.MaxUnsettledEvents, context.Options.MaxUnsettledEvents);
        _dispatcher = Task.Run(() => DispatchAsync(_stopDispatching.Token));
    }

    private enum HeldState
    {
        Ready,
        Running,
        WaitingForRetry,
        Abandoned,
    }

    public string Partition { get; }

    /// <summary>Takes events in partition order. Waits while the partition holds as many unsettled events as it may.</summary>
    public async ValueTask AcceptAsync(IEnumerable<EventData> events, CancellationToken ct)
    {
        foreach (var data in events)
        {
            await _window.WaitAsync(ct).ConfigureAwait(false);
            lock (_gate)
            {
                var held = new HeldEvent(data, _accepted);
                held.Node = _held.AddLast(held);
                _accepted = CheckpointPosition.FromEvent(data);
            }

            _work.Writer.TryWrite(true);
        }
    }

    /// <summary>The position to save, or <see langword="null"/> when there is nothing new or the partition is no longer this pump's to save.</summary>
    public CheckpointPosition? UnsavedPosition()
    {
        lock (_gate)
        {
            var position = _held.First is { } oldest ? oldest.Value.Previous : _accepted;
            return _closed || position == _saved ? null : position;
        }
    }

    public void Saved(CheckpointPosition position)
    {
        lock (_gate)
        {
            _saved = position;
        }
    }

    /// <summary>The last event taken and how many taken events have not reached a handler, or <see langword="null"/> before the first event.</summary>
    public (long SequenceNumber, int Waiting)? Progress()
    {
        lock (_gate)
        {
            if (_accepted is not { } accepted)
            {
                return null;
            }

            var waiting = 0;
            foreach (var held in _held)
            {
                waiting += held is { State: HeldState.Ready, DeliveryCount: 1 } ? 1 : 0;
            }

            return (accepted.SequenceNumber, waiting);
        }
    }

    /// <summary>Starts no more handlers. The ones that run go on.</summary>
    public void StartNoMore()
    {
        lock (_gate)
        {
            _dispatching = false;
        }
    }

    /// <summary>Starts no more handlers and ends the loop that starts them.</summary>
    public async Task StopDispatchingAsync()
    {
        StartNoMore();
        await _stopDispatching.CancelAsync().ConfigureAwait(false);
        await _dispatcher.ConfigureAwait(false);
    }

    /// <summary>Completes when no handler runs and no event waits for the host to settle it.</summary>
    public Task DrainedAsync()
    {
        lock (_gate)
        {
            return _running == 0 ? Task.CompletedTask : (_drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    public Task CancelHandlersAsync() => _handlers.CancelAsync();

    /// <summary>Ends the pump because the partition is no longer read by it: nothing is saved any more and running handlers are cancelled.</summary>
    /// <returns>How many events were being handled.</returns>
    public async Task<int> CloseAsync()
    {
        int running;
        lock (_gate)
        {
            running = _closed ? 0 : _running;
            _closed = true;
        }

        await StopDispatchingAsync().ConfigureAwait(false);
        await CancelHandlersAsync().ConfigureAwait(false);
        return running;
    }

    private async Task DispatchAsync(CancellationToken stop)
    {
        try
        {
            while (await _work.Reader.WaitToReadAsync(stop).ConfigureAwait(false))
            {
                _work.Reader.TryRead(out _);
                while (Next(take: false) is not null)
                {
                    await _context.Slots.WaitAsync(stop).ConfigureAwait(false);
                    if (Next(take: true) is not { } held)
                    {
                        _context.Slots.Release();
                        break;
                    }

                    // Not awaited: the next event starts as soon as there is a slot. RunAsync does not throw.
                    _ = new Attempt(this, held).RunAsync();
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Stopping is the normal end of the loop.
        }
#pragma warning disable CA1031 // A dispatcher that ends delivers nothing more, so whatever ended it is reported and the host replaces the receiver.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _faulted(ex);
        }
    }

    /// <summary>The oldest event that may start now. With <paramref name="take"/> it counts as running from here on.</summary>
    private HeldEvent? Next(bool take)
    {
        lock (_gate)
        {
            if (!_dispatching)
            {
                return null;
            }

            HashSet<string>? blockedKeys = null;
            foreach (var held in _held)
            {
                if (held.State == HeldState.WaitingForRetry && _context.Ordered && held.PartitionKey is { } waiting)
                {
                    (blockedKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(waiting);
                }

                if (held.State != HeldState.Ready || (held.PartitionKey is { } key && blockedKeys?.Contains(key) == true))
                {
                    continue;
                }

                if (take)
                {
                    held.State = HeldState.Running;
                    _running++;
                }

                return held;
            }

            return null;
        }
    }

    private void Settled(HeldEvent held)
    {
        lock (_gate)
        {
            _held.Remove(held.Node!);
            StoppedRunning();
        }

        _window.Release();
        _context.Slots.Release();
    }

    private void Retry(HeldEvent held, TimeSpan delay)
    {
        lock (_gate)
        {
            held.DeliveryCount++;
            held.State = delay > TimeSpan.Zero ? HeldState.WaitingForRetry : HeldState.Ready;
            StoppedRunning();
        }

        _context.Slots.Release();
        if (delay > TimeSpan.Zero)
        {
            _ = MakeReadyAsync(held, delay);
        }
        else
        {
            _work.Writer.TryWrite(true);
        }
    }

    // The event stays unsettled, so the checkpoint stays behind it and the next owner of the partition gets it.
    private void Abandon(HeldEvent held)
    {
        lock (_gate)
        {
            held.State = HeldState.Abandoned;
            StoppedRunning();
        }

        _context.Slots.Release();
    }

    private void StoppedRunning()
    {
        if (--_running == 0)
        {
            _drained?.TrySetResult();
            _drained = null;
        }
    }

    private async Task MakeReadyAsync(HeldEvent held, TimeSpan delay)
    {
        try
        {
            for (var left = delay; left > TimeSpan.Zero; left -= LongestTimer)
            {
                await Task.Delay(left < LongestTimer ? left : LongestTimer, _context.Time, _stopDispatching.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_gate)
        {
            held.State = HeldState.Ready;
        }

        _work.Writer.TryWrite(true);
    }

    /// <summary>An event that is not settled, and the position before it.</summary>
    private sealed class HeldEvent(EventData data, CheckpointPosition? previous)
    {
        public EventData Data => data;

        public CheckpointPosition? Previous => previous;

        public string? PartitionKey { get; } = data.PartitionKey;

        public LinkedListNode<HeldEvent>? Node { get; set; }

        public HeldState State { get; set; }

        public int DeliveryCount { get; set; } = 1;
    }

    /// <summary>One delivery of an event to the sink. A retry is a new one, so a late settlement of an earlier delivery has no effect on it.</summary>
    private sealed class Attempt(PartitionPump pump, HeldEvent held) : IReceivedMessage
    {
        private readonly ConsumerContext _context = pump._context;
        private string? _messageId;
        private int _settled;

        public async Task RunAsync()
        {
            if (!EventMapping.TryToEnvelope(held.Data, pump.Partition, held.DeliveryCount, this, out var envelope, out var problem))
            {
                EventHubsLog.Unreadable(_context.Logger, _context.Entity, pump.Partition, held.Data.SequenceNumber, problem);
                _context.Telemetry.Unreadable(_context.Hub);
                pump.Settled(held);
                return;
            }

            _messageId = envelope!.NativeMessageId;
            SettlementDecision decision;
            try
            {
                decision = await _context.Sink.OnMessageAsync(envelope, pump._handlers.Token).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A sink that throws failed before settling: the event is delivered again, as after a crash.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Failed(ex);
                return;
            }

            if (decision.Kind != SettlementKind.Deferred && TryWinSettlement())
            {
                Apply(decision);
            }
        }

        public ValueTask CompleteAsync(CancellationToken ct) => SettleAsync(SettlementDecision.Complete, ct);

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => SettleAsync(SettlementDecision.RetryLater(delay), ct);

        public ValueTask RejectAsync(string reason, CancellationToken ct) => SettleAsync(SettlementDecision.Reject(reason), ct);

        // A partition is owned, not an event, and the client keeps the ownership by itself.
        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;

        public ValueTask SettleAsync(SettlementDecision decision, CancellationToken ct)
        {
            if (decision.Kind == SettlementKind.Deferred)
            {
                throw new ArgumentException($"A {decision.Kind} decision does not settle the message; give Complete, RetryLater or Reject.", nameof(decision));
            }

            ct.ThrowIfCancellationRequested();
            if (!TryWinSettlement())
            {
                throw new InvalidOperationException("The message was already settled.");
            }

            Apply(decision);
            return default;
        }

        private bool TryWinSettlement() => Interlocked.Exchange(ref _settled, 1) == 0;

        private void Failed(Exception ex)
        {
            if (!TryWinSettlement())
            {
                return;
            }

            if (pump._handlers.IsCancellationRequested)
            {
                pump.Abandon(held);
                return;
            }

            EventHubsLog.SinkFailed(_context.Logger, ex, _context.Entity, pump.Partition, held.Data.SequenceNumber, LogText.Quote(_messageId));
            pump.Retry(held, _context.Options.HandlerFailureDelay);
        }

        private void Apply(SettlementDecision decision)
        {
            if (decision.Kind == SettlementKind.RetryLater)
            {
                pump.Retry(held, decision.Delay ?? TimeSpan.Zero);
                return;
            }

            if (decision.Kind == SettlementKind.Reject)
            {
                EventHubsLog.Rejected(_context.Logger, _context.Entity, pump.Partition, held.Data.SequenceNumber, LogText.Quote(_messageId), decision.Reason ?? "Rejected");
            }

            pump.Settled(held);
        }
    }
}
