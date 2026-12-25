using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using Microsoft.Extensions.Logging;
using Sinew.Messaging;

namespace Sinew.Transport.AzureStorageQueues;

/// <summary>
/// Polls one queue and drives the sink. Backpressure is the slot count: a poll asks for at most as many messages as there are free
/// slots, and a slot is held from receive until settlement, so no more than MaxInFlight messages are leased at once and a leased
/// message never waits for a handler.
/// </summary>
internal sealed class StorageQueueReceiver : IFaultReportingReceiver, IBacklogReportingReceiver
{
    // The most one Get Messages call returns.
    private const int MaxBatch = 32;

    private readonly QueueClient _queue;
    private readonly IMessageSink _sink;
    private readonly int _maxInFlight;
    private readonly AzureStorageQueuesOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly StorageQueuesTelemetry _telemetry;
    private readonly ForeignMessageHider _hider;
    private readonly SemaphoreSlim _slots;
    private readonly CancellationTokenSource _stopFetching = new();
    private readonly CancellationTokenSource _handlers = new();

    // Protects _inFlight, the set drain walks to release unfinished messages.
    private readonly object _gate = new();
    private readonly HashSet<Delivery> _inFlight = [];
    private readonly TaskCompletionSource<Exception> _faulted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _pump;

    public StorageQueueReceiver(
        QueueClient queue, IMessageSink sink, int maxInFlight, AzureStorageQueuesOptions options, TimeProvider time,
        ILogger logger, StorageQueuesTelemetry telemetry, ForeignMessageHider hider)
    {
        _queue = queue;
        _sink = sink;
        _maxInFlight = maxInFlight;
        _options = options;
        _time = time;
        _logger = logger;
        _telemetry = telemetry;
        _hider = hider;
        _slots = new SemaphoreSlim(maxInFlight, maxInFlight);
    }

    /// <inheritdoc />
    /// <remarks>A failed poll is retried inside the loop and does not complete this. It completes only for a fault the loop cannot retry.</remarks>
    public Task<Exception> Faulted => _faulted.Task;

    /// <inheritdoc />
    /// <remarks>The service's approximate message count: it includes messages that are leased to a handler and not yet deleted, and it lags.</remarks>
    public async ValueTask<long?> GetBacklogAsync(CancellationToken ct) =>
        (await _queue.GetPropertiesAsync(ct).ConfigureAwait(false)).Value.ApproximateMessagesCount;

    private TimeSpan RenewInterval => _options.VisibilityTimeout / 2;

    public ValueTask StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_pump is not null)
        {
            throw new InvalidOperationException("The receiver is already started.");
        }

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

        var finished = await WaitForHandlersAsync(drain.Timeout, ct).ConfigureAwait(false);
        if (!finished)
        {
            await _handlers.CancelAsync().ConfigureAwait(false);
        }

        Delivery[] unfinished;
        lock (_gate)
        {
            unfinished = [.. _inFlight];
        }

        foreach (var delivery in unfinished)
        {
            await delivery.AbandonAsync(drain.RetryUnfinished).ConfigureAwait(false);
        }

        // Cleared last, so that a stop cancelled during the drain is finished by the next one or by dispose.
        _pump = null;
    }

    public async ValueTask DisposeAsync() =>
        await StopAsync(new DrainOptions(TimeSpan.Zero), CancellationToken.None).ConfigureAwait(false);

    /// <summary>Takes every slot, which only succeeds when no handler holds one. False when <paramref name="timeout"/> passes first.</summary>
    private async Task<bool> WaitForHandlersAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var expiry = new CancellationTokenSource(timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);
        var taken = 0;
        try
        {
            for (; taken < _maxInFlight; taken++)
            {
                await _slots.WaitAsync(linked.Token).ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException) when (expiry.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            // Put back what was taken: a stop that follows a cancelled one takes every slot again.
            if (taken > 0)
            {
                _slots.Release(taken);
            }
        }
    }

    private async Task PumpAsync(CancellationToken ct)
    {
        var idle = _options.MinPollInterval;
        var failureBackoff = _options.MinPollInterval;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var wanted = await AcquireSlotsAsync(ct).ConfigureAwait(false);
                QueueMessage[] messages;
                try
                {
                    messages = (await _queue.ReceiveMessagesAsync(wanted, _options.VisibilityTimeout, ct).ConfigureAwait(false)).Value;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    _slots.Release(wanted);
                    throw;
                }
#pragma warning disable CA1031 // A failed poll (throttling, network, a missing queue) is retried with backoff; the loop must outlive it.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    _slots.Release(wanted);
                    StorageQueuesLog.PollFailed(_logger, ex, _queue.Name);
                    await Task.Delay(failureBackoff, _time, ct).ConfigureAwait(false);
                    failureBackoff = Double(failureBackoff);
                    continue;
                }

                failureBackoff = _options.MinPollInterval;
                if (messages.Length < wanted)
                {
                    _slots.Release(wanted - messages.Length);
                }

                foreach (var message in messages)
                {
                    await StartAsync(message, ct).ConfigureAwait(false);
                }

                if (messages.Length == 0)
                {
                    await Task.Delay(idle, _time, ct).ConfigureAwait(false);
                    idle = Double(idle);
                }
                else
                {
                    idle = _options.MinPollInterval;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping is the normal end of the loop.
        }
#pragma warning disable CA1031 // The loop is dead either way; the host is told so it can replace this receiver.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            StorageQueuesLog.PumpFaulted(_logger, ex, _queue.Name);
            _faulted.TrySetResult(ex);
        }
    }

    private TimeSpan Double(TimeSpan interval) => TimeSpan.FromTicks(Math.Min(interval.Ticks * 2, _options.MaxPollInterval.Ticks));

    /// <summary>Waits for one free slot, then takes as many more as are free, up to one batch.</summary>
    private async Task<int> AcquireSlotsAsync(CancellationToken ct)
    {
        await _slots.WaitAsync(ct).ConfigureAwait(false);
        var taken = 1;
        while (taken < MaxBatch && _slots.Wait(0, CancellationToken.None))
        {
            taken++;
        }

        return taken;
    }

    private async Task StartAsync(QueueMessage message, CancellationToken ct)
    {
        if (!MessageFrame.TryDecode(message.Body.ToMemory(), out var headers, out var payload, out var error))
        {
            await _hider.HideAsync(_queue, message, error, ct).ConfigureAwait(false);
            _slots.Release();
            return;
        }

        var delivery = new Delivery(this, message, headers, payload);
        lock (_gate)
        {
            _inFlight.Add(delivery);
        }

        // Not awaited: the pump goes back to polling while handlers run. RunAsync does not throw.
        _ = delivery.RunAsync();
    }

    private void Finished(Delivery delivery)
    {
        lock (_gate)
        {
            _inFlight.Remove(delivery);
        }

        delivery.Dispose();
        _slots.Release();
    }

    /// <summary>
    /// One leased message. Every path that settles it (a decision, a host call, a drain, a failed handler) first wins
    /// <see cref="_settled"/>, so exactly one of them acts and <see cref="StorageQueueReceiver.Finished"/> runs once.
    /// </summary>
    private sealed class Delivery : IReceivedMessage, IDisposable
    {
        private readonly StorageQueueReceiver _receiver;
        private readonly QueueMessage _message;
        private readonly IncomingEnvelope _envelope;
        private readonly CancellationTokenSource _handlerCts;
        private readonly CancellationTokenSource _renewCts = new();

        // Serialises renewals and the settlement call. Every renewal returns a new pop receipt and only the latest one is valid,
        // so a settlement that raced a renewal would use a stale receipt and fail.
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly DateTimeOffset _started;
        private string _popReceipt;
        private DateTimeOffset _renewedAt;
        private Task _renewal = Task.CompletedTask;
        private int _settled;
        private int _leaseLost;

        public Delivery(StorageQueueReceiver receiver, QueueMessage message, IReadOnlyDictionary<string, string> headers, ReadOnlyMemory<byte> payload)
        {
            _receiver = receiver;
            _message = message;
            _popReceipt = message.PopReceipt;
            _started = _renewedAt = receiver._time.GetUtcNow();
            _handlerCts = CancellationTokenSource.CreateLinkedTokenSource(receiver._handlers.Token);
            _envelope = new IncomingEnvelope
            {
                Headers = headers,
                Payload = payload,
                DeliveryCount = (int)Math.Min(message.DequeueCount, int.MaxValue),
                EnqueuedAt = message.InsertedOn,
                Received = this,
            };
        }

        private string MessageId => _message.MessageId;

        private string QueueName => _receiver._queue.Name;

        public async Task RunAsync()
        {
            _renewal = RenewLoopAsync(_renewCts.Token);
            SettlementDecision decision;
            try
            {
                decision = await _receiver._sink.OnMessageAsync(_envelope, _handlerCts.Token).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A sink that throws failed before settling: the message returns when its lease lapses, as after a crash.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                await HandlerFailedAsync(ex).ConfigureAwait(false);
                return;
            }
            finally
            {
                _handlerCts.Dispose();
            }

            await ApplyAsync(decision).ConfigureAwait(false);
        }

        public ValueTask CompleteAsync(CancellationToken ct) => SettleByHostAsync(DeleteAsync, SettlementKind.Complete);

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => SettleByHostAsync(() => ChangeVisibilityAsync(delay), SettlementKind.RetryLater);

        public ValueTask RejectAsync(string reason, CancellationToken ct) => SettleByHostAsync(() => RejectCoreAsync(reason), SettlementKind.Reject);

        public async ValueTask RenewLeaseAsync(CancellationToken ct)
        {
            if (Volatile.Read(ref _settled) == 0)
            {
                await RenewOnceAsync().ConfigureAwait(false);
            }
        }

        public void Dispose()
        {
            _renewCts.Dispose();
            _gate.Dispose();
        }

        /// <summary>Returns the message at once (retry) or leaves it until the lease lapses, for a receiver that is stopping.</summary>
        public async Task AbandonAsync(bool retry)
        {
            if (!TryWinSettlement())
            {
                return;
            }

            await SettleAsync(retry ? () => ChangeVisibilityAsync(null) : () => Task.CompletedTask, propagate: false, SettlementKind.RetryLater).ConfigureAwait(false);
        }

        private async Task HandlerFailedAsync(Exception ex)
        {
            // While the receiver is stopping, the drain decides what happens to this message; acting here would race it.
            if (_receiver._handlers.IsCancellationRequested)
            {
                return;
            }

            if (TryWinSettlement())
            {
                StorageQueuesLog.SinkFailed(_receiver._logger, ex, QueueName, MessageId);
                await SettleAsync(() => Task.CompletedTask, propagate: false, SettlementKind.Complete).ConfigureAwait(false);
            }
        }

        private async Task ApplyAsync(SettlementDecision decision)
        {
            switch (decision.Kind)
            {
                case SettlementKind.Complete:
                    await SettleOnceAsync(DeleteAsync, SettlementKind.Complete).ConfigureAwait(false);
                    break;
                case SettlementKind.RetryLater:
                    await SettleOnceAsync(() => ChangeVisibilityAsync(decision.Delay), SettlementKind.RetryLater).ConfigureAwait(false);
                    break;
                case SettlementKind.Reject:
                    await SettleOnceAsync(() => RejectCoreAsync(decision.Reason ?? "Rejected"), SettlementKind.Reject).ConfigureAwait(false);
                    break;
                case SettlementKind.Deferred:
                    // The lease keeps being renewed until the host settles through the received handle.
                    break;
                default:
                    throw new InvalidOperationException($"Unknown settlement kind {decision.Kind}.");
            }
        }

        private async Task SettleOnceAsync(Func<Task> operation, SettlementKind kind)
        {
            if (TryWinSettlement())
            {
                await SettleAsync(operation, propagate: false, kind).ConfigureAwait(false);
            }
        }

        private async ValueTask SettleByHostAsync(Func<Task> operation, SettlementKind kind)
        {
            if (!TryWinSettlement())
            {
                throw new InvalidOperationException("The message was already settled.");
            }

            await SettleAsync(operation, propagate: true, kind).ConfigureAwait(false);
        }

        private bool TryWinSettlement() => Interlocked.Exchange(ref _settled, 1) == 0;

        private async Task SettleAsync(Func<Task> operation, bool propagate, SettlementKind kind)
        {
            try
            {
                await StopRenewalAsync().ConfigureAwait(false);
                await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    if (Volatile.Read(ref _leaseLost) == 1)
                    {
                        // Another receiver has the message or will get it. The inbox absorbs the duplicate; there is nothing to settle.
                        return;
                    }

                    // The consumer's span has ended by now; the settle span joins the message's trace through its propagated context.
                    using var span = TransportActivities.StartSettle(QueueName, _envelope.Headers, kind);
                    try
                    {
                        await operation().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        span?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.GetType().Name);
                        throw;
                    }
                }
                catch (RequestFailedException ex) when (IsLeaseLost(ex))
                {
                    LeaseLost("the service no longer knows the pop receipt");
                }
#pragma warning disable CA1031 // A failed settlement leaves the message to return when its lease lapses; only the host's own calls see the error.
                catch (Exception ex) when (!propagate)
#pragma warning restore CA1031
                {
                    StorageQueuesLog.SettleFailed(_receiver._logger, ex, QueueName, MessageId);
                }
                finally
                {
                    _gate.Release();
                }
            }
            finally
            {
                _receiver.Finished(this);
            }
        }

        private Task DeleteAsync() =>
            _receiver._queue.DeleteMessageAsync(MessageId, _popReceipt);

        private Task RejectCoreAsync(string reason)
        {
            StorageQueuesLog.RejectedAndDeleted(_receiver._logger, QueueName, MessageId, reason);
            return DeleteAsync();
        }

        private async Task ChangeVisibilityAsync(TimeSpan? delay)
        {
            var wait = delay is { } d && d > TimeSpan.Zero ? d : TimeSpan.Zero;
            if (wait > AzureStorageQueuesTransport.MaxDelay)
            {
                throw new ArgumentOutOfRangeException(nameof(delay), wait, "Storage Queues can hold a message invisible for at most 7 days.");
            }

            // Rounded up: the service counts whole seconds and the message must not come back before the delay.
            var seconds = TimeSpan.FromSeconds(Math.Ceiling(wait.TotalSeconds));
            await _receiver._queue.UpdateMessageAsync(MessageId, _popReceipt, visibilityTimeout: seconds).ConfigureAwait(false);
        }

        private async Task RenewLoopAsync(CancellationToken ct)
        {
            using var timer = new PeriodicTimer(_receiver.RenewInterval, _receiver._time);
            try
            {
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    if (!await RenewOnceAsync().ConfigureAwait(false))
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Settlement or stop ended the renewal.
            }
        }

        /// <summary>Extends the lease once. False when the lease is lost or no longer needed, so the loop ends.</summary>
        private async Task<bool> RenewOnceAsync()
        {
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _settled) == 1 || Volatile.Read(ref _leaseLost) == 1)
                {
                    return false;
                }

                var now = _receiver._time.GetUtcNow();
                var options = _receiver._options;
                if (now - _started >= options.MaxLeaseRenewal)
                {
                    LeaseLost($"the lease was renewed for the maximum of {options.MaxLeaseRenewal}");
                    return false;
                }

                try
                {
                    var update = await _receiver._queue.UpdateMessageAsync(MessageId, _popReceipt, visibilityTimeout: options.VisibilityTimeout).ConfigureAwait(false);
                    _popReceipt = update.Value.PopReceipt;
                    _renewedAt = now;
                    return true;
                }
                catch (RequestFailedException ex) when (IsLeaseLost(ex))
                {
                    LeaseLost("the service no longer knows the pop receipt");
                    return false;
                }
#pragma warning disable CA1031 // A transient failure is retried at the next interval; only the lease running out ends the handler.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    StorageQueuesLog.RenewFailed(_receiver._logger, ex, QueueName, MessageId);
                    if (now - _renewedAt >= options.VisibilityTimeout)
                    {
                        LeaseLost("renewal kept failing until the lease ran out");
                        return false;
                    }

                    return true;
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        private void LeaseLost(string reason)
        {
            if (Interlocked.Exchange(ref _leaseLost, 1) == 1)
            {
                return;
            }

            StorageQueuesLog.LeaseLost(_receiver._logger, QueueName, MessageId, reason);
            _receiver._telemetry.LeaseLost(QueueName);
            try
            {
                _handlerCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The handler already returned (a deferred message): there is no token left to cancel.
            }
        }

        private async Task StopRenewalAsync()
        {
            await _renewCts.CancelAsync().ConfigureAwait(false);
            await _renewal.ConfigureAwait(false);
        }

        private static bool IsLeaseLost(RequestFailedException ex) =>
            ex.Status == 404 || ex.ErrorCode is "PopReceiptMismatch" or "MessageNotFound";
    }
}
