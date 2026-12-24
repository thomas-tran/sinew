using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Sinew.Messaging;

namespace Sinew.Transport.RabbitMq;

/// <summary>
/// Consumes one queue with manual acknowledgements. The broker pushes at most <c>MaxInFlight</c> unacknowledged messages (the channel's prefetch),
/// so a handler that has not settled holds one of those places, whether it is running or the host deferred the settlement.
/// </summary>
internal sealed class RabbitMqReceiver : IFaultReportingReceiver, IBacklogReportingReceiver
{
    private static readonly TimeSpan RecoveryGrace = TimeSpan.FromSeconds(3);

    private readonly RabbitMqTransport _transport;
    private readonly string _queue;
    private readonly bool _ordered;
    private readonly int _maxInFlight;
    private readonly RabbitMqPublisher _publisher;
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenSource _handlers = new();
    private readonly TaskCompletionSource<Exception> _faulted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Protects _inFlight, the set that stopping walks to return unfinished messages.
    private readonly object _gate = new();
    private readonly HashSet<Delivery> _inFlight = [];
    private TaskCompletionSource? _drained;
    private int _registrations;
    private IChannel? _channel;
    private string? _consumerTag;

    public RabbitMqReceiver(RabbitMqTransport transport, string queue, bool ordered, int maxInFlight, IMessageSink sink)
    {
        _transport = transport;
        Sink = sink;
        _queue = queue;
        _ordered = ordered;
        _maxInFlight = maxInFlight;
        _publisher = new RabbitMqPublisher(transport);
    }

    private IMessageSink Sink { get; }

    public Task<Exception> Faulted => _faulted.Task;

    public async ValueTask<long?> GetBacklogAsync(CancellationToken ct) => await _transport.GetBacklogCountAsync(_queue, ct).ConfigureAwait(false);

    public async ValueTask StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_channel is not null)
        {
            throw new InvalidOperationException("The receiver is already started.");
        }

        var channel = await _transport.CreateChannelAsync(null, ct).ConfigureAwait(false);
        _channel = channel;
        channel.ChannelShutdownAsync += OnChannelShutdownAsync;
        await channel.BasicQosAsync(0, (ushort)Math.Min(_maxInFlight, ushort.MaxValue), global: false, ct).ConfigureAwait(false);
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += OnReceivedAsync;
        consumer.RegisteredAsync += OnRegisteredAsync;
        consumer.UnregisteredAsync += OnUnregisteredAsync;
        _consumerTag = await channel.BasicConsumeAsync(_queue, autoAck: false, consumer, ct).ConfigureAwait(false);
    }

    public async ValueTask StopAsync(DrainOptions drain, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(drain);
        if (_channel is not { } channel)
        {
            return;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        await StopConsumingAsync(channel, ct).ConfigureAwait(false);
        if (!await WaitForHandlersAsync(drain.Timeout, ct).ConfigureAwait(false))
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

        _channel = null;
        await _publisher.DisposeAsync().ConfigureAwait(false);
        await channel.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() =>
        await StopAsync(new DrainOptions(TimeSpan.Zero), CancellationToken.None).ConfigureAwait(false);

    private async Task StopConsumingAsync(IChannel channel, CancellationToken ct)
    {
        if (_consumerTag is null || !channel.IsOpen)
        {
            return;
        }

        try
        {
            await channel.BasicCancelAsync(_consumerTag, noWait: false, ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A channel the broker already closed has nothing left to cancel; the unfinished messages return with it.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private async Task<bool> WaitForHandlersAsync(TimeSpan timeout, CancellationToken ct)
    {
        Task drained;
        lock (_gate)
        {
            if (_inFlight.Count == 0)
            {
                return true;
            }

            _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            drained = _drained.Task;
        }

        using var expiry = new CancellationTokenSource(timeout, _transport.Time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);
        try
        {
            await drained.WaitAsync(linked.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (expiry.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task OnReceivedAsync(object sender, BasicDeliverEventArgs args)
    {
        if (_stopping.IsCancellationRequested)
        {
            // The consumer was cancelled after the broker had already pushed this message: hand it straight back.
            await ReturnAsync(args.DeliveryTag).ConfigureAwait(false);
            return;
        }

        var delivery = new Delivery(this, args);
        lock (_gate)
        {
            _inFlight.Add(delivery);
        }

        // Not awaited: the consumer goes back to receiving while handlers run. RunAsync does not throw.
        _ = delivery.RunAsync();
    }

    private async ValueTask ReturnAsync(ulong deliveryTag)
    {
        try
        {
            if (_channel is { IsOpen: true } channel)
            {
                await channel.BasicNackAsync(deliveryTag, multiple: false, requeue: true).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // The channel is closing; the broker returns every unacknowledged message when it closes.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private Task OnRegisteredAsync(object sender, ConsumerEventArgs args)
    {
        Interlocked.Increment(ref _registrations);
        return Task.CompletedTask;
    }

    // The client also reports a cancelled consumer when the connection drops, and registers it again when the connection recovers.
    // A consumer the broker cancelled (the queue was deleted) is not registered again, and its channel stays open.
    private Task OnUnregisteredAsync(object sender, ConsumerEventArgs args)
    {
        if (!_stopping.IsCancellationRequested)
        {
            _ = CheckRegisteredAgainAsync(Volatile.Read(ref _registrations));
        }

        return Task.CompletedTask;
    }

    private async Task CheckRegisteredAgainAsync(int registrations)
    {
        try
        {
            await Task.Delay(RecoveryGrace, _transport.Time, _stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!_stopping.IsCancellationRequested && _channel is { IsOpen: true } && Volatile.Read(ref _registrations) == registrations)
        {
            Fault("the broker cancelled the consumer, for example because the queue was deleted");
        }
    }

    private Task OnChannelShutdownAsync(object sender, ShutdownEventArgs args)
    {
        // A connection that drops is recovered by the client, with the consumer and its prefetch. A channel the broker closes for an error is not:
        // 404 queue deleted, 403 access refused, 405 resource locked, 406 precondition failed (including a message held past consumer_timeout).
        if (_stopping.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        // A channel the application closes while the receiver runs is closed for good: the client does not recover what it was told to close.
        if (args.Initiator == ShutdownInitiator.Application)
        {
            Fault("the connection or the channel was closed by the application");
        }
        else if (args.Initiator == ShutdownInitiator.Peer && args.ReplyCode is 311 or 312 or 313 or 403 or 404 or 405 or 406)
        {
            Fault($"the broker closed the channel: {args.ReplyCode} {args.ReplyText}");
        }

        return Task.CompletedTask;
    }

    private void Fault(string reason)
    {
        RabbitMqLog.ConsumerFaulted(_transport.Logger, _queue, reason);
        _faulted.TrySetResult(new InvalidOperationException($"The RabbitMQ consumer of queue '{_queue}' stopped: {reason}."));
    }

    private void Finished(Delivery delivery)
    {
        lock (_gate)
        {
            _inFlight.Remove(delivery);
            if (_inFlight.Count == 0)
            {
                _drained?.TrySetResult();
            }
        }

        delivery.Dispose();
    }

    private sealed class Delivery : IReceivedMessage, IDisposable
    {
        private readonly RabbitMqReceiver _receiver;
        private readonly BasicDeliverEventArgs _args;
        private readonly IncomingEnvelope _envelope;
        private readonly CancellationTokenSource _handlerCts;
        private int _settled;

        public Delivery(RabbitMqReceiver receiver, BasicDeliverEventArgs args)
        {
            _receiver = receiver;
            _args = args;
            _handlerCts = CancellationTokenSource.CreateLinkedTokenSource(receiver._handlers.Token);
            _envelope = RabbitMqMessageMapping.ToEnvelope(args, this);
        }

        private ReadOnlyMemory<byte> Body => _envelope.Payload;

        private string MessageId => _args.BasicProperties.MessageId ?? string.Empty;

        public async Task RunAsync()
        {
            var envelope = _envelope;
            while (true)
            {
                SettlementDecision decision;
                try
                {
                    decision = await _receiver.Sink.OnMessageAsync(envelope, _handlerCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_handlerCts.IsCancellationRequested)
                {
                    // The receiver is stopping and gave up waiting: stopping returns the message.
                    return;
                }
#pragma warning disable CA1031 // A sink that throws failed before settling: the message is retried after a short wait, as after a crash.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    RabbitMqLog.SinkFailed(_receiver._transport.Logger, ex, _receiver._queue, MessageId);
                    var failureDelay = _receiver._transport.Options.HandlerFailureDelay;
                    if (_receiver._ordered)
                    {
                        // An ordered queue is retried in place: a message the broker took back would queue behind the ones after it.
                        if (!await WaitHeldAsync(failureDelay).ConfigureAwait(false))
                        {
                            return;
                        }

                        envelope = Next(envelope);
                        continue;
                    }

                    await SettleAsync(() => RetryAsync(failureDelay)).ConfigureAwait(false);
                    return;
                }

                if (_receiver._ordered && decision is { Kind: SettlementKind.RetryLater })
                {
                    if (!await WaitHeldAsync(decision.Delay ?? TimeSpan.Zero).ConfigureAwait(false))
                    {
                        return;
                    }

                    envelope = Next(envelope);
                    continue;
                }

                await ApplyAsync(decision).ConfigureAwait(false);
                return;
            }
        }

        public ValueTask CompleteAsync(CancellationToken ct) => SettleByHostAsync(AckAsync);

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => SettleByHostAsync(() => RetryAsync(delay));

        public ValueTask RejectAsync(string reason, CancellationToken ct) => SettleByHostAsync(() => RejectCoreAsync(reason, null, null));

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;

        public void Dispose() => _handlerCts.Dispose();

        public async Task AbandonAsync(bool retry)
        {
            if (Interlocked.CompareExchange(ref _settled, 1, 0) != 0)
            {
                return;
            }

            try
            {
                if (retry)
                {
                    await NackAsync().ConfigureAwait(false);
                }
            }
#pragma warning disable CA1031 // A channel that is already gone returns the message by itself.
            catch (Exception)
#pragma warning restore CA1031
            {
            }
            finally
            {
                _receiver.Finished(this);
            }
        }

        private ValueTask SettleByHostAsync(Func<Task> action) => new(SettleAsync(action));

        private Task ApplyAsync(SettlementDecision decision) => decision.Kind switch
        {
            SettlementKind.Complete => SettleAsync(AckAsync),
            SettlementKind.RetryLater => SettleAsync(() => RetryAsync(decision.Delay)),
            SettlementKind.Reject => SettleAsync(() => RejectCoreAsync(decision.Reason ?? "Rejected", decision.Description, decision.Properties)),
            _ => Task.CompletedTask, // Deferred: the host settles through this object later.
        };

        private async Task SettleAsync(Func<Task> action)
        {
            if (Interlocked.CompareExchange(ref _settled, 1, 0) != 0)
            {
                return;
            }

            try
            {
                await action().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_receiver._stopping.IsCancellationRequested)
            {
                // Stopping closes the channel, and the broker returns the message.
            }
#pragma warning disable CA1031 // A settlement on a channel that was lost is not an error of the handler: the broker redelivers the message.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _receiver._transport.Telemetry.LeaseLost(_receiver._queue);
                RabbitMqLog.SettleLost(_receiver._transport.Logger, ex, _receiver._queue, MessageId, ex.GetType().Name);
            }
            finally
            {
                _receiver.Finished(this);
            }
        }

        private async Task AckAsync() =>
            await _receiver._channel!.BasicAckAsync(_args.DeliveryTag, multiple: false).ConfigureAwait(false);

        private async Task NackAsync() =>
            await _receiver._channel!.BasicNackAsync(_args.DeliveryTag, multiple: false, requeue: true).ConfigureAwait(false);

        private async Task RetryAsync(TimeSpan? delay)
        {
            if (delay is not { } wait || wait <= TimeSpan.Zero)
            {
                await NackAsync().ConfigureAwait(false);
                return;
            }

            if (_receiver._ordered)
            {
                // The host settled later (a deferred message), so the handler cannot be run again in place: wait, then hand the message back.
                if (await WaitHeldAsync(wait).ConfigureAwait(false))
                {
                    await NackAsync().ConfigureAwait(false);
                }

                return;
            }

            await RepublishAsync(wait).ConfigureAwait(false);
        }

        private IncomingEnvelope Next(IncomingEnvelope previous) => new()
        {
            Headers = previous.Headers,
            Payload = previous.Payload,
            DeliveryCount = previous.DeliveryCount + 1,
            EnqueuedAt = previous.EnqueuedAt,
            NativeMessageId = previous.NativeMessageId,
            NativeCorrelationId = previous.NativeCorrelationId,
            NativeSubject = previous.NativeSubject,
            NativeRoutingKey = previous.NativeRoutingKey,
            NativeContentType = previous.NativeContentType,
            Received = this,
        };

        // An ordered queue must not let later messages overtake this one, so the message stays with this consumer, unacknowledged, for the delay.
        // Returns false when the receiver stopped during the wait.
        private async Task<bool> WaitHeldAsync(TimeSpan wait)
        {
            if (wait <= TimeSpan.Zero)
            {
                return true;
            }

            var options = _receiver._transport.Options;
            if (wait > options.MaxHeldRetry)
            {
                RabbitMqLog.HeldRetryShortened(_receiver._transport.Logger, _receiver._queue, MessageId, wait, options.MaxHeldRetry);
                wait = options.MaxHeldRetry;
            }

            try
            {
                await Task.Delay(wait, _receiver._transport.Time, _receiver._stopping.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        private async Task RepublishAsync(TimeSpan wait)
        {
            var transport = _receiver._transport;
            var step = transport.StepFor(wait);
            if (wait > step)
            {
                RabbitMqLog.RetryDelayClamped(transport.Logger, _receiver._queue, MessageId, wait, step);
            }

            try
            {
                await transport.EnsureRetryQueueAsync(_receiver._queue, step, CancellationToken.None).ConfigureAwait(false);
                var properties = RabbitMqMessageMapping.CopyForRepublish(_args.BasicProperties, _envelope.DeliveryCount, _envelope.NativeRoutingKey);
                await _receiver._publisher.PublishAsync(string.Empty, RabbitMqTransport.RetryQueue(_receiver._queue, step), mandatory: true, properties, Body, CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The copy could not be queued: put the original back at once rather than lose the retry. The delay is shorter than asked, never the message gone.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                RabbitMqLog.SettleLost(transport.Logger, ex, _receiver._queue, MessageId, "retry queue " + ex.GetType().Name);
                await NackAsync().ConfigureAwait(false);
                return;
            }

            await AckAsync().ConfigureAwait(false);
        }

        private async Task RejectCoreAsync(string reason, string? description, IReadOnlyDictionary<string, string>? properties)
        {
            var transport = _receiver._transport;
            if (!transport.Options.DeadLetterQueue)
            {
                RabbitMqLog.RejectedAndDropped(transport.Logger, _receiver._queue, MessageId, reason);
                await AckAsync().ConfigureAwait(false);
                return;
            }

            try
            {
                var extra = new Dictionary<string, object?>(StringComparer.Ordinal) { [RabbitMqMessageMapping.RejectReason] = reason };
                if (description is not null)
                {
                    extra[RabbitMqMessageMapping.RejectDescription] = description;
                }

                if (properties is not null)
                {
                    foreach (var (name, value) in properties)
                    {
                        extra[RabbitMqMessageMapping.RejectPropertyPrefix + name] = value;
                    }
                }

                var copy = RabbitMqMessageMapping.CopyForRepublish(_args.BasicProperties, _envelope.DeliveryCount, _envelope.NativeRoutingKey, extra);
                await _receiver._publisher.PublishAsync(string.Empty, RabbitMqTransport.DeadQueue(_receiver._queue), mandatory: true, copy, Body, CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A rejected message that could not be kept goes back to the queue; it is never acknowledged and lost.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                RabbitMqLog.SettleLost(transport.Logger, ex, _receiver._queue, MessageId, "dead-letter queue " + ex.GetType().Name);
                await NackAsync().ConfigureAwait(false);
                return;
            }

            await AckAsync().ConfigureAwait(false);
        }
    }
}
