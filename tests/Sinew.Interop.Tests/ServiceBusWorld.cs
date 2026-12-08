using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Sinew.Transport.AzureServiceBus;
using Sinew.Transport.AzureServiceBus.Tests.Fakes;

namespace Sinew.Interop.Tests;

// SYNTHETIC. The namespace below is the fake Service Bus client seam (FakeBroker and the SDK subclasses linked from
// tests/Sinew.Transport.AzureServiceBus.Tests/Fakes). It was written from the service documentation. It is not Service Bus, it has no
// subscription filters, and no run against a real namespace or the emulator backs these tests.

/// <summary>Polls a condition with a 30 second guard, the way the transport's own tests wait for the broker to settle a message.</summary>
internal static class Eventually
{
    public static async Task UntilAsync(Func<bool> condition)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            await Task.Delay(5, guard.Token);
        }
    }
}

/// <summary>
/// A Sinew service as an adopter would run it next to a partner: the plain-properties profile on every route, the real Service Bus
/// transport over the fake namespace, a topic <c>orders</c> that Sinew publishes to and a queue <c>fulfilment</c> that the partner writes to.
/// </summary>
internal sealed class ServiceBusWorld : IAsyncDisposable
{
    public const string OrdersTopic = "orders";
    public const string FulfilmentQueue = "fulfilment";

    private readonly List<IReceiver> _receivers = [];

    public ServiceBusWorld(bool emptyBodyAsObject = false)
    {
        Time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
        Store = new InMemoryMessageStore(Time);
        Broker = new FakeBroker(TimeProvider.System);
        Broker.AddTopic(OrdersTopic);
        Billing = Broker.AddSubscription(OrdersTopic, "billing");
        Audit = Broker.AddSubscription(OrdersTopic, "audit");
        Fulfilment = Broker.AddQueue(FulfilmentQueue);
        Client = new FakeServiceBusClient(Broker);
        Transport = new AzureServiceBusTransport(
            "bus",
            Client,
            new FakeAdministrationClient(Broker),
            new AzureServiceBusOptions
            {
                // Short waits so each case finishes in milliseconds; the namespace is in memory.
                ReceiveWait = TimeSpan.FromMilliseconds(20),
                MinFailureBackoff = TimeSpan.FromMilliseconds(10),
                MaxFailureBackoff = TimeSpan.FromMilliseconds(40),
            }.Topic(OrdersTopic).Queue(FulfilmentQueue));
        Profiles = new WireProfiles(InteropAcceptanceTests.Profile(Time, emptyBodyAsObject));
        Serializer = new MessageSerializer(InteropAcceptanceTests.Contracts(), Time, new MessageSerializerOptions { ServiceName = "orders" });
        Stager = new MessageStager(Serializer, new MessageStagerOptions { WireProfiles = Profiles });
        EmptyBodyAsObject = emptyBodyAsObject;
    }

    public bool EmptyBodyAsObject { get; }

    public FakeTimeProvider Time { get; }

    public InMemoryMessageStore Store { get; }

    public FakeBroker Broker { get; }

    public FakeServiceBusClient Client { get; }

    public AzureServiceBusTransport Transport { get; }

    public WireProfiles Profiles { get; }

    public MessageSerializer Serializer { get; }

    public MessageStager Stager { get; }

    public FakeEntity Billing { get; }

    public FakeEntity Audit { get; }

    public FakeEntity Fulfilment { get; }

    public async Task StageAsync<T>(T message, StageOptions? options = null)
        where T : notnull
    {
        await using var transaction = await Store.BeginTransactionAsync(CancellationToken.None);
        await Stager.StageAsync(transaction, message, options, CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
    }

    /// <summary>Sends everything staged through the real relay, profile and transport.</summary>
    public async Task RelayAsync(CancellationToken ct) =>
        await new OutboxRelay(Store, Transport, Time, new RelayOptions { Instance = "relay-a", WireProfiles = Profiles }).RunOnceAsync(ct);

    /// <summary>
    /// Reads a subscription the way a consumer that is not Sinew does: through the SDK receiver, seeing only what the broker holds.
    /// The messages stay locked and are never settled, so a second read of the same entity sees nothing new.
    /// </summary>
    public async Task<IReadOnlyList<ServiceBusReceivedMessage>> ReadRawAsync(string topic, string subscription, int max = 10, CancellationToken ct = default)
    {
        await using var receiver = Client.CreateReceiver(topic, subscription, new ServiceBusReceiverOptions());
        return await receiver.ReceiveMessagesAsync(max, TimeSpan.FromMilliseconds(100), ct);
    }

    /// <summary>A partner publisher: writes with the SDK sender and knows nothing of Sinew.</summary>
    public async Task PartnerPublishesAsync(ServiceBusMessage message, string queue = FulfilmentQueue)
    {
        await using var sender = Client.CreateSender(queue);
        await sender.SendMessageAsync(message);
    }

    public MessageConsumer Consumer(Action<MessageConsumerOptions>? configure = null)
    {
        var options = new MessageConsumerOptions { Name = "orders-service", WireProfile = InteropAcceptanceTests.Profile(Time, EmptyBodyAsObject) };
        configure?.Invoke(options);
        return new MessageConsumer(Store, Serializer, Stager, Time, options);
    }

    /// <summary>Starts the transport's receiver for a destination, feeding <paramref name="sink"/>.</summary>
    public async Task<IReceiver> ListenAsync(string source, string subscription, IMessageSink sink)
    {
        var receiver = await Transport.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = subscription, Source = source, MaxInFlight = 1 }, sink, CancellationToken.None);
        _receivers.Add(receiver);
        await receiver.StartAsync(CancellationToken.None);
        return receiver;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var receiver in _receivers)
        {
            await receiver.DisposeAsync();
        }

        await Transport.DisposeAsync();
    }
}

/// <summary>A sink that wraps another and signals when it has produced the decision, so a test can wait for a delivery without sleeping.</summary>
internal sealed class SignallingSink(IMessageSink inner) : IMessageSink
{
    // A channel, not a semaphore: nothing to dispose, and a decision made before the test starts waiting is not lost.
    private readonly Channel<bool> _decided = Channel.CreateUnbounded<bool>();

    public List<SettlementDecision> Decisions { get; } = [];

    public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
    {
        var decision = await inner.OnMessageAsync(envelope, ct);
        lock (Decisions)
        {
            Decisions.Add(decision);
        }

        _decided.Writer.TryWrite(true);
        return decision;
    }

    public async Task NextDecisionAsync()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await _decided.Reader.ReadAsync(guard.Token);
    }
}
