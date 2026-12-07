using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Sinew.Transport.AzureServiceBus;
using Sinew.Transport.AzureServiceBus.Tests.Emulator;

namespace Sinew.Interop.Tests;

// EMULATOR. These are the scenarios of SubscriptionFilterRoutingTests run against REAL subscription rules on the Service Bus emulator:
// what Sinew writes through the Service Bus transport and the plain-properties profile is routed by the emulator's own filter engine
// (SQL filters and a correlation filter), and the test-only SqlFilterPredicate is compared with that engine. They run only with
// SINEW_ACCEPT_SERVICEBUS_EMULATOR_EULA=Y. The emulator is not the service: a pass is evidence about the emulator's rule engine, and
// the real namespace is still unverified.

/// <summary>The real transport and relay over the emulator, with a topic and subscriptions created through the management API.</summary>
internal sealed class EmulatorWorld : IAsyncDisposable
{
    private readonly ServiceBusClient _raw;
    private readonly ServiceBusAdministrationClient _admin;
    private readonly string _topic = ServiceBusEmulatorFixture.NewName("orders");

    private EmulatorWorld(ServiceBusEmulatorFixture emulator)
    {
        Time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
        Store = new InMemoryMessageStore(Time);
        _raw = new ServiceBusClient(emulator.ConnectionString);
        _admin = new ServiceBusAdministrationClient(emulator.AdministrationConnectionString);
        Transport = new AzureServiceBusTransport(
            "bus",
            new ServiceBusClient(emulator.ConnectionString),
            _admin,
            new AzureServiceBusOptions { Topology = ServiceBusTopologyMode.Existing }.Topic("orders", _topic));
        var profiles = new WireProfiles(InteropAcceptanceTests.Profile(Time));
        Profiles = profiles;
        var serializer = new MessageSerializer(InteropAcceptanceTests.Contracts(), Time, new MessageSerializerOptions { ServiceName = "orders" });
        Stager = new MessageStager(serializer, new MessageStagerOptions { WireProfiles = profiles });
    }

    public FakeTimeProvider Time { get; }

    public InMemoryMessageStore Store { get; }

    public AzureServiceBusTransport Transport { get; }

    public WireProfiles Profiles { get; }

    public MessageStager Stager { get; }

    /// <summary>Creates the world, or skips the calling test when the emulator is not available.</summary>
    public static EmulatorWorld Create(ServiceBusEmulatorFixture emulator)
    {
        emulator.SkipUnlessAvailable();
        return new EmulatorWorld(emulator);
    }

    /// <summary>Creates the topic and one subscription per entry, each with the given rule, or the default accept-all rule for <see langword="null"/>.</summary>
    public async Task CreateTopologyAsync(params (string Subscription, RuleFilter? Filter)[] subscriptions)
    {
        await _admin.CreateTopicAsync(_topic);
        foreach (var (subscription, filter) in subscriptions)
        {
            if (filter is null)
            {
                await _admin.CreateSubscriptionAsync(new CreateSubscriptionOptions(_topic, subscription));
            }
            else
            {
                await _admin.CreateSubscriptionAsync(new CreateSubscriptionOptions(_topic, subscription), new CreateRuleOptions("rule", filter));
            }
        }
    }

    public async Task StageAsync<T>(T message)
        where T : notnull
    {
        await using var transaction = await Store.BeginTransactionAsync(CancellationToken.None);
        await Stager.StageAsync(transaction, message, null, CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
    }

    public async Task RelayAsync(CancellationToken ct) =>
        await new OutboxRelay(Store, Transport, Time, new RelayOptions { Instance = "relay-a", WireProfiles = Profiles }).RunOnceAsync(ct);

    /// <summary>Reads and completes everything a subscription holds, the way a consumer that is not Sinew does.</summary>
    public async Task<IReadOnlyList<ServiceBusReceivedMessage>> DrainAsync(string subscription, CancellationToken ct)
    {
        await using var receiver = _raw.CreateReceiver(_topic, subscription);
        var all = new List<ServiceBusReceivedMessage>();
        while (true)
        {
            var batch = await receiver.ReceiveMessagesAsync(50, TimeSpan.FromSeconds(2), ct);
            if (batch.Count == 0)
            {
                return all;
            }

            foreach (var message in batch)
            {
                await receiver.CompleteMessageAsync(message, ct);
            }

            all.AddRange(batch);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Transport.DisposeAsync();
        await _raw.DisposeAsync();
        try
        {
            await _admin.DeleteTopicAsync(_topic);
        }
        catch (ArgumentException)
        {
            // The topic was never created, or is gone: the emulator answers a delete of a missing entity with 400.
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessagingEntityNotFound)
        {
        }
    }
}

/// <summary>Filter routing on the message-type property and the broker subject, with the emulator evaluating real rules.</summary>
[Trait("Category", "Integration")]
public sealed class EmulatorFilterRoutingTests(ServiceBusEmulatorFixture emulator)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string[] Keys(IEnumerable<ServiceBusReceivedMessage> messages) =>
        messages.Select(m => (string)m.ApplicationProperties["OrderNumber"]).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Stages two placed orders and one cancellation, relays them, and returns what each rule-bearing subscription and the unfiltered one hold.</summary>
    private async Task<(string[] Billing, string[] Audit, IReadOnlyList<ServiceBusReceivedMessage> Everything)> RouteAsync(RuleFilter billing, RuleFilter audit)
    {
        await using var world = EmulatorWorld.Create(emulator);
        await world.CreateTopologyAsync(("billing", billing), ("audit", audit), ("everything", null));
        await world.StageAsync(new OrderPlaced("SO-1", "SKU-1", 1));
        await world.StageAsync(new OrderCancelled("SO-2"));
        await world.StageAsync(new OrderPlaced("SO-3", "SKU-2", 1));
        await world.RelayAsync(Ct);
        return (Keys(await world.DrainAsync("billing", Ct)), Keys(await world.DrainAsync("audit", Ct)), await world.DrainAsync("everything", Ct));
    }

    private static string[] EvaluatorKeys(string filter, IEnumerable<ServiceBusReceivedMessage> everything) =>
        Keys(everything.Where(SqlFilterPredicate.Parse(filter).Matches));

    [Fact]
    public async Task EMULATOR_a_sql_filter_on_the_message_type_property_selects_the_messages_of_that_type()
    {
        var (billing, audit, _) = await RouteAsync(
            new SqlRuleFilter("MessageType = 'orders.order-placed'"), new SqlRuleFilter("MessageType = 'orders.order-cancelled'"));

        Assert.Equal(["SO-1", "SO-3"], billing);
        Assert.Equal(["SO-2"], audit);
    }

    [Fact]
    public async Task EMULATOR_a_prefix_filter_and_a_filter_on_the_broker_subject_agree_with_the_type_property()
    {
        var (billing, audit, _) = await RouteAsync(
            new SqlRuleFilter("MessageType LIKE 'orders.%'"), new SqlRuleFilter("sys.Label IN ('orders.order-placed', 'orders.order-cancelled')"));

        Assert.Equal(["SO-1", "SO-2", "SO-3"], billing);
        Assert.Equal(["SO-1", "SO-2", "SO-3"], audit);
    }

    [Fact]
    public async Task EMULATOR_a_filter_can_combine_the_type_with_the_business_key_property()
    {
        var (billing, audit, _) = await RouteAsync(
            new SqlRuleFilter("MessageType = 'orders.order-placed' AND OrderNumber = 'SO-3'"),
            new SqlRuleFilter("MessageType <> 'orders.order-placed' AND OrderNumber = 'SO-2'"));

        Assert.Equal(["SO-3"], billing);
        Assert.Equal(["SO-2"], audit);
    }

    [Fact]
    public async Task EMULATOR_a_filter_written_for_cloudevents_property_names_matches_nothing_on_the_plain_profile()
    {
        var (billing, _, _) = await RouteAsync(new SqlRuleFilter("ce_type = 'orders.order-placed'"), new SqlRuleFilter("MessageType = 'x'"));

        Assert.Empty(billing);
    }

    [Fact]
    public async Task EMULATOR_a_correlation_filter_on_the_subject_selects_the_messages_of_that_type()
    {
        var (billing, audit, _) = await RouteAsync(
            new CorrelationRuleFilter { Subject = "orders.order-placed" }, new CorrelationRuleFilter { ApplicationProperties = { ["MessageType"] = "orders.order-cancelled" } });

        Assert.Equal(["SO-1", "SO-3"], billing);
        Assert.Equal(["SO-2"], audit);
    }

    [Theory]
    [InlineData("MessageType = 'orders.order-placed'")]
    [InlineData("MessageType <> 'orders.order-placed'")]
    [InlineData("MessageType LIKE 'orders.%'")]
    [InlineData("MessageType NOT LIKE '%placed'")]
    [InlineData("MessageType IN ('orders.order-placed', 'x')")]
    [InlineData("sys.Label = 'orders.order-cancelled' OR OrderNumber = 'SO-1'")]
    [InlineData("NOT (OrderNumber = 'SO-1')")]
    [InlineData("EXISTS(OrderNumber) AND NOT EXISTS(Missing)")]
    [InlineData("MessageType = 'Orders.Order-Placed'")]
    [InlineData("messagetype = 'orders.order-placed'")]
    [InlineData("Missing <> 'a'")]
    public async Task EMULATOR_the_test_evaluator_routes_the_way_the_emulators_rule_engine_does(string filter)
    {
        var (billing, _, everything) = await RouteAsync(new SqlRuleFilter(filter), new SqlRuleFilter("MessageType = 'x'"));

        Assert.Equal(EvaluatorKeys(filter, everything), billing);
    }
}
