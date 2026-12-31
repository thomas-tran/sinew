using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using Sinew.Messaging;

namespace Sinew.Transport.AzureServiceBus;

/// <summary>The queue, or the topic and subscription, a receiver reads.</summary>
internal readonly record struct ReceiveSource(string? Topic, string Name)
{
    public string Path => Topic is null ? Name : Topic + "/" + Name;
}

/// <summary>
/// Receives from one queue or subscription and drives the sink. Backpressure is the slot count: a receive asks for at most as many
/// messages as there are free slots, and a slot is held from receive until settlement, so no more than MaxInFlight messages are locked at
/// once and a locked message never waits for a handler. Without sessions one pump receives for all slots. With sessions, MaxInFlight
/// workers each accept a session and handle its messages one at a time, which is what keeps the order within a key.
/// </summary>
internal sealed class ServiceBusMessageReceiver : IFaultReportingReceiver
{
    // The most messages one receive call asks for.
    private const int MaxBatch = 32;

    private readonly ServiceBusClient _client;
    private readonly ReceiveSource _source;
    private readonly bool _sessions;
    private readonly IMessageSink _sink;
    private readonly int _maxInFlight;
    private readonly AzureServiceBusOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ServiceBusTelemetry _telemetry;
    private readonly SemaphoreSlim _slots;
    private readonly CancellationTokenSource _stopFetching = new();
    private readonly CancellationTokenSource _handlers = new();

    // Protects _inFlight, the set a drain walks to release unfinished messages, and _retryLate.
    private readonly object _gate = new();
    private readonly HashSet<Delivery> _inFlight = [];

    // Set by the drain as it walks _inFlight. A message received after that is not handled: it is returned (true) or left to its lock (false).
    private bool? _retryLate;
    private readonly List<Task> _pumps = [];
    private readonly TaskCompletionSource<Exception> _faulted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ServiceBusReceiver? _receiver;
    private ServiceBusSender? _rescheduler;
    private int _started;

    // Set only by a stop that ran to its end, so that a stop cancelled during the drain is finished by the next one or by dispose.
    private bool _stopped;

    public ServiceBusMessageReceiver(
        ServiceBusClient client, ReceiveSource source, bool sessions, IMessageSink sink, int maxInFlight, AzureServiceBusOptions options,
        TimeProvider time, ILogger logger, ServiceBusTelemetry telemetry)
    {
        _client = client;
        _source = source;
        _sessions = sessions;
        _sink = sink;
        _maxInFlight = maxInFlight;
        _options = options;
        _time = time;
        _logger = logger;
        _telemetry = telemetry;
        _slots = new SemaphoreSlim(maxInFlight, maxInFlight);
    }

    /// <inheritdoc />
    /// <remarks>A failed receive is retried inside the loop and does not complete this. It completes only for a fault the loop cannot retry.</remarks>
    public Task<Exception> Faulted => _faulted.Task;

    // A delayed retry sends a scheduled copy and completes the original, which needs a sender to that very queue. A subscription has no
    // sender (a send to its topic would reach every subscription), and with sessions a copy would fall behind later messages of the key.
    private bool CanReschedule => _source.Topic is null && !_sessions;

    public ValueTask StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            throw new InvalidOperationException("The receiver is already started.");
        }

        var stop = _stopFetching.Token;
        if (_sessions)
        {
            for (var i = 0; i < _maxInFlight; i++)
            {
                _pumps.Add(Task.Run(() => SessionWorkerAsync(stop), CancellationToken.None));
            }
        }
        else
        {
            _receiver = OpenReceiver();
            _rescheduler = CanReschedule ? _client.CreateSender(_source.Name) : null;
            _pumps.Add(Task.Run(() => PumpAsync(_receiver, stop), CancellationToken.None));
        }

        return default;
    }

    public async ValueTask StopAsync(DrainOptions drain, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(drain);
        if (Volatile.Read(ref _started) == 0 || _stopped)
        {
            return;
        }

        await _stopFetching.CancelAsync().ConfigureAwait(false);
        var finished = await WaitForHandlersAsync(drain.Timeout, ct).ConfigureAwait(false);
        if (!finished)
        {
            await _handlers.CancelAsync().ConfigureAwait(false);
        }

        Delivery[] unfinished;
        lock (_gate)
        {
            unfinished = [.. _inFlight];
            _retryLate = drain.RetryUnfinished;
        }

        foreach (var delivery in unfinished)
        {
            await delivery.AbandonAsync(drain.RetryUnfinished).ConfigureAwait(false);
        }

        // A delivery its handler was already settling is not the drain's to abandon, but that settlement needs the receiver open.
        await Task.WhenAll(unfinished.Select(delivery => delivery.Completion)).ConfigureAwait(false);
        await Task.WhenAll(_pumps).ConfigureAwait(false);
        await CloseAsync().ConfigureAwait(false);
        _stopped = true;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(new DrainOptions(TimeSpan.Zero), CancellationToken.None).ConfigureAwait(false);
        _stopFetching.Dispose();
        _handlers.Dispose();
        _slots.Dispose();
    }

    private ServiceBusReceiver OpenReceiver()
    {
        var receiverOptions = new ServiceBusReceiverOptions { ReceiveMode = ServiceBusReceiveMode.PeekLock, PrefetchCount = _options.PrefetchCount };
        return _source.Topic is { } topic
            ? _client.CreateReceiver(topic, _source.Name, receiverOptions)
            : _client.CreateReceiver(_source.Name, receiverOptions);
    }

    private async Task CloseAsync()
    {
        if (_receiver is not null)
        {
            await _receiver.DisposeAsync().ConfigureAwait(false);
            _receiver = null;
        }

        if (_rescheduler is not null)
        {
            await _rescheduler.DisposeAsync().ConfigureAwait(false);
            _rescheduler = null;
        }
    }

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
            // Put back what was taken: unfinished messages are settled next and release their own slots.
            if (taken > 0)
            {
                _slots.Release(taken);
            }
        }
    }

    private async Task PumpAsync(ServiceBusReceiver receiver, CancellationToken ct)
    {
        var failureBackoff = _options.MinFailureBackoff;
        var scope = new Scope(receiver, null);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var wanted = await AcquireSlotsAsync(ct).ConfigureAwait(false);
                IReadOnlyList<ServiceBusReceivedMessage> messages;
                try
                {
                    messages = await receiver.ReceiveMessagesAsync(wanted, _options.ReceiveWait, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    _slots.Release(wanted);
                    throw;
                }
#pragma warning disable CA1031 // A failed receive (throttling, network, a missing entity) is retried with backoff; the loop must outlive it.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    _slots.Release(wanted);
                    ServiceBusLog.ReceiveFailed(_logger, ex, _source.Path);
                    await Task.Delay(failureBackoff, _time, ct).ConfigureAwait(false);
                    failureBackoff = Double(failureBackoff);
                    continue;
                }

                failureBackoff = _options.MinFailureBackoff;
                if (messages.Count < wanted)
                {
                    _slots.Release(wanted - messages.Count);
                }

                foreach (var message in messages)
                {
                    await StartDeliveryAsync(scope, message).ConfigureAwait(false);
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
            ServiceBusLog.PumpFaulted(_logger, ex, _source.Path);
            _faulted.TrySetResult(ex);
        }
    }

    private async Task SessionWorkerAsync(CancellationToken ct)
    {
        var failureBackoff = _options.MinFailureBackoff;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ServiceBusSessionReceiver session;
                try
                {
                    session = await AcceptSessionAsync(ct).ConfigureAwait(false);
                }
                catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.ServiceTimeout)
                {
                    // No session had messages. The service reports that as a timeout; accept again.
                    continue;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
#pragma warning disable CA1031 // A failed accept (throttling, network, a missing entity) is retried with backoff; the worker must outlive it.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    ServiceBusLog.ReceiveFailed(_logger, ex, _source.Path);
                    await Task.Delay(failureBackoff, _time, ct).ConfigureAwait(false);
                    failureBackoff = Double(failureBackoff);
                    continue;
                }

                failureBackoff = _options.MinFailureBackoff;
                await using (session.ConfigureAwait(false))
                {
                    await ServeSessionAsync(session, ct).ConfigureAwait(false);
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
            ServiceBusLog.PumpFaulted(_logger, ex, _source.Path);
            _faulted.TrySetResult(ex);
        }
    }

    private Task<ServiceBusSessionReceiver> AcceptSessionAsync(CancellationToken ct)
    {
        var sessionOptions = new ServiceBusSessionReceiverOptions { ReceiveMode = ServiceBusReceiveMode.PeekLock, PrefetchCount = _options.PrefetchCount };
        return _source.Topic is { } topic
            ? _client.AcceptNextSessionAsync(topic, _source.Name, sessionOptions, ct)
            : _client.AcceptNextSessionAsync(_source.Name, sessionOptions, ct);
    }

    /// <summary>Handles the messages of one session, one at a time, until it has none for the idle time, the lock is lost or the receiver stops.</summary>
    private async Task ServeSessionAsync(ServiceBusSessionReceiver session, CancellationToken ct)
    {
        var scope = new Scope(session, session);
        while (!ct.IsCancellationRequested && !scope.Lost)
        {
            IReadOnlyList<ServiceBusReceivedMessage> messages;
            try
            {
                messages = await session.ReceiveMessagesAsync(1, _options.SessionIdleTimeout, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // A session that cannot be read (its lock is lost, the link broke) is dropped; the next accept starts clean.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                ServiceBusLog.ReceiveFailed(_logger, ex, _source.Path);
                return;
            }

            if (messages.Count == 0)
            {
                return;
            }

            try
            {
                await _slots.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await ReleaseUnstartedAsync(session, messages[0]).ConfigureAwait(false);
                return;
            }

            // Waiting for the delivery keeps the session's next message from starting before this one is settled.
            var delivery = await StartDeliveryAsync(scope, messages[0]).ConfigureAwait(false);
            await delivery.Completion.ConfigureAwait(false);
        }
    }

    private async Task ReleaseUnstartedAsync(ServiceBusReceiver receiver, ServiceBusReceivedMessage message)
    {
        try
        {
            await receiver.AbandonMessageAsync(message, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The message returns when its lock runs out; the receiver is stopping.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            ServiceBusLog.SettleFailed(_logger, ex, _source.Path, ServiceBusMessageMapping.LogId(message));
        }
    }

    private TimeSpan Double(TimeSpan interval) => TimeSpan.FromTicks(Math.Min(interval.Ticks * 2, _options.MaxFailureBackoff.Ticks));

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

    private async ValueTask<Delivery> StartDeliveryAsync(Scope scope, ServiceBusReceivedMessage message)
    {
        var delivery = new Delivery(this, scope, message);
        bool? retryLate;
        lock (_gate)
        {
            _inFlight.Add(delivery);
            retryLate = _retryLate;
        }

        if (retryLate is { } retry)
        {
            await delivery.AbandonAsync(retry).ConfigureAwait(false);
            return delivery;
        }

        // Not awaited: the pump goes back to receiving while handlers run. RunAsync does not throw.
        _ = delivery.RunAsync();
        return delivery;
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

    /// <summary>The receiver a message came from, and the session when it is one: where settlement and lock renewal go.</summary>
    private sealed class Scope(ServiceBusReceiver receiver, ServiceBusSessionReceiver? session)
    {
        private int _lost;

        public ServiceBusReceiver Receiver { get; } = receiver;

        // A session lock lost ends the session: nothing else can be settled under it.
        public bool Lost => Volatile.Read(ref _lost) == 1;

        public void MarkLostIfSession()
        {
            if (session is not null)
            {
                Volatile.Write(ref _lost, 1);
            }
        }

        // Messages of a session are locked by the session lock, and renewing a message lock on a session receiver is not supported.
        public Task RenewAsync(ServiceBusReceivedMessage message, CancellationToken ct) =>
            session is not null ? session.RenewSessionLockAsync(ct) : Receiver.RenewMessageLockAsync(message, ct);

        public DateTimeOffset LockedUntil(ServiceBusReceivedMessage message) => session?.SessionLockedUntil ?? message.LockedUntil;

        // The client closes a session receiver by itself when the session lock runs out or its link drops, and from 7.21 its calls then
        // throw ObjectDisposedException. This receiver disposes a session only after its last delivery, so that is never our own close.
        public bool IsLockLost(Exception ex) =>
            ex is ServiceBusException failure ? ServiceBusMessageMapping.IsLockLost(failure) : ex is ObjectDisposedException && session is { IsClosed: true };
    }

    /// <summary>
    /// One locked message. Every path that settles it (a decision, a host call, a drain, a failed handler) first wins
    /// <see cref="_settled"/>, so exactly one of them acts and <see cref="Finished"/> runs once.
    /// </summary>
    private sealed class Delivery : IReceivedMessage, IDisposable
    {
        private readonly ServiceBusMessageReceiver _owner;
        private readonly Scope _scope;
        private readonly ServiceBusReceivedMessage _message;
        private readonly CancellationTokenSource _handlerCts;
        private readonly CancellationTokenSource _lostCts = new();
        private readonly CancellationTokenSource _renewCts = new();
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly DateTimeOffset _started;
        private DateTimeOffset _lockedUntil;
        private Task _renewal = Task.CompletedTask;
        private int _settled;
        private int _leaseLost;

        public Delivery(ServiceBusMessageReceiver owner, Scope scope, ServiceBusReceivedMessage message)
        {
            _owner = owner;
            _scope = scope;
            _message = message;
            _started = owner._time.GetUtcNow();
            _lockedUntil = scope.LockedUntil(message);
            _handlerCts = CancellationTokenSource.CreateLinkedTokenSource(owner._handlers.Token, _lostCts.Token);
        }

        /// <summary>Completes when the delivery is settled and its slot released. A session waits on it before the next message.</summary>
        public Task Completion => _finished.Task;

        private string MessageId => ServiceBusMessageMapping.LogId(_message);

        private string Entity => _owner._source.Path;

        public async Task RunAsync()
        {
            _renewal = RenewLoopAsync(_renewCts.Token);
            SettlementDecision decision;
            try
            {
                decision = ServiceBusMessageMapping.RefusalOf(_message)
                    ?? await _owner._sink.OnMessageAsync(ServiceBusMessageMapping.ToEnvelope(_message, this), _handlerCts.Token).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A sink that throws failed before settling: the message is abandoned so the broker redelivers it.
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

        public ValueTask CompleteAsync(CancellationToken ct) => SettleAsync(SettlementDecision.Complete, ct);

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => SettleAsync(SettlementDecision.RetryLater(delay), ct);

        public ValueTask RejectAsync(string reason, CancellationToken ct) => SettleAsync(SettlementDecision.Reject(reason), ct);

        public async ValueTask SettleAsync(SettlementDecision decision, CancellationToken ct)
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

            await SettleCoreAsync(decision, propagate: true).ConfigureAwait(false);
        }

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
            _lostCts.Dispose();
            _finished.TrySetResult();
        }

        /// <summary>Returns the message at once (retry) or leaves it until the lock runs out, for a receiver that is stopping.</summary>
        public async Task AbandonAsync(bool retry)
        {
            if (!TryWinSettlement())
            {
                return;
            }

            await SettleCoreAsync(retry ? SettlementDecision.RetryLater(null) : default, propagate: false, release: !retry).ConfigureAwait(false);
        }

        private async Task HandlerFailedAsync(Exception ex)
        {
            // While the receiver is stopping, the drain decides what happens to this message; acting here would race it.
            if (_owner._handlers.IsCancellationRequested)
            {
                return;
            }

            if (TryWinSettlement())
            {
                ServiceBusLog.SinkFailed(_owner._logger, ex, Entity, MessageId);
                await SettleCoreAsync(SettlementDecision.RetryLater(null), propagate: false).ConfigureAwait(false);
            }
        }

        private async Task ApplyAsync(SettlementDecision decision)
        {
            if (decision.Kind == SettlementKind.Deferred)
            {
                // The lock keeps being renewed until the host settles through the received handle.
                return;
            }

            if (TryWinSettlement())
            {
                await SettleCoreAsync(decision, propagate: false).ConfigureAwait(false);
            }
        }

        private bool TryWinSettlement() => Interlocked.Exchange(ref _settled, 1) == 0;

        private async Task SettleCoreAsync(SettlementDecision decision, bool propagate, bool release = false)
        {
            try
            {
                if (decision.Kind == SettlementKind.RetryLater && ShouldHold(decision))
                {
                    await HoldAsync(decision.Delay!.Value).ConfigureAwait(false);
                    decision = SettlementDecision.RetryLater(null);
                }

                await StopRenewalAsync().ConfigureAwait(false);
                if (release || Volatile.Read(ref _leaseLost) == 1)
                {
                    // Lost: another receiver has the message or will get it. Released: the lock is left to run out. Nothing to settle.
                    return;
                }

                await SettleWithBrokerAsync(decision).ConfigureAwait(false);
            }
            catch (Exception ex) when (_scope.IsLockLost(ex))
            {
                LockLost("the service no longer knows the lock");
            }
#pragma warning disable CA1031 // A failed settlement leaves the message to return when its lock runs out; only the host's own calls see the error.
            catch (Exception ex) when (!propagate)
#pragma warning restore CA1031
            {
                ServiceBusLog.SettleFailed(_owner._logger, ex, Entity, MessageId);
            }
            finally
            {
                _owner.Finished(this);
            }
        }

        private bool ShouldHold(SettlementDecision decision)
        {
            if (decision.Delay is not { } delay || delay <= TimeSpan.Zero)
            {
                return false;
            }

            if (_owner.CanReschedule)
            {
                return false;
            }

            var limit = _owner._options.MaxLockRenewal - (_owner._time.GetUtcNow() - _started);
            if (delay > limit)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(decision), delay,
                    $"This receiver holds the lock of a message through a delayed retry, and the lock is renewed for at most {_owner._options.MaxLockRenewal} ({nameof(AzureServiceBusOptions.MaxLockRenewal)}). " +
                    "Shorten the delay or raise the option.");
            }

            return true;
        }

        /// <summary>Waits out a retry delay with the lock renewed, so the message is not seen by anyone else and keeps its place in the session or subscription.</summary>
        private async Task HoldAsync(TimeSpan delay)
        {
            using var hold = CancellationTokenSource.CreateLinkedTokenSource(_owner._handlers.Token, _lostCts.Token);
            try
            {
                await Task.Delay(delay, _owner._time, hold.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopping or a lost lock ends the wait early; the message is abandoned (or already gone) either way.
            }
        }

        private async Task SettleWithBrokerAsync(SettlementDecision decision)
        {
            switch (decision.Kind)
            {
                case SettlementKind.Complete:
                    await _scope.Receiver.CompleteMessageAsync(_message).ConfigureAwait(false);
                    break;
                case SettlementKind.Reject:
                    await DeadLetterAsync(decision).ConfigureAwait(false);
                    break;
                case SettlementKind.RetryLater when decision.Delay is { } delay && delay > TimeSpan.Zero && _owner.CanReschedule:
                    await RescheduleAsync(delay).ConfigureAwait(false);
                    break;
                case SettlementKind.RetryLater:
                    await _scope.Receiver.AbandonMessageAsync(_message).ConfigureAwait(false);
                    break;
                default:
                    throw new InvalidOperationException($"Unknown settlement kind {decision.Kind}.");
            }
        }

        private async Task DeadLetterAsync(SettlementDecision decision)
        {
            var reason = decision.Reason ?? "Rejected";
            var properties = ServiceBusMessageMapping.DeadLetterProperties(decision);

            ServiceBusLog.DeadLettered(_owner._logger, Entity, MessageId, reason);
            await _scope.Receiver.DeadLetterMessageAsync(_message, properties, reason, decision.Description).ConfigureAwait(false);
        }

        /// <summary>
        /// Sends a scheduled copy under a new message ID and completes the original. The copy has a new ID because an entity with duplicate
        /// detection would drop a second send of the old one. Scheduling comes first, so a crash in between duplicates the message (the
        /// consumer's inbox absorbs it) and never loses it.
        /// </summary>
        private async Task RescheduleAsync(TimeSpan delay)
        {
            var sender = _owner._rescheduler
                ?? throw new InvalidOperationException("The receiver has no sender for delayed retries.");
            var copy = new ServiceBusMessage(_message)
            {
                MessageId = Guid.NewGuid().ToString("N"),
                ScheduledEnqueueTime = default,
            };
            copy.ApplicationProperties[MessageProperties.OriginMessageId] = NativeId(_message);
            copy.ApplicationProperties[MessageProperties.Redeliveries] = TotalDeliveries(_message);
            await sender.ScheduleMessageAsync(copy, _owner._time.GetUtcNow() + delay).ConfigureAwait(false);
            await _scope.Receiver.CompleteMessageAsync(_message).ConfigureAwait(false);
        }

        private async Task RenewLoopAsync(CancellationToken ct)
        {
            using var timer = new PeriodicTimer(_owner._options.LockRenewInterval, _owner._time);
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

        /// <summary>Extends the lock once. False when the lock is lost or no longer needed, so the loop ends.</summary>
        private async Task<bool> RenewOnceAsync()
        {
            if (_renewCts.IsCancellationRequested || Volatile.Read(ref _leaseLost) == 1)
            {
                return false;
            }

            var now = _owner._time.GetUtcNow();
            var options = _owner._options;
            if (now - _started >= options.MaxLockRenewal)
            {
                LockLost($"the lock was renewed for the maximum of {options.MaxLockRenewal}");
                return false;
            }

            try
            {
                await _scope.RenewAsync(_message, CancellationToken.None).ConfigureAwait(false);
                _lockedUntil = _scope.LockedUntil(_message);
                return true;
            }
            catch (Exception ex) when (_scope.IsLockLost(ex))
            {
                LockLost("the service no longer knows the lock");
                return false;
            }
#pragma warning disable CA1031 // A transient failure is retried at the next interval; only the lock running out ends the handler.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                ServiceBusLog.RenewFailed(_owner._logger, ex, Entity, MessageId);
                if (now >= _lockedUntil)
                {
                    LockLost("renewal kept failing until the lock ran out");
                    return false;
                }

                return true;
            }
        }

        private void LockLost(string reason)
        {
            if (Interlocked.Exchange(ref _leaseLost, 1) == 1)
            {
                return;
            }

            _scope.MarkLostIfSession();
            ServiceBusLog.LockLost(_owner._logger, Entity, MessageId, reason);
            _owner._telemetry.LockLost(Entity);
            try
            {
                _lostCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The delivery already finished: there is no token left to cancel.
            }
        }

        private async Task StopRenewalAsync()
        {
            await _renewCts.CancelAsync().ConfigureAwait(false);
            await _renewal.ConfigureAwait(false);
        }

        private static string NativeId(ServiceBusReceivedMessage message) => ServiceBusMessageMapping.NativeId(message);

        private static int TotalDeliveries(ServiceBusReceivedMessage message) => ServiceBusMessageMapping.TotalDeliveries(message);
    }
}
