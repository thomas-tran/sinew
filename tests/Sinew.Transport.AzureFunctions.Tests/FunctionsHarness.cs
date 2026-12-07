using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;

namespace Sinew.Transport.AzureFunctions.Tests;

[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(Guid OrderId, string Sku, int Quantity);

[Message("inventory.reserve-stock", Version = 1)]
public sealed record ReserveStock(Guid OrderId, string Sku, int Quantity);

[JsonSerializable(typeof(OrderPlaced))]
[JsonSerializable(typeof(ReserveStock))]
internal sealed partial class FunctionsJsonContext : JsonSerializerContext
{
}

/// <summary>What a function invocation did to the message through <see cref="ServiceBusMessageActions"/>.</summary>
internal sealed class FakeActions : ServiceBusMessageActions
{
    public List<string> Calls { get; } = [];

    public List<(string Reason, string? Description, IDictionary<string, object>? Properties)> DeadLetters { get; } = [];

    public List<IDictionary<string, object>?> Abandons { get; } = [];

    public int Renewals { get; private set; }

    /// <summary>Thrown by the next settlement call, once.</summary>
    public Exception? FailNextSettlement { get; set; }

    public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
    {
        Calls.Add("complete");
        return Settled();
    }

    public override Task AbandonMessageAsync(ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify = null, CancellationToken cancellationToken = default)
    {
        Calls.Add("abandon");
        Abandons.Add(propertiesToModify);
        return Settled();
    }

    public override Task DeadLetterMessageAsync(ServiceBusReceivedMessage message, Dictionary<string, object>? propertiesToModify = null, string? deadLetterReason = null, string? deadLetterErrorDescription = null, CancellationToken cancellationToken = default)
    {
        Calls.Add("dead-letter");
        DeadLetters.Add((deadLetterReason ?? string.Empty, deadLetterErrorDescription, propertiesToModify));
        return Settled();
    }

    public override Task DeferMessageAsync(ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify = null, CancellationToken cancellationToken = default)
    {
        Calls.Add("defer");
        return Settled();
    }

    public override Task RenewMessageLockAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
    {
        Renewals++;
        Calls.Add("renew");
        return Task.CompletedTask;
    }

    private Task Settled()
    {
        if (FailNextSettlement is { } failure)
        {
            FailNextSettlement = null;
            throw failure;
        }

        return Task.CompletedTask;
    }
}

/// <summary>A transport that keeps what the relay sends, so a test can turn it into the message a Service Bus trigger would deliver.</summary>
internal sealed class CapturingTransport : ITransport
{
    public List<OutgoingEnvelope> Sent { get; } = [];

    public string Name => "capture";

    public TransportCapabilities Capabilities { get; } = new(
        SettlementModel.PerMessage, OrderingModel.None, false, null, false, null, false, false, 256 * 1024, false, false);

    public ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct) => new(new Sender(this));

    public ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct) =>
        throw new NotSupportedException("The Functions adapter never creates a receiver; the trigger delivers messages.");

    public ValueTask DisposeAsync() => default;

    private sealed class Sender(CapturingTransport owner) : ITransportSender
    {
        public ValueTask SendBatchAsync(ReadOnlyMemory<OutgoingEnvelope> batch, CancellationToken ct)
        {
            owner.Sent.AddRange(batch.ToArray());
            return default;
        }
    }
}

/// <summary>A store, serializer and consumer as a function app would have them, and a way to make the message a trigger delivers.</summary>
internal sealed class FunctionsHarness
{
    public FunctionsHarness()
    {
        Time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero));
        Store = new InMemoryMessageStore(Time);
        Contracts = new ContractRegistryBuilder()
            .Add("orders.order-placed", 1, FunctionsJsonContext.Default.OrderPlaced, destination: "orders", orderingKey: m => m.OrderId.ToString())
            .Add("inventory.reserve-stock", 1, FunctionsJsonContext.Default.ReserveStock, destination: "inventory")
            .Build();
        Serializer = new MessageSerializer(Contracts, Time, new MessageSerializerOptions { ServiceName = "orders" });
        Stager = new MessageStager(Serializer, new MessageStagerOptions { Shards = 1 });
    }

    public FakeTimeProvider Time { get; }

    public InMemoryMessageStore Store { get; }

    public ContractRegistry Contracts { get; }

    public MessageSerializer Serializer { get; }

    public MessageStager Stager { get; }

    public MessageConsumer Consumer(Action<MessageConsumerOptions>? configure = null)
    {
        var options = new MessageConsumerOptions { Name = "orders-consumer" };
        configure?.Invoke(options);
        return new MessageConsumer(Store, Serializer, Stager, Time, options);
    }

    /// <summary>
    /// Stages and relays an order, then returns it as the trigger would deliver it: the envelope headers as application properties and the
    /// payload as the body, which is what this repository's Service Bus sender writes.
    /// </summary>
    public async Task<ServiceBusReceivedMessage> OrderPlacedAsync(Guid? orderId = null, int deliveryCount = 1, string? messageId = null)
    {
        await using (var transaction = await Store.BeginTransactionAsync(CancellationToken.None))
        {
            await Stager.StageAsync(transaction, new OrderPlaced(orderId ?? Guid.NewGuid(), "SKU-1", 2), null, CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }

        var transport = new CapturingTransport();
        var relay = new OutboxRelay(Store, transport, Time, new RelayOptions { Instance = "relay", Shards = 1 });
        await relay.RunOnceAsync();
        return Received(transport.Sent.Single(), deliveryCount, messageId);
    }

    public static ServiceBusReceivedMessage Received(OutgoingEnvelope sent, int deliveryCount = 1, string? messageId = null) =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromBytes(sent.Payload),
            messageId: messageId ?? sent.MessageId,
            correlationId: sent.CorrelationId,
            subject: sent.Subject,
            contentType: sent.ContentType,
            properties: sent.Headers.ToDictionary(h => h.Key, h => (object)h.Value),
            lockTokenGuid: Guid.NewGuid(),
            deliveryCount: deliveryCount,
            lockedUntil: DateTimeOffset.UtcNow.AddMinutes(1),
            enqueuedTime: DateTimeOffset.UtcNow);
}
