using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using RabbitMQ.Client;
using Sinew.Messaging;

namespace Sinew.Transport.RabbitMq.Tests;

// #region contract
[Message("telemetry.temperature-read", Version = 1)]
public sealed record TemperatureRead(double Celsius);
// #endregion contract

[JsonSerializable(typeof(TemperatureRead))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class MqttJson : JsonSerializerContext;

// #region profile
/// <summary>Reads what a device publishes to <c>devices/{device}/temperature</c> with the user property <c>reading-id</c>.</summary>
public sealed class DeviceReadingProfile : IWireProfile
{
    public string Name => "device-reading";

    public string? Validate(EnvelopeHeader header, ReadOnlyMemory<byte> payload) =>
        "The device-reading profile only receives. Send this contract to another destination.";

    public WireOutput Write(EnvelopeHeader header, ReadOnlyMemory<byte> payload) =>
        throw new NotSupportedException("The device-reading profile only receives.");

    public bool TryRead(IncomingEnvelope envelope, [NotNullWhen(true)] out ReceivedWire? received, [NotNullWhen(false)] out string? failure)
    {
        received = null;

        // RabbitMQ writes the topic levels with dots: devices/pump-7/temperature arrives as devices.pump-7.temperature.
        if (envelope.NativeRoutingKey?.Split('.') is not ["devices", { Length: > 0 } device, "temperature"])
        {
            failure = "The topic is not devices/{device}/temperature.";
            return false;
        }

        if (!envelope.Headers.TryGetValue("reading-id", out var readingId))
        {
            failure = "The message has no user property 'reading-id'.";
            return false;
        }

        // The device is part of the ID, so one device cannot make the inbox drop a message of another.
        var id = $"{device}:{readingId}";
        if (!EnvelopeFormat.TryCheckId("message ID", id, out failure))
        {
            return false;
        }

        var header = new EnvelopeHeader
        {
            Id = id,
            Source = $"/devices/{device}",
            Contract = new ContractKey("telemetry.temperature-read", 1),
            Time = envelope.EnqueuedAt ?? DateTimeOffset.UnixEpoch,
            ContentType = "application/json",
            BusinessKey = new BusinessKey("device", device),
        };
        received = new ReceivedWire(header, envelope.Payload);
        return true;
    }
}
// #endregion profile

/// <summary>An MQTT device publishes to RabbitMQ's MQTT plugin, and a Sinew consumer reads a queue bound to the topic exchange.</summary>
[Trait("Category", "Integration")]
public sealed class RabbitMqMqttBridgeTests(RabbitMqFixture broker)
{
    private const string Origin = "sinew.origin-routing-key";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewDevice() => "pump-" + Guid.NewGuid().ToString("N")[..8];

    // The queue exists once the receiver is created, so bind after that and publish after binding.
    private async Task BindAsync(string queue, string device)
    {
        var (connection, channel) = await broker.OpenRawAsync();
        await using (connection)
        {
            // #region bind
            await channel.QueueBindAsync(queue, exchange: "amq.topic", routingKey: $"devices.{device}.temperature");
            // #endregion bind
        }
    }

    private async Task PublishAsync(string device, string? readingId, string json = """{"celsius":21.5}""", params (string Name, string Value)[] userProperties)
    {
        var endpoint = await broker.EnableMqttAsync();
        using var client = new MqttClientFactory().CreateMqttClient();
        await client.ConnectAsync(
            new MqttClientOptionsBuilder()
                .WithTcpServer(endpoint.Host, endpoint.Port)
                .WithCredentials(endpoint.User, endpoint.Password)
                .WithProtocolVersion(MqttProtocolVersion.V500)
                .Build(),
            Ct);
        var message = new MqttApplicationMessageBuilder()
            .WithTopic($"devices/{device}/temperature")
            .WithPayload(json)
            .WithContentType("application/json")
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
        if (readingId is not null)
        {
            userProperties = [("reading-id", readingId), .. userProperties];
        }

        foreach (var (name, value) in userProperties)
        {
            message.WithUserProperty(name, Encoding.UTF8.GetBytes(value));
        }

        var result = await client.PublishAsync(message.Build(), Ct);
        Assert.Equal(MqttClientPublishReasonCode.Success, result.ReasonCode);
        await client.DisconnectAsync(new MqttClientDisconnectOptions(), Ct);
    }

    [Fact]
    public async Task The_topic_the_user_properties_and_the_content_type_reach_the_consumer()
    {
        var (queue, device) = (RabbitMqFixture.NewQueueName(), NewDevice());
        await using var harness = new RabbitMqHarness(broker);
        var listener = await harness.ListenAsync(queue);
        await BindAsync(queue, device);

        await PublishAsync(device, "r-1");
        var received = await listener.NextAsync();

        Assert.Equal($"devices.{device}.temperature", received.NativeRoutingKey);
        Assert.Equal("r-1", received.Headers["reading-id"]);
        Assert.Equal("application/json", received.NativeContentType);
        Assert.Equal("""{"celsius":21.5}""", Encoding.UTF8.GetString(received.Payload.Span));
    }

    /// <summary>A user property becomes an AMQP header, so a device could try to name another device's topic in the transport's own header.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_delayed_retry_keeps_the_topic_and_a_device_cannot_forge_it(bool forged)
    {
        var (queue, device) = (RabbitMqFixture.NewQueueName(), NewDevice());
        await using var harness = new RabbitMqHarness(broker);
        var listener = await harness.ListenAsync(queue, (e, _) => new(e.DeliveryCount < 3 ? SettlementDecision.RetryLater(TimeSpan.FromSeconds(1)) : SettlementDecision.Complete));
        await BindAsync(queue, device);

        await PublishAsync(device, "r-1", userProperties: forged ? [(Origin, "devices.other.temperature")] : []);
        var keys = new[] { await listener.NextAsync(), await listener.NextAsync(), await listener.NextAsync() }.Select(e => e.NativeRoutingKey);

        Assert.All(keys, key => Assert.Equal($"devices.{device}.temperature", key));
    }

    [Fact]
    public async Task An_ordered_queue_keeps_the_topic_when_it_retries_in_place()
    {
        var (queue, device) = (RabbitMqFixture.NewQueueName(), NewDevice());
        await using var harness = new RabbitMqHarness(broker);
        var listener = await harness.ListenAsync(queue, (e, _) => new(e.DeliveryCount < 2 ? SettlementDecision.RetryLater(TimeSpan.FromMilliseconds(50)) : SettlementDecision.Complete), ordered: true);
        await BindAsync(queue, device);

        await PublishAsync(device, "r-1");
        await listener.NextAsync();
        var second = await listener.NextAsync();

        Assert.Equal($"devices.{device}.temperature", second.NativeRoutingKey);
    }

    [Fact]
    public async Task A_rejected_message_keeps_its_topic_in_the_dead_letter_queue()
    {
        var (queue, device) = (RabbitMqFixture.NewQueueName(), NewDevice());
        await using var harness = new RabbitMqHarness(broker);
        var listener = await harness.ListenAsync(queue, (_, _) => new(SettlementDecision.Reject("bad-reading")));
        await BindAsync(queue, device);

        await PublishAsync(device, "r-1", userProperties: [(Origin, "devices.other.temperature")]);
        await listener.NextAsync();

        var (connection, channel) = await broker.OpenRawAsync();
        await using (connection)
        {
            BasicGetResult? dead = null;
            for (var i = 0; i < 100 && dead is null; i++)
            {
                await Task.Delay(100, Ct);
                dead = await channel.BasicGetAsync(queue + ".dead", autoAck: true, Ct);
            }

            Assert.Equal($"devices.{device}.temperature", Encoding.UTF8.GetString((byte[])dead!.BasicProperties.Headers![Origin]!));
        }
    }

    [Fact]
    public async Task A_message_sent_to_a_queue_has_the_queue_as_its_routing_key()
    {
        var queue = RabbitMqFixture.NewQueueName();
        await using var harness = new RabbitMqHarness(broker);
        var listener = await harness.ListenAsync(queue, (e, _) => new(e.DeliveryCount < 2 ? SettlementDecision.RetryLater(TimeSpan.FromSeconds(1)) : SettlementDecision.Complete));

        await harness.SendAsync(queue, RabbitMqHarness.Envelope(RabbitMqHarness.NewId()));

        Assert.Equal(queue, (await listener.NextAsync()).NativeRoutingKey);
        Assert.Equal(queue, (await listener.NextAsync()).NativeRoutingKey);
    }

    [Fact]
    public async Task A_reading_is_retried_handled_once_per_device_and_refused_without_an_id()
    {
        var (queue, device) = (RabbitMqFixture.NewQueueName(), NewDevice());
        var services = new ServiceCollection();
        // #region register
        services.AddSinewMessaging(messaging =>
        {
            messaging.ServiceName = "telemetry";
            messaging.UseInMemoryStore();
            messaging.UseRabbitMq(broker.Uri, options => options.Queue(queue));
            messaging.AddContract(MqttJson.Default.TemperatureRead, destination: queue);
            messaging.UseWireProfile(queue, new DeviceReadingProfile());
        });
        // #endregion register
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        var decisions = Channel.CreateUnbounded<SettlementDecision>();
        var handled = new List<(string? Device, double Celsius)>();
        var consumer = new MessageConsumer(
                provider.GetRequiredService<IMessageStore>(),
                provider.GetRequiredService<MessageSerializer>(),
                provider.GetRequiredService<MessageStager>(),
                provider.GetRequiredService<TimeProvider>(),
                new MessageConsumerOptions
                {
                    Name = "readings",
                    RetryBaseDelay = TimeSpan.FromMilliseconds(100),
                    WireProfile = provider.GetRequiredService<WireProfiles>().For(queue),
                })
            // #region handle
            .Handle<TemperatureRead>((reading, context, _) =>
            {
                if (context.DeliveryCount == 1)
                {
                    throw new InvalidOperationException("The database is busy.");
                }

                handled.Add((context.Header.BusinessKey?.Value, reading.Celsius));
                return ValueTask.CompletedTask;
            });
        // #endregion handle
        await using var receiver = await provider.GetRequiredService<RabbitMqTransport>().CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "readings", Source = queue, MaxInFlight = 1 }, new Recording(consumer, decisions.Writer), Ct);
        await receiver.StartAsync(Ct);
        await BindAsync(queue, device);

        await PublishAsync(device, "r-1");
        Assert.Equal(SettlementKind.RetryLater, (await decisions.Reader.ReadAsync(Ct)).Kind);
        Assert.Equal(SettlementKind.Complete, (await decisions.Reader.ReadAsync(Ct)).Kind);
        await PublishAsync(device, "r-1");
        var duplicate = await decisions.Reader.ReadAsync(Ct);
        await PublishAsync(device, readingId: null);
        var withoutId = await decisions.Reader.ReadAsync(Ct);

        Assert.Equal([(device, 21.5)], handled);
        Assert.Equal(SettlementKind.Complete, duplicate.Kind);
        Assert.Equal(RejectReason.InvalidEnvelope, withoutId.Reason);
    }

    private sealed class Recording(IMessageSink inner, ChannelWriter<SettlementDecision> decisions) : IMessageSink
    {
        public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            var decision = await inner.OnMessageAsync(envelope, ct);
            decisions.TryWrite(decision);
            return decision;
        }
    }
}
