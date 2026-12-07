using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sinew.Messaging;
using Sinew.Transport.AzureFunctions;
using Sinew.Transport.AzureServiceBus;
using Sinew.Transport.AzureServiceBus.Tests.Fakes;

namespace Sinew.Interop.Tests;

// SYNTHETIC. Invented messages; a fake Service Bus namespace and a fake ServiceBusMessageActions. Not run in a Functions host: the host's
// receiver, its lock renewal and the trigger binding are not exercised. The tests show what the adapter and the Sinew pipeline do with the
// message and the actions the trigger hands over.

/// <summary>Records every call the function makes to settle, in order, in a log it shares with the handler and the hooks.</summary>
internal sealed class LoggingActions(List<string> log) : ServiceBusMessageActions
{
    public List<string> Calls { get; } = [];

    public List<(string Reason, string? Description, IDictionary<string, object>? Properties)> DeadLetters { get; } = [];

    public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default) => Record("complete");

    public override Task AbandonMessageAsync(ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify = null, CancellationToken cancellationToken = default) => Record("abandon");

    public override Task DeadLetterMessageAsync(ServiceBusReceivedMessage message, Dictionary<string, object>? propertiesToModify = null, string? deadLetterReason = null, string? deadLetterErrorDescription = null, CancellationToken cancellationToken = default)
    {
        DeadLetters.Add((deadLetterReason ?? string.Empty, deadLetterErrorDescription, propertiesToModify));
        return Record("dead-letter");
    }

    public override Task DeferMessageAsync(ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify = null, CancellationToken cancellationToken = default) => Record("defer");

    public override Task RenewMessageLockAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default) => Record("renew");

    private Task Record(string call)
    {
        Calls.Add(call);
        lock (log)
        {
            log.Add("settle:" + call);
        }

        return Task.CompletedTask;
    }
}

public sealed class FunctionsAdapterAcceptanceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A Sinew-written order, read off the fake namespace as the SDK would hand it to a trigger.</summary>
    private static async Task<ServiceBusReceivedMessage> SinewOrderAsync(ServiceBusWorld world)
    {
        await world.StageAsync(new OrderPlaced("SO-1001", "SKU-1", 2), new StageOptions { MessageId = "SO-1001/placed" });
        await world.RelayAsync(Ct);
        return Assert.Single(await world.ReadRawAsync(ServiceBusWorld.OrdersTopic, "billing", ct: Ct));
    }

    private static ServiceBusReceivedMessage PartnerMessage(string type) => ServiceBusModelFactory.ServiceBusReceivedMessage(
        body: BinaryData.FromString("{\"orderNumber\":\"SO-1\",\"carrier\":\"DHL\"}"),
        messageId: "FUL-1",
        subject: type,
        contentType: "application/json",
        properties: new Dictionary<string, object>
        {
            ["MessageType"] = type,
            ["Timestamp"] = "2026-12-05T11:30:00.000Z",
            ["Producer"] = "fulfilment-erp",
            ["OrderNumber"] = "SO-1",
        },
        lockTokenGuid: Guid.NewGuid(),
        deliveryCount: 1);

    /// <summary>
    /// A worker as an adopter would configure it: Sinew messaging over the real Service Bus transport (on the fake client), receivers off,
    /// and the trigger adapter. Nothing is started that reads the namespace.
    /// </summary>
    private static ServiceProvider Worker(ServiceBusWorld world, bool runReceivers)
    {
        var services = new ServiceCollection();
        services.AddSinew();
        services.AddSingleton<TimeProvider>(world.Time);
        services.AddSingleton<ITransport>(world.Transport);
        services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.ServiceName = "orders";
            messaging.AddContract(InteropJsonContext.Default.OrderPlaced, destination: ServiceBusWorld.OrdersTopic);
            messaging.UseWireProfile(InteropAcceptanceTests.Profile(world.Time));
            messaging.Subscribe(ServiceBusWorld.OrdersTopic, "billing");
            messaging.UseHost(host =>
            {
                host.RunReceivers = runReceivers;
                host.RunRelay = false;
                host.RunMaintenance = false;
            });
        });
        services.AddSinewServiceBusTrigger();
        return services.BuildServiceProvider();
    }

    private static async Task StartHostedServicesAsync(IServiceProvider provider)
    {
        foreach (var service in provider.GetServices<IHostedService>())
        {
            await service.StartAsync(Ct);
        }
    }

    private static async Task StopHostedServicesAsync(IServiceProvider provider)
    {
        foreach (var service in provider.GetServices<IHostedService>().Reverse())
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>The control for the next test: the same worker with receivers on does create one, so the probe can see a receiver.</summary>
    [Fact]
    public async Task SYNTHETIC_control_a_worker_with_receivers_on_opens_a_receiver_on_the_subscription()
    {
        await using var world = new ServiceBusWorld();
        await using var provider = Worker(world, runReceivers: true);

        await StartHostedServicesAsync(provider);
        await Eventually.UntilAsync(() => world.Client.Receivers.Count > 0);
        await StopHostedServicesAsync(provider);

        Assert.NotEmpty(world.Client.Receivers);
    }

    [Fact]
    public async Task SYNTHETIC_under_the_functions_adapter_no_receiver_is_created_and_the_message_is_settled_only_through_the_actions()
    {
        await using var world = new ServiceBusWorld();
        var message = await SinewOrderAsync(world);
        // The raw read above opened the one receiver the test itself needs; count from here.
        var receiversBefore = world.Client.Receivers.Count;
        await using var provider = Worker(world, runReceivers: false);
        var log = new List<string>();
        var actions = new LoggingActions(log);

        await StartHostedServicesAsync(provider);
        await provider.GetRequiredService<ServiceBusTriggerAdapter>().HandleAsync("billing", message, actions, Ct);
        await StopHostedServicesAsync(provider);

        Assert.Equal(receiversBefore, world.Client.Receivers.Count);
        Assert.Empty(world.Client.SessionReceivers);
        // The worker has no handler for the order, so the pipeline refused it; the point is who settled, and that was the actions alone.
        Assert.Equal(["dead-letter"], actions.Calls.Where(call => call != "renew"));
        Assert.Equal(RejectReason.NoHandler, Assert.Single(actions.DeadLetters).Reason);
        Assert.Equal(FakeState.Locked, Assert.Single(world.Billing.Snapshot()).State);
    }

    [Fact]
    public async Task SYNTHETIC_a_handled_message_is_completed_through_the_actions_after_the_hook_and_nothing_runs_after_that()
    {
        await using var world = new ServiceBusWorld();
        var message = await SinewOrderAsync(world);
        var log = new List<string>();
        var consumer = world.Consumer(o => o.OnSucceeded = (_, _) =>
        {
            lock (log)
            {
                log.Add("on-succeeded");
            }

            return default;
        }).Handle<OrderPlaced>((_, _, _) =>
        {
            lock (log)
            {
                log.Add("handler");
            }

            return default;
        });
        var actions = new LoggingActions(log);

        await new ServiceBusTriggerAdapter(sinks: null).HandleAsync(consumer, message, actions, Ct);

        // The consumer renews the lock once as the hook starts (documented, ADR M10 decision 5); renewing is not settling, so it is left out.
        Assert.Equal(["handler", "on-succeeded", "settle:complete"], log.Where(entry => entry != "settle:renew"));
        Assert.Equal("settle:complete", log[^1]);
    }

    [Fact]
    public async Task SYNTHETIC_a_failing_hook_is_abandoned_through_the_actions_and_never_completed()
    {
        await using var world = new ServiceBusWorld();
        var message = await SinewOrderAsync(world);
        var log = new List<string>();
        var consumer = world.Consumer(o =>
        {
            o.FailurePolicy = FailurePolicies.BrokerManaged;
            o.OnSucceeded = (_, _) => throw new InvalidOperationException("downstream call failed");
        }).Handle<OrderPlaced>((_, _, _) => default);
        var actions = new LoggingActions(log);

        await new ServiceBusTriggerAdapter(sinks: null).HandleAsync(consumer, message, actions, Ct);

        Assert.Equal(["abandon"], actions.Calls.Where(call => call != "renew"));
    }

    [Fact]
    public async Task SYNTHETIC_the_dead_letter_carries_reason_description_and_properties_through_the_actions()
    {
        await using var world = new ServiceBusWorld();
        var actions = new LoggingActions([]);
        var consumer = world.Consumer().Handle<ShipmentDispatched>((_, _, _) =>
            throw new RejectMessageException("unknown-carrier", "Carrier is not one this service ships with."));

        await new ServiceBusTriggerAdapter(sinks: null).HandleAsync(consumer, PartnerMessage("Fulfilment.ShipmentDispatched"), actions, Ct);

        var (reason, description, properties) = Assert.Single(actions.DeadLetters);
        Assert.Equal("unknown-carrier", reason);
        Assert.Equal("Carrier is not one this service ships with.", description);
        Assert.Equal(typeof(RejectMessageException).FullName, properties!["exception.type"]);
    }

    [Fact]
    public async Task SYNTHETIC_an_unregistered_contract_is_dead_lettered_through_the_actions_without_running_a_handler()
    {
        await using var world = new ServiceBusWorld();
        var actions = new LoggingActions([]);
        var handlerRan = false;
        var consumer = world.Consumer().Handle<ShipmentDispatched>((_, _, _) =>
        {
            handlerRan = true;
            return default;
        });

        await new ServiceBusTriggerAdapter(sinks: null).HandleAsync(consumer, PartnerMessage("Fulfilment.SomethingNew"), actions, Ct);

        Assert.False(handlerRan);
        Assert.Equal(RejectReason.UnknownContract, Assert.Single(actions.DeadLetters).Reason);
        Assert.Equal(["dead-letter"], actions.Calls.Where(call => call != "renew"));
    }
}
