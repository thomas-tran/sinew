using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary><see cref="MessagingTopology"/> says what the configured messaging sends, receives and needs rights on.</summary>
public sealed class MessagingTopologyTests
{
    private const string OnlyShipping = """
        {
          "$schema": "urn:sinew:topology:1",
          "topologyVersion": 1,
          "transport": {
            "name": "memory",
            "ordering": "singleActiveConsumer"
          },
          "sends": [
            {
              "destination": "notifications",
              "contract": "notifications.customer-notified",
              "version": 1,
              "orderingKey": false,
              "encrypted": false,
              "direct": false
            },
            {
              "destination": "shipping",
              "contract": "shipping.shipment-booked",
              "version": 1,
              "orderingKey": true,
              "encrypted": false,
              "direct": false
            },
            {
              "destination": "shipping",
              "contract": "shipping.shipment-lost",
              "version": 1,
              "orderingKey": false,
              "encrypted": false,
              "direct": false
            }
          ],
          "subscriptions": [
            {
              "consumer": "shipping-consumer",
              "source": "shipping",
              "mode": "competing",
              "ordered": false
            }
          ],
          "access": [
            {
              "identity": "consumer:shipping-consumer",
              "right": "receive",
              "kind": "destination",
              "entity": "shipping"
            },
            {
              "identity": "relay",
              "right": "send",
              "kind": "destination",
              "entity": "notifications"
            },
            {
              "identity": "relay",
              "right": "send",
              "kind": "destination",
              "entity": "shipping"
            }
          ]
        }

        """;

    private static async Task<string> JsonAsync(Action<SinewMessagingBuilder>? configure = null, ITransport? transport = null)
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, configure, transport: transport);
        return app.Services.GetRequiredService<MessagingTopology>().ToJson();
    }

    private static async Task<JsonElement> RootAsync(Action<SinewMessagingBuilder>? configure = null, ITransport? transport = null) =>
        JsonElement.Parse(await JsonAsync(configure, transport));

    private static string[] Access(JsonElement root) =>
        [.. root.GetProperty("access").EnumerateArray().Select(a => string.Join(' ', a.EnumerateObject().Select(p => p.Value.GetString())))];

    [Fact]
    public async Task The_json_is_canonical_sorted_and_complete()
    {
        Assert.Equal(OnlyShipping.ReplaceLineEndings("\n"), await JsonAsync());
    }

    [Fact]
    public async Task An_inbound_only_contract_is_not_sent_and_needs_no_send_right()
    {
        var root = await RootAsync(messaging =>
        {
            messaging.AddContract(TopologyJsonContext.Default.CarrierUpdate, destination: "carrier", inboundOnly: true);
            messaging.Subscribe("carrier", "carrier-consumer");
        });

        Assert.DoesNotContain("carrier", root.GetProperty("sends").EnumerateArray().Select(s => s.GetProperty("destination").GetString()));
        Assert.Equal(["consumer:carrier-consumer receive destination carrier"], Access(root).Where(a => a.Contains("carrier", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_direct_destination_needs_the_send_right_in_the_application_too()
    {
        var root = await RootAsync(messaging => messaging.PublishDirect("notifications"));

        var direct = root.GetProperty("sends").EnumerateArray().Where(s => s.GetProperty("direct").GetBoolean()).Select(s => s.GetProperty("contract").GetString());
        Assert.Equal(["notifications.customer-notified"], direct);
        Assert.Equal(
            ["application send destination notifications", "relay send destination notifications"],
            Access(root).Where(a => a.EndsWith("notifications", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task An_encrypted_contract_is_marked_and_no_key_is_written()
    {
        var key = Convert.ToBase64String(new byte[32]);
        var root = await RootAsync(messaging =>
        {
            messaging.UseKeyProvider(new StaticMessageKeyProvider(new MessageKey("topology-key", new byte[32])));
            messaging.AddContract(TopologyJsonContext.Default.CarrierUpdate, destination: "carrier", encrypt: true);
        });

        var encrypted = root.GetProperty("sends").EnumerateArray().Where(s => s.GetProperty("encrypted").GetBoolean()).Select(s => s.GetProperty("destination").GetString());
        Assert.Equal(["carrier"], encrypted);
        Assert.DoesNotContain("topology-key", root.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(key, root.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_ordered_subscription_is_marked_ordered()
    {
        var root = await RootAsync(messaging => messaging.Subscribe("shipping", "ordered-consumer", o => o.OrderedByKey = true));

        var ordered = root.GetProperty("subscriptions").EnumerateArray().Where(s => s.GetProperty("ordered").GetBoolean()).Select(s => s.GetProperty("consumer").GetString());
        Assert.Equal(["ordered-consumer"], ordered);
    }

    [Fact]
    public async Task A_transport_that_names_its_entities_decides_what_access_is_reported()
    {
        var transport = new NamingTransport();

        var root = await RootAsync(transport: transport);

        Assert.Equal(
            [
                "consumer:shipping-consumer receive subscription bus-shipping/shipping-consumer",
                "consumer:shipping-consumer send queue bus-shipping.retry",
                "relay send topic bus-notifications",
                "relay send topic bus-shipping",
            ],
            Access(root));
    }

    [Fact]
    public async Task Reading_the_topology_creates_no_sender_or_receiver()
    {
        var transport = new NamingTransport();

        await JsonAsync(transport: transport);

        Assert.Equal(0, transport.Created);
    }

    [Fact]
    public void Reading_back_what_was_written_gives_the_same_text()
    {
        var text = OnlyShipping.ReplaceLineEndings("\n");

        Assert.Equal(text, MessagingTopologyJson.Write(MessagingTopologyJson.Read(text)));
    }

    [Theory]
    [InlineData("not json", "not valid JSON")]
    [InlineData("[]", "topologyVersion")]
    [InlineData("{}", "topologyVersion")]
    [InlineData("""{ "topologyVersion": 2 }""", "topologyVersion 2")]
    [InlineData("""{ "topologyVersion": 1, "transport": { "name": "t", "ordering": "none" }, "sends": [] }""", "subscriptions")]
    [InlineData("""{ "topologyVersion": 1, "transport": null, "sends": [], "subscriptions": [], "access": [] }""", "transport")]
    [InlineData("""{ "topologyVersion": 1, "transport": { "name": "t", "ordering": "none" }, "sends": [null], "subscriptions": [], "access": [] }""", "sends")]
    public void A_file_that_is_not_a_topology_is_refused_saying_why(string json, string expected)
    {
        var failure = Assert.Throws<FormatException>(() => MessagingTopologyJson.Read(json));

        Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
    }

    private sealed class NamingTransport : ITransport, ITransportTopology
    {
        public int Created { get; private set; }

        public string Name => "bus";

        public TransportCapabilities Capabilities { get; } = new(
            SettlementModel.PerMessage, OrderingModel.None, false, null, false, null, false, false, 1024, false, false);

        public IReadOnlyList<EntityAccess> DescribeSender(SenderDescriptor route) => [new(EntityRight.Send, "topic", "bus-" + route.Destination)];

        public IReadOnlyList<EntityAccess> DescribeReceiver(SubscriptionDescriptor subscription) =>
        [
            new(EntityRight.Send, "queue", $"bus-{subscription.Source}.retry"),
            new(EntityRight.Receive, "subscription", $"bus-{subscription.Source}/{subscription.Subscription}"),
        ];

        public ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct)
        {
            Created++;
            throw new NotSupportedException();
        }

        public ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct)
        {
            Created++;
            throw new NotSupportedException();
        }

        public ValueTask DisposeAsync() => default;
    }
}

[Message("carrier.carrier-update", Version = 1)]
public sealed record CarrierUpdate(string Status) : IIntegrationEvent;

[System.Text.Json.Serialization.JsonSerializable(typeof(CarrierUpdate))]
internal sealed partial class TopologyJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
