using System;
using System.Threading;
using System.Threading.Tasks;
using DocSamples.Lifecycle;
using Sinew.Messaging;

namespace DocSamples.Tests;

public class LifecycleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ValueTask<FailureDecision> Decide(Exception exception, int deliveryCount) =>
        LifecycleSetup.RetryOnlyWhatMayRecover().DecideAsync(new FailureContext("shipping-consumer", null!, deliveryCount, ConsumerStage.Handler, exception), Ct);

    [Fact]
    public async Task The_custom_policy_rejects_bad_input_at_once()
    {
        var decision = await Decide(new ArgumentException("bad"), 1);

        Assert.Equal(FailureAction.Reject, decision.Action);
        Assert.Equal("invalid-input", decision.Reason);
    }

    [Fact]
    public async Task The_custom_policy_retries_a_timeout_with_a_growing_delay_then_gives_up()
    {
        var second = await Decide(new TimeoutException(), 2);
        var third = await Decide(new TimeoutException(), 3);

        Assert.Equal((FailureAction.RetryLater, TimeSpan.FromSeconds(60)), (second.Action, second.Delay));
        Assert.Equal((FailureAction.Reject, RejectReason.RetriesExhausted), (third.Action, third.Reason));
    }

    [Fact]
    public async Task The_custom_policy_leaves_other_failures_to_the_broker()
    {
        var decision = await Decide(new InvalidOperationException(), 1);

        Assert.Equal((FailureAction.RetryLater, (TimeSpan?)null), (decision.Action, decision.Delay));
    }

    [Fact]
    public void The_policy_numbers_in_the_guide_are_accepted()
    {
        Assert.NotNull(FailurePolicies.ExponentialRetry(maxAttempts: 8, baseDelay: TimeSpan.FromSeconds(2), maxDelay: TimeSpan.FromMinutes(1)));
    }
}
