using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Azure.Messaging.ServiceBus;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.Messaging;
using Sinew.Transport.AzureFunctions;
using Sinew.Transport.AzureServiceBus;

namespace DocSamples.ServiceBus;

// #region payment-contract
[Message("payments.authorize-payment", Version = 1)]
public sealed record AuthorizePayment(Guid OrderId, decimal Amount);

[JsonSerializable(typeof(AuthorizePayment))]
internal sealed partial class PaymentsJsonContext : JsonSerializerContext
{
}
// #endregion payment-contract

public static class ServiceBusSetup
{
    // #region register-service-bus
    public static void UseServiceBus(SinewMessagingBuilder messaging)
    {
        // The namespace host name, never a connection string. With no credential the transport signs in with DefaultAzureCredential:
        // the managed identity in Azure, the developer's own account on a workstation.
        messaging.UseAzureServiceBus(
            "contoso-prod.servicebus.windows.net",
            credential: null,
            configure: options =>
            {
                // Commands: one consumer, a queue. The destination "payments" is the queue "payments".
                options.Queue("payments");

                // Events: many consumers, a topic. Each consumer name becomes a subscription of its own,
                // so the shipping and billing consumers each get every event.
                options.Topic("orders", topicName: "orders-events");
                options.Subscription("orders", consumer: "shipping", subscriptionName: "shipping");
                options.Subscription("orders", consumer: "billing");
            });
    }
    // #endregion register-service-bus

    // #region existing-topology
    public static void ExistingTopology(SinewMessagingBuilder messaging, TokenCredential credential)
    {
        messaging.UseAzureServiceBus("contoso-prod.servicebus.windows.net", credential, options =>
        {
            // The default. Nothing is created. At host start every configured queue, topic and subscription is read through the
            // management API, and a missing one stops the start with its name. Settings that would break the transport (a session
            // mismatch, a lock shorter than twice the renew interval, duplicate detection off or too short) are refused too.
            options.Topology = ServiceBusTopologyMode.Existing;
            options.Queue("payments");
        });
    }
    // #endregion existing-topology

    // #region unchecked-topology
    public static void WithoutManagementRights(SinewMessagingBuilder messaging, TokenCredential credential)
    {
        messaging.UseAzureServiceBus("contoso-prod.servicebus.windows.net", credential, options =>
        {
            // For an identity that may send and receive but not read entity settings. No management call is made, so a missing
            // entity shows at the first send or receive, not at start.
            options.Topology = ServiceBusTopologyMode.ExistingUnchecked;
            options.Queue("payments");
        });
    }
    // #endregion unchecked-topology

    // #region create-missing
    public static void CreateMissingEntities(SinewMessagingBuilder messaging, TokenCredential credential)
    {
        messaging.UseAzureServiceBus("contoso-dev.servicebus.windows.net", credential, options =>
        {
            // Only when you ask for it. Missing entities are created with the settings below; existing ones are checked, never changed.
            // The identity needs "Azure Service Bus Data Owner". Prefer infrastructure as code for anything but a development namespace.
            options.Topology = ServiceBusTopologyMode.CreateMissing;
            options.LockDuration = TimeSpan.FromMinutes(1);
            options.MaxDeliveryCount = 10;
            options.DuplicateDetectionWindow = TimeSpan.FromMinutes(30);
            options.Queue("payments");
        });
    }
    // #endregion create-missing

    // #region sessions
    public static void OrderedByKey(SinewMessagingBuilder messaging, TokenCredential credential)
    {
        messaging.UseAzureServiceBus("contoso-prod.servicebus.windows.net", credential, options =>
        {
            // The queue was created with sessions on. The message's ordering key becomes its session ID, and a session is served
            // by one handler at a time, so messages of one key are handled in the order they were sent.
            options.Queue("payments", requiresSession: true);
        });
    }
    // #endregion sessions
}

public static class FunctionsSetup
{
    // #region functions-registration
    public static void Configure(IServiceCollection services, TokenCredential credential)
    {
        services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseAzureServiceBus("contoso-prod.servicebus.windows.net", credential, options => options.Queue("payments"));
            messaging.AddContract(PaymentsJsonContext.Default.AuthorizePayment, destination: "payments");
            messaging.Subscribe("payments", "payments-consumer");

            // The trigger delivers the messages, so no receiver may read the queue as well.
            messaging.UseHost(host => host.RunReceivers = false);
        });

        services.AddSinewServiceBusTrigger();
    }
    // #endregion functions-registration
}

// #region functions-trigger
public sealed class PaymentsFunction(ServiceBusTriggerAdapter adapter)
{
    [Function("Payments")]
    public ValueTask Run(
        // Auto-complete must be off: the adapter settles the message through the actions.
        [ServiceBusTrigger("payments", Connection = "ServiceBus", AutoCompleteMessages = false)] ServiceBusReceivedMessage message,
        ServiceBusMessageActions actions,
        CancellationToken ct) =>
        adapter.HandleAsync("payments-consumer", message, actions, ct);
}
// #endregion functions-trigger
