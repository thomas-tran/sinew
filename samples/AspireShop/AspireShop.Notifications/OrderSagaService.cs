using System;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using AspireShop.Common;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sinew.Messaging;

namespace AspireShop.Notifications;

// #region saga-receiver
/// <summary>
/// Runs the order saga: a consumer with the saga's handlers registered, fed by a receiver on the "orders" queue. The consumer host
/// does not subscribe sagas yet, so this is the wiring the host would do. It also reports its own health, because the host's
/// receiver check knows only the subscriptions that were declared with Subscribe.
/// </summary>
public sealed class OrderSagaService(
    IMessageStore store,
    MessageSerializer serializer,
    MessageStager stager,
    TimeProvider time,
    ITransport transport,
    OrderSagaSettings settings,
    IMeterFactory? meters,
    ILoggerFactory loggers) : IHostedService, IHealthCheck
{
    public const string ConsumerName = "order-saga";

    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(20);

    private IReceiver? _receiver;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var consumer = new MessageConsumer(
            store,
            serializer,
            stager,
            time,
            new MessageConsumerOptions
            {
                Name = ConsumerName,
                // The saga consumer is not a Subscribe consumer, so QuarantineService cannot replay what it parks, only list and discard it.
                // Parking still keeps the content, which Storage Queues would otherwise delete with the rejected message.
                QuarantineRejected = true,
            },
            meters,
            loggers.CreateLogger<MessageConsumer>());
        new SagaHost(time, new SagaOptions(), meters).Add(OrderSaga.Definition(settings)).Register(consumer);

        _receiver = await transport.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = ConsumerName, Source = Destinations.Orders, MaxInFlight = 4 },
            consumer,
            cancellationToken);
        await _receiver.StartAsync(cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_receiver is { } receiver)
        {
            // Deliveries in flight finish and commit; the rest go back to the queue at once.
            await receiver.StopAsync(new DrainOptions(DrainTimeout), cancellationToken);
            await receiver.DisposeAsync();
        }
    }

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(_receiver switch
        {
            null => HealthCheckResult.Unhealthy("The order saga receiver has not started."),
            IFaultReportingReceiver { Faulted.IsCompleted: true } => HealthCheckResult.Unhealthy("The order saga receiver stopped delivering."),
            _ => HealthCheckResult.Healthy("The order saga receiver is running."),
        });
}
// #endregion saga-receiver
