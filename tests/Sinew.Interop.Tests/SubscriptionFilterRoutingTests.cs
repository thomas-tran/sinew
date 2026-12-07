using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;

namespace Sinew.Interop.Tests;

// SYNTHETIC. The messages are invented. The filter evaluator (SqlFilterPredicate) is test code, not the broker's: the fake namespace has
// no subscription filters, so every subscription receives every message and the predicate is applied to what each one holds. A pass shows
// that the property a filter needs is present, under the configured name, with the exact value. It does not show that a real
// subscription rule with the same text routes the same way.

/// <summary>The evaluator's own behaviour, so a routing result is not trusted to an unchecked evaluator.</summary>
public sealed class SqlFilterPredicateTests
{
    private static Func<string, object?> Props(params (string Name, object Value)[] pairs)
    {
        var map = pairs.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        return name => map.GetValueOrDefault(name);
    }

    [Theory]
    [InlineData("MessageType = 'orders.order-placed'", true)]
    [InlineData("MessageType = 'orders.order-cancelled'", false)]
    [InlineData("MessageType <> 'orders.order-cancelled'", true)]
    [InlineData("MessageType != 'orders.order-placed'", false)]
    [InlineData("MessageType LIKE 'orders.%'", true)]
    [InlineData("MessageType LIKE 'orders.order-p_aced'", true)]
    [InlineData("MessageType NOT LIKE 'orders.%'", false)]
    [InlineData("MessageType IN ('orders.order-placed', 'orders.order-cancelled')", true)]
    [InlineData("MessageType NOT IN ('orders.order-placed')", false)]
    [InlineData("MessageType = 'orders.order-placed' AND Producer = 'shop-orders'", true)]
    [InlineData("MessageType = 'orders.order-cancelled' OR Producer = 'shop-orders'", true)]
    [InlineData("NOT (MessageType = 'orders.order-placed')", false)]
    [InlineData("(MessageType = 'x' OR MessageType = 'orders.order-placed') AND Producer = 'shop-orders'", true)]
    [InlineData("[MessageType] = 'orders.order-placed'", true)]
    [InlineData("Quantity > 1 AND Quantity <= 2", true)]
    [InlineData("Quantity = 2.0", true)]
    [InlineData("Flag = TRUE", true)]
    [InlineData("EXISTS(Producer)", true)]
    [InlineData("EXISTS(Missing)", false)]
    [InlineData("Missing IS NULL", true)]
    [InlineData("Producer IS NOT NULL", true)]
    [InlineData("Producer = 'it''s'", false)]
    public void Predicates_evaluate_over_the_properties_a_message_carries(string predicate, bool expected)
    {
        var lookup = Props(("MessageType", "orders.order-placed"), ("Producer", "shop-orders"), ("Quantity", 2), ("Flag", true));

        Assert.Equal(expected, SqlFilterPredicate.Parse(predicate).Matches(lookup));
    }

    [Fact]
    public void A_comparison_with_a_missing_property_is_false_even_when_negated_by_not_equal()
    {
        var lookup = Props(("Producer", "shop-orders"));

        Assert.False(SqlFilterPredicate.Parse("MessageType = 'a'").Matches(lookup));
        Assert.False(SqlFilterPredicate.Parse("MessageType <> 'a'").Matches(lookup));
    }

    [Fact]
    public void String_comparison_is_case_sensitive_and_a_name_is_matched_exactly()
    {
        var lookup = Props(("MessageType", "orders.order-placed"));

        Assert.False(SqlFilterPredicate.Parse("MessageType = 'Orders.Order-Placed'").Matches(lookup));
        Assert.False(SqlFilterPredicate.Parse("messagetype = 'orders.order-placed'").Matches(lookup));
    }

    [Theory]
    [InlineData("MessageType = ")]
    [InlineData("MessageType = 'open")]
    [InlineData("MessageType == 'a'")]
    [InlineData("(MessageType = 'a'")]
    [InlineData("MessageType = 'a' extra")]
    public void A_predicate_that_does_not_parse_is_refused_not_guessed(string predicate)
    {
        Assert.Throws<FormatException>(() => SqlFilterPredicate.Parse(predicate));
    }

    [Fact]
    public void System_properties_read_the_subject_correlation_id_and_message_id_of_a_message()
    {
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(messageId: "m-1", correlationId: "c-1", subject: "orders.order-placed");

        Assert.True(SqlFilterPredicate.Parse("sys.Label = 'orders.order-placed' AND sys.CorrelationId = 'c-1' AND sys.MessageId = 'm-1'").Matches(message));
    }
}

/// <summary>Filter routing on the message-type property, applied to what Sinew writes through the Service Bus transport.</summary>
public sealed class SubscriptionFilterRoutingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(string[] Billing, string[] Audit)> RouteAsync(string billingFilter, string auditFilter)
    {
        await using var world = new ServiceBusWorld();
        await world.StageAsync(new OrderPlaced("SO-1", "SKU-1", 1));
        await world.StageAsync(new OrderCancelled("SO-2"));
        await world.StageAsync(new OrderPlaced("SO-3", "SKU-2", 1));
        await world.RelayAsync(Ct);

        var billing = SqlFilterPredicate.Parse(billingFilter);
        var audit = SqlFilterPredicate.Parse(auditFilter);
        return (
            Keys(await world.ReadRawAsync(ServiceBusWorld.OrdersTopic, "billing", ct: Ct), billing),
            Keys(await world.ReadRawAsync(ServiceBusWorld.OrdersTopic, "audit", ct: Ct), audit));
    }

    private static string[] Keys(IReadOnlyList<ServiceBusReceivedMessage> messages, SqlFilterPredicate filter) =>
        messages.Where(filter.Matches).Select(m => (string)m.ApplicationProperties["OrderNumber"]).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task SYNTHETIC_a_filter_on_the_message_type_property_selects_the_messages_of_that_type()
    {
        var (billing, audit) = await RouteAsync("MessageType = 'orders.order-placed'", "MessageType = 'orders.order-cancelled'");

        Assert.Equal(["SO-1", "SO-3"], billing);
        Assert.Equal(["SO-2"], audit);
    }

    [Fact]
    public async Task SYNTHETIC_a_prefix_filter_and_a_filter_on_the_broker_subject_agree_with_the_type_property()
    {
        var (billing, audit) = await RouteAsync("MessageType LIKE 'orders.%'", "sys.Label IN ('orders.order-placed', 'orders.order-cancelled')");

        Assert.Equal(["SO-1", "SO-2", "SO-3"], billing);
        Assert.Equal(["SO-1", "SO-2", "SO-3"], audit);
    }

    [Fact]
    public async Task SYNTHETIC_a_filter_can_combine_the_type_with_the_business_key_property()
    {
        var (billing, audit) = await RouteAsync("MessageType = 'orders.order-placed' AND OrderNumber = 'SO-3'", "MessageType <> 'orders.order-placed' AND OrderNumber = 'SO-2'");

        Assert.Equal(["SO-3"], billing);
        Assert.Equal(["SO-2"], audit);
    }

    [Fact]
    public async Task SYNTHETIC_a_filter_written_for_cloudevents_property_names_matches_nothing_on_the_plain_profile()
    {
        // Guards the claim in the adoption guide: a partner's existing rules keep working only because the profile writes their property
        // names. A rule on the CloudEvents attribute names would silently route nothing.
        var (billing, _) = await RouteAsync("ce_type = 'orders.order-placed'", "MessageType = 'x'");

        Assert.Empty(billing);
    }
}
