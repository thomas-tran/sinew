using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests.Lifecycle;

public class SettlementDecisionTests
{
    private static readonly Dictionary<string, string> Props = new() { ["queue"] = "orders" };

    [Fact]
    public void Reject_with_only_a_reason_has_no_description_or_properties()
    {
        var decision = SettlementDecision.Reject("NoHandler");

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.Equal("NoHandler", decision.Reason);
        Assert.Null(decision.Description);
        Assert.Null(decision.Properties);
    }

    [Fact]
    public void Reject_carries_a_description_and_properties()
    {
        var decision = SettlementDecision.Reject("NoHandler", "No handler for OrderPlaced.", Props);

        Assert.Equal("No handler for OrderPlaced.", decision.Description);
        Assert.Same(Props, decision.Properties);
    }

    [Fact]
    public void RetryLater_carries_a_description_and_properties()
    {
        var decision = SettlementDecision.RetryLater(null, "Hook failed.", Props);

        Assert.Equal(SettlementKind.RetryLater, decision.Kind);
        Assert.Equal("Hook failed.", decision.Description);
        Assert.Same(Props, decision.Properties);
    }

    [Fact]
    public void WithDetails_adds_a_description_and_properties_to_a_complete_decision()
    {
        var decision = SettlementDecision.Complete.WithDetails("Handled.", Props);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal("Handled.", decision.Description);
        Assert.Same(Props, decision.Properties);
    }

    [Fact]
    public async Task A_received_message_that_only_implements_the_three_settle_methods_still_settles_a_decision()
    {
        var recording = new RecordingReceived();
        IReceivedMessage received = recording;

        await received.SettleAsync(SettlementDecision.Reject("r", "d"), CancellationToken.None);
        await received.SettleAsync(SettlementDecision.RetryLater(System.TimeSpan.FromSeconds(3), "d"), CancellationToken.None);
        await received.SettleAsync(SettlementDecision.Complete, CancellationToken.None);

        Assert.Equal(["reject:r", "retry:00:00:03", "complete"], recording.Calls);
    }

    [Fact]
    public async Task Settling_a_deferred_decision_through_a_received_message_is_refused()
    {
        IReceivedMessage received = new RecordingReceived();

        await Assert.ThrowsAsync<System.ArgumentException>(async () => await received.SettleAsync(SettlementDecision.Deferred, CancellationToken.None));
    }

    private sealed class RecordingReceived : IReceivedMessage
    {
        public List<string> Calls { get; } = [];

        public ValueTask CompleteAsync(CancellationToken ct)
        {
            Calls.Add("complete");
            return default;
        }

        public ValueTask RetryLaterAsync(System.TimeSpan? delay, CancellationToken ct)
        {
            Calls.Add("retry:" + delay);
            return default;
        }

        public ValueTask RejectAsync(string reason, CancellationToken ct)
        {
            Calls.Add("reject:" + reason);
            return default;
        }

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }
}
