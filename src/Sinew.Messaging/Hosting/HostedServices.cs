using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

/// <summary>Whether the service propagates W3C baggage (<see cref="TraceContextOptions.PropagateBaggage"/>), for the consumers the host builds.</summary>
internal sealed record TraceBaggageOption(bool Enabled);

/// <summary>A subscription as configured on the builder.</summary>
internal sealed record SubscriptionRegistration(string Destination, string Consumer, SubscriptionOptions Options, BatchSubscription? Batch = null, SagaSubscription? Sagas = null)
{
    /// <summary>
    /// The messages the receiver holds at once. A batch subscription holds as many as its batches can need, or a batch could never fill:
    /// <see cref="SubscriptionOptions.MaxInFlight"/> does not apply to it.
    /// </summary>
    public int MaxInFlight => Batch is { } batch ? batch.Options.MaxSize * batch.Options.MaxConcurrentBatches : Options.MaxInFlight;

    /// <summary>The subscription as the transport sees it.</summary>
    public SubscriptionDescriptor ToDescriptor() => new()
    {
        Subscription = Consumer,
        Source = Destination,
        MaxInFlight = MaxInFlight,
        Ordered = Options.OrderedByKey,
    };
}

/// <summary>
/// Runs the outbox relay for the life of the host. A stop first lets the cycle in progress finish (and sends what committed in the
/// meantime), and cancels it only when <see cref="MessagingHostOptions.ShutdownTimeout"/> or the host's own stop token runs out.
/// </summary>
internal sealed class RelayHostedService(OutboxRelay relay, MessagingHostOptions options, TimeProvider time) : IHostedService, IDisposable
{
    private CancellationTokenSource? _stop;
    private CancellationTokenSource? _abort;
    private Task? _loop;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stop = new CancellationTokenSource();
        _abort = new CancellationTokenSource();
        var stop = _stop.Token;
        var abort = _abort.Token;
        _loop = Task.Run(() => relay.RunLoopAsync(stop, abort), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_loop is null || _stop is null || _abort is null)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        using var timeout = new CancellationTokenSource(options.ShutdownTimeout, time);
        var abort = _abort;
        using var onTimeout = timeout.Token.Register(static state => ((CancellationTokenSource)state!).Cancel(), abort);
        using var onHostStop = cancellationToken.Register(static state => ((CancellationTokenSource)state!).Cancel(), abort);
        await _loop.ConfigureAwait(false);
    }

    /// <summary>
    /// Cancels the loop without waiting for it: a host that failed to start disposes its services and never calls <see cref="StopAsync"/>.
    /// </summary>
    /// <remarks>The sources are not disposed, because a loop or a stop still in progress may use them. Without a timer they hold nothing to release.</remarks>
    public void Dispose() => _abort?.Cancel();
}

/// <summary>
/// Starts a receiver for every subscription and stops them together. A stop waits for handlers in flight up to the shutdown timeout,
/// then cancels them; their transactions roll back and the broker redelivers those messages. A receiver whose delivery loop dies later
/// is replaced with backoff (see <see cref="SupervisedReceiver"/>).
/// </summary>
internal sealed class ReceiverHostedService(
    IServiceProvider services,
    ITransport transport,
    IReadOnlyList<SubscriptionRegistration> subscriptions,
    MessagingHostOptions options) : IHostedService, IDisposable, IAsyncDisposable
{
    private readonly List<SupervisedReceiver> _receivers = [];
    private readonly ConsumerBacklogs _backlogs = new();
    private readonly PeriodicLoop _sampling = new();

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await SubscriptionConsumers.RequireQuarantineSupportAsync(services, subscriptions, cancellationToken).ConfigureAwait(false);
        var monitor = services.GetRequiredService<ReceiverMonitor>();
        var telemetry = services.GetRequiredService<MessagingTelemetry>();
        var time = services.GetRequiredService<TimeProvider>();
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger<SupervisedReceiver>();
        try
        {
            foreach (var subscription in subscriptions)
            {
                RequireTransportCanHold(subscription);
                WarnWhenRejectedMessagesAreLost(subscription, logger);
                // The sink is made once and reused by every replacement: it holds the consumer's caches, not the broker connection.
                var breaker = subscription.Options.CircuitBreaker is { } settings ? new CircuitBreaker(settings, time) : null;
                var sink = SubscriptionConsumers.CreateSink(services, subscription, breaker);
                var descriptor = subscription.ToDescriptor();
                var receiver = new SupervisedReceiver(
                    subscription.Consumer,
                    ct => transport.CreateReceiverAsync(descriptor, sink, ct),
                    options,
                    monitor,
                    telemetry,
                    time,
                    logger,
                    breaker);
                _receivers.Add(receiver);
                await receiver.StartAsync(cancellationToken).ConfigureAwait(false);
            }

            if (options.BacklogSampleInterval > TimeSpan.Zero)
            {
                telemetry.ObserveConsumerBacklog(_backlogs.Snapshot);
                _sampling.Start(time, stop => SampleBacklogsAsync(logger, stop), () => options.BacklogSampleInterval);
            }
        }
        catch
        {
            // A host that fails to start does not call StopAsync, so the receivers that did start are stopped here.
            await StopReceiversAsync(TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private void WarnWhenRejectedMessagesAreLost(SubscriptionRegistration subscription, ILogger? logger)
    {
        if (logger is not null && !transport.Capabilities.NativeDeadLetter && !subscription.Options.QuarantineRejected)
        {
            ReceiverHostLog.RejectedMessagesAreLost(logger, subscription.Consumer, transport.Name);
        }
    }

    // Checked before the receiver exists: a batch the broker cannot hold would never fill, or would lose messages to lease expiry while it waited.
    private void RequireTransportCanHold(SubscriptionRegistration subscription)
    {
        if (subscription.Options.OrderedByKey && transport.Capabilities.Ordering == OrderingModel.None)
        {
            throw new InvalidOperationException(
                $"Subscription '{subscription.Consumer}' is OrderedByKey, but transport '{transport.Name}' cannot order messages (it declares OrderingModel.None). Messages of one key could arrive out of order or at several receivers. Use a transport that orders, such as Service Bus with sessions, or turn OrderedByKey off.");
        }

        if (subscription.Batch is not null && transport.Capabilities.MaxBatchSize is { } limit && subscription.MaxInFlight > limit)
        {
            throw new InvalidOperationException(
                $"Subscription '{subscription.Consumer}' holds up to {subscription.MaxInFlight} messages for its batches (MaxSize times MaxConcurrentBatches), but transport '{transport.Name}' lets a receiver hold at most {limit} (TransportCapabilities.MaxBatchSize). Lower MaxSize or MaxConcurrentBatches.");
        }
    }

    /// <summary>Starts what <see cref="DisposeAsync"/> does and does not wait for it.</summary>
    public void Dispose() => _ = DisposeAsync().AsTask();

    /// <summary>
    /// Stops receivers that still run, with no wait for their handlers: a host that failed to start never calls <see cref="StopAsync"/>.
    /// The container awaits this before it disposes the transport and the store, which the receivers use.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        _sampling.Dispose();
        await Task.WhenAll(_receivers.Select(receiver => receiver.DisposeAsync().AsTask())).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await StopReceiversAsync(options.ShutdownTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The host ran out of time. Stopping again with no wait cancels the handlers still running.
            await StopReceiversAsync(TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false);
        }
    }

    // One query per receiver per interval, and only for transports that implement IBacklogReportingReceiver.
    private async Task SampleBacklogsAsync(ILogger? logger, CancellationToken stop)
    {
        foreach (var receiver in _receivers.ToArray())
        {
            try
            {
                if (await receiver.GetBacklogAsync(stop).ConfigureAwait(false) is { } backlog)
                {
                    _backlogs.Set(receiver.Consumer, backlog);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // The gauge keeps its last value; the next interval asks again.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                if (logger is not null)
                {
                    BacklogLog.ConsumerSampleFailed(logger, ex, receiver.Consumer);
                }
            }
        }
    }

    private async Task StopReceiversAsync(TimeSpan timeout, CancellationToken ct)
    {
        await _sampling.StopAsync(CancellationToken.None).ConfigureAwait(false);
        _sampling.Dispose();

        // The list is emptied only after every receiver stopped. When a stop fails or runs out of time the receivers stay listed, so the
        // second call that StopAsync makes with no wait reaches them again.
        var receivers = _receivers.ToArray();
        var drain = new DrainOptions(timeout, RetryUnfinished: true);
        await Task.WhenAll(receivers.Select(receiver => receiver.StopAsync(drain, ct).AsTask())).ConfigureAwait(false);
        foreach (var receiver in receivers)
        {
            receiver.Dispose();
        }

        _receivers.Clear();
    }
}

/// <summary>Deletes completed saga tombstones past their purge time. The retention loop (<see cref="RetentionHostedService"/>) deletes the other kinds.</summary>
internal sealed class MaintenanceHostedService(
    IMessageStore store,
    MessagingHostOptions options,
    TimeProvider time,
    ILogger<MaintenanceHostedService>? logger = null) : IHostedService, IDisposable
{
    private readonly PeriodicLoop _loop = new();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _loop.Start(time, PurgeAsync, () => options.MaintenanceInterval);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => _loop.StopAsync(cancellationToken);

    public void Dispose() => _loop.Dispose();

    private async Task PurgeAsync(CancellationToken stop)
    {
        try
        {
            int purged;
            do
            {
                purged = await store.PurgeSagasAsync(options.SagaPurgeBatchSize, stop).ConfigureAwait(false);
            }
            while (purged >= options.SagaPurgeBatchSize);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Maintenance must outlive a store outage; the next run tries again.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (logger is not null)
            {
                HostLog.MaintenanceFailed(logger, ex);
            }
        }
    }
}

internal static partial class HostLog
{
    [LoggerMessage(EventId = 300, Level = LogLevel.Warning, Message = "Messaging maintenance failed; it runs again at the next interval.")]
    public static partial void MaintenanceFailed(ILogger logger, Exception exception);
}

/// <summary>Builds the consumer of a subscription: one handler per contract of its destination that has local event handlers.</summary>
internal static class SubscriptionConsumers
{
    // Found at startup, not at the first rejected message: by then the broker may already have deleted what the consumer meant to keep.
    public static async ValueTask RequireQuarantineSupportAsync(IServiceProvider services, IReadOnlyList<SubscriptionRegistration> subscriptions, CancellationToken ct)
    {
        var parking = subscriptions.FirstOrDefault(s => s.Options.QuarantineRejected);
        if (parking is null)
        {
            return;
        }

        var transaction = await services.GetRequiredService<IMessageStore>().BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var _ = transaction.ConfigureAwait(false);
        if (transaction is not IQuarantineTransaction)
        {
            throw new InvalidOperationException(
                $"Subscription '{parking.Consumer}' sets QuarantineRejected, but the message store does not support quarantine (its transactions do not implement IQuarantineTransaction). Use a store that does, or turn QuarantineRejected off.");
        }
    }

    public static QuarantineService CreateQuarantineService(IServiceProvider services, IReadOnlyList<SubscriptionRegistration> subscriptions)
    {
        var consumers = new System.Collections.Concurrent.ConcurrentDictionary<string, MessageConsumer>(StringComparer.Ordinal);
        return new QuarantineService(
            services.GetRequiredService<IMessageStore>(),
            name => subscriptions.FirstOrDefault(s => string.Equals(s.Consumer, name, StringComparison.Ordinal)) is { } subscription
                ? consumers.GetOrAdd(name, _ => Create(services, subscription))
                : null,
            services.GetRequiredService<MessagingTelemetry>(),
            services.GetService<ILogger<QuarantineService>>(),
            services.GetRequiredService<MessageStager>().Shards);
    }

    /// <summary>The sink a receiver drives: the consumer, behind the batching sink when the subscription collects batches.</summary>
    public static IMessageSink CreateSink(IServiceProvider services, SubscriptionRegistration subscription, CircuitBreaker? breaker = null)
    {
        var consumer = Create(services, subscription, breaker);
        if (subscription.Options.OrderedByKey)
        {
            return new OrderedMessageSink(
                consumer,
                services.GetRequiredService<WireProfiles>().For(subscription.Destination),
                services.GetRequiredService<TimeProvider>(),
                subscription.Options.RetryBaseDelay,
                subscription.Options.HookLeaseRenewInterval,
                subscription.Consumer,
                services.GetService<System.Diagnostics.Metrics.IMeterFactory>(),
                services.GetService<ILogger<OrderedMessageSink>>(),
                subscription.Options.RetryMaxDelay);
        }

        if (subscription.Batch is not { } batch)
        {
            return consumer;
        }

        return new BatchingMessageSink(
            consumer,
            services.GetRequiredService<WireProfiles>().For(subscription.Destination),
            batch.Options,
            services.GetRequiredService<TimeProvider>(),
            subscription.Consumer,
            services.GetService<System.Diagnostics.Metrics.IMeterFactory>(),
            services.GetService<ILogger<BatchingMessageSink>>());
    }

    public static MessageConsumer Create(IServiceProvider services, SubscriptionRegistration subscription, CircuitBreaker? breaker = null)
    {
        var options = subscription.Options;
        var consumer = new MessageConsumer(
            options.UseMessageStore ? services.GetRequiredService<IMessageStore>() : null,
            services.GetRequiredService<MessageSerializer>(),
            services.GetRequiredService<MessageStager>(),
            services.GetRequiredService<TimeProvider>(),
            new MessageConsumerOptions
            {
                Name = subscription.Consumer,
                UseMessageStore = options.UseMessageStore,
                Dedupe = options.Dedupe,
                WireProfile = services.GetRequiredService<WireProfiles>().For(subscription.Destination),
                FailurePolicy = options.FailurePolicy,
                MaxDeliveryAttempts = options.MaxDeliveryAttempts,
                RetryBaseDelay = options.RetryBaseDelay,
                RetryMaxDelay = options.RetryMaxDelay,
                OnSucceeded = options.OnSucceeded,
                OnFailed = options.OnFailed,
                QuarantineRejected = options.QuarantineRejected,
                HookLeaseRenewInterval = options.HookLeaseRenewInterval,
                IsolateBatchFailures = subscription.Batch?.Options.IsolateFailures ?? true,
                PropagateBaggage = services.GetRequiredService<TraceBaggageOption>().Enabled,
                Breaker = breaker,
                ClaimCheck = services.GetService<ClaimCheck>(),
            },
            services.GetService<System.Diagnostics.Metrics.IMeterFactory>(),
            services.GetService<ILogger<MessageConsumer>>());

        if (subscription.Batch is { } batch)
        {
            // A batch subscription handles one contract, through its batch handler. Other contracts of the destination are rejected as
            // having no handler, as for any consumer that cannot handle them.
            batch.Attach(consumer, services, subscription.Consumer);
            return consumer;
        }

        if (subscription.Sagas is { } sagas)
        {
            sagas.Attach(consumer, services, subscription);
            return consumer;
        }

        var routes = services.GetRequiredService<Sinew.Infrastructure.RouteTable>();
        var delivery = new EventDelivery(services.GetRequiredService<IServiceScopeFactory>(), subscription.Consumer, services.GetService<ILoggerFactory>()?.CreateLogger<EventDelivery>());
        foreach (var entry in services.GetRequiredService<ContractRegistry>().Entries)
        {
            if (string.Equals(entry.Destination, subscription.Destination, StringComparison.Ordinal)
                && routes.FindEventRoutes(entry.ClrType).Length > 0)
            {
                consumer.Handle(entry.ClrType, delivery.HandleAsync);
            }
        }

        return consumer;
    }
}

internal static partial class ReceiverHostLog
{
    [LoggerMessage(EventId = 326, Level = LogLevel.Warning, Message = "Consumer {Consumer} loses the messages it rejects: transport {Transport} has no dead-letter queue and QuarantineRejected is off. Turn QuarantineRejected on to keep them.")]
    public static partial void RejectedMessagesAreLost(ILogger logger, string consumer, string transport);
}
