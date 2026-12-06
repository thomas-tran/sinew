using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using static Sinew.Messaging.Tests.Lifecycle.ConsumerLifecycleTests;

namespace Sinew.Messaging.Tests.Lifecycle;

public class FailurePolicyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FailureContext Context(int deliveryCount) =>
        new("inventory", new EnvelopeHeader
        {
            Id = "m-1",
            Source = "/orders",
            Contract = new ContractKey("orders.order-placed", 1),
            Time = DateTimeOffset.UnixEpoch,
            ContentType = "application/json",
        }, deliveryCount, ConsumerStage.Handler, new InvalidOperationException("boom"));

    [Fact]
    public async Task ExponentialRetry_doubles_the_delay_up_to_the_maximum_then_rejects_on_the_last_attempt()
    {
        var policy = FailurePolicies.ExponentialRetry(maxAttempts: 5, baseDelay: TimeSpan.FromSeconds(1), maxDelay: TimeSpan.FromSeconds(3));

        var decisions = new List<FailureDecision>();
        for (var delivery = 1; delivery <= 5; delivery++)
        {
            decisions.Add(await policy.DecideAsync(Context(delivery), Ct));
        }

        Assert.All(decisions[..4], d => Assert.Equal(FailureAction.RetryLater, d.Action));
        Assert.Equal(
            new TimeSpan?[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3) },
            decisions[..4].ConvertAll(d => d.Delay));
        Assert.Equal(FailureAction.Reject, decisions[4].Action);
        Assert.Equal(RejectReason.RetriesExhausted, decisions[4].Reason);
    }

    [Fact]
    public void ExponentialRetry_refuses_settings_that_cannot_work()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FailurePolicies.ExponentialRetry(maxAttempts: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => FailurePolicies.ExponentialRetry(baseDelay: TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => FailurePolicies.ExponentialRetry(baseDelay: TimeSpan.FromSeconds(5), maxDelay: TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task BrokerManaged_always_abandons_without_a_delay_and_never_counts_attempts()
    {
        var policy = FailurePolicies.BrokerManaged;

        var first = await policy.DecideAsync(Context(1), Ct);
        var later = await policy.DecideAsync(Context(1_000), Ct);

        Assert.Equal(FailureDecision.Abandon(), first);
        Assert.Equal(FailureDecision.Abandon(), later);
        Assert.Null(first.Delay);
    }

    [Fact]
    public async Task Custom_policy_decides_from_the_context()
    {
        var policy = FailurePolicies.Custom((context, _) => new ValueTask<FailureDecision>(
            context.Exception is TimeoutException ? FailureDecision.RetryLater(TimeSpan.FromMinutes(1)) : FailureDecision.Reject("Poison", "Not transient.")));

        var timeout = await policy.DecideAsync(Context(1) with { Exception = new TimeoutException() }, Ct);
        var other = await policy.DecideAsync(Context(1), Ct);

        Assert.Equal(TimeSpan.FromMinutes(1), timeout.Delay);
        Assert.Equal("Poison", other.Reason);
        Assert.Equal("Not transient.", other.Description);
    }

    [Fact]
    public void Reject_needs_a_reason()
    {
        Assert.Throws<ArgumentException>(() => FailureDecision.Reject(""));
    }

    [Fact]
    public async Task The_consumer_with_BrokerManaged_abandons_on_every_failure_and_calls_OnFailed_once_per_delivery()
    {
        await using var shop = new ShopHarness();
        var failedCalls = 0;
        var consumer = Consumer(shop, o =>
        {
            o.FailurePolicy = FailurePolicies.BrokerManaged;
            o.OnFailed = (_, _) =>
            {
                failedCalls++;
                return default;
            };
        }).Handle<OrderPlaced>((_, _, _) => throw new InvalidOperationException("boom"));
        var message = Placed(shop);

        var first = await consumer.OnMessageAsync(Envelope(message, 1), Ct);
        var hundredth = await consumer.OnMessageAsync(Envelope(message, 100), Ct);

        Assert.Equal(SettlementKind.RetryLater, first.Kind);
        Assert.Null(first.Delay);
        Assert.Equal(SettlementKind.RetryLater, hundredth.Kind);
        Assert.Equal(2, failedCalls);
    }

    [Fact]
    public async Task The_consumer_uses_the_custom_policys_reject_and_carries_its_description()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop, o => o.FailurePolicy = FailurePolicies.Custom((_, _) =>
            new ValueTask<FailureDecision>(FailureDecision.Reject("Poison", "Not transient."))))
            .Handle<OrderPlaced>((_, _, _) => throw new InvalidOperationException("boom"));

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.Equal("Poison", decision.Reason);
        Assert.Equal("Not transient.", decision.Description);
    }

    [Fact]
    public async Task A_configured_policy_replaces_the_attempt_settings_of_the_options()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop, o =>
        {
            o.MaxDeliveryAttempts = 1;
            o.FailurePolicy = FailurePolicies.ExponentialRetry(maxAttempts: 10);
        }).Handle<OrderPlaced>((_, _, _) => throw new InvalidOperationException("boom"));

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop), 3), Ct);

        Assert.Equal(SettlementKind.RetryLater, decision.Kind);
    }

    [Fact]
    public async Task A_policy_that_throws_reaches_the_receiver_so_the_broker_redelivers()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop, o => o.FailurePolicy = FailurePolicies.Custom((_, _) => throw new InvalidOperationException("policy bug")))
            .Handle<OrderPlaced>((_, _, _) => throw new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct));
    }

    [Fact]
    public async Task A_RejectMessageException_skips_the_policy()
    {
        await using var shop = new ShopHarness();
        var policyCalls = 0;
        var consumer = Consumer(shop, o => o.FailurePolicy = FailurePolicies.Custom((_, _) =>
        {
            policyCalls++;
            return new ValueTask<FailureDecision>(FailureDecision.Abandon());
        })).Handle<OrderPlaced>((_, _, _) => throw new RejectMessageException("OutOfStock", "No stock."));

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.Equal(0, policyCalls);
    }
}
