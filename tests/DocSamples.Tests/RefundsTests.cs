using System;
using System.Threading;
using System.Threading.Tasks;
using DocSamples.Refunds;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.Testing;

namespace DocSamples.Tests;

public class RefundsTests
{
    private static readonly Guid LostParcel = Guid.Parse("0193f0c2-6a4e-7c1d-9b52-3f1e8a7d2c40");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // #region test-host
    private static ValueTask<TestHost> StartAsync()
    {
        var desk = new RefundDesk();
        desk.Open(new RefundCase(LostParcel, Paid: 59.98m, Carrier: "AusPost", TrackingStatus: "Lost in transit"));

        return TestHost.StartAsync(
            modules: s => s.AddDocSamplesModule(),
            services: s =>
            {
                s.AddSingleton(desk);
                s.AddSingleton(new RefundApprovers("manager-1"));
                s.AddSingleton<IAccessPolicyEvaluator, RefundPolicies>();
            });
    }
    // #endregion test-host

    // #region test-assistant-reads
    [Fact]
    public async Task The_assistant_reads_the_refund_case()
    {
        await using var host = await StartAsync();

        var refundCase = await host.SendAsync(new GetRefundCase(LostParcel), TestCaller.Agent("support-assistant", actingFor: "support-7"), Ct);

        Assert.Equal("Lost in transit", refundCase!.TrackingStatus);
    }
    // #endregion test-assistant-reads

    // #region test-other-callers
    [Fact]
    public async Task The_assistant_the_marketplace_integration_and_the_nightly_job_cannot_approve()
    {
        await using var host = await StartAsync();
        ICallerContext[] callers =
        [
            TestCaller.Agent("support-assistant", actingFor: "manager-1"),
            TestCaller.Service("marketplace"),
            TestCaller.System("nightly-returns"),
        ];

        foreach (var caller in callers)
        {
            var result = await host.TrySendAsync(new ApproveRefund(LostParcel), caller, Ct);

            Assert.Equal(FailureKind.Denied, result.Failure);
            Assert.Equal("caller-kind-not-allowed", result.Problem!.Code);
        }

        Assert.Null(host.Services.GetRequiredService<RefundDesk>().Approved(LostParcel));
    }
    // #endregion test-other-callers

    // #region test-staff
    [Fact]
    public async Task A_support_agent_is_denied_and_a_manager_approves()
    {
        await using var host = await StartAsync();

        var denied = await host.TrySendAsync(new ApproveRefund(LostParcel), TestCaller.User("support-7"), Ct);
        var decision = await host.SendAsync(new ApproveRefund(LostParcel), TestCaller.User("manager-1"), Ct);

        Assert.Equal("policy-denied", denied.Problem!.Code);
        Assert.Equal(new RefundDecision(LostParcel, 59.98m, "manager-1"), decision);
    }
    // #endregion test-staff

    [Fact]
    public async Task A_second_approval_is_a_conflict()
    {
        await using var host = await StartAsync();
        await host.SendAsync(new ApproveRefund(LostParcel), TestCaller.User("manager-1"), Ct);

        var again = await host.TrySendAsync(new ApproveRefund(LostParcel), TestCaller.User("manager-1"), Ct);

        Assert.Equal(FailureKind.Conflict, again.Failure);
        Assert.Equal("refund-already-approved", again.Problem!.Code);
    }

    [Fact]
    public async Task Approving_an_order_without_a_case_is_NotFound()
    {
        await using var host = await StartAsync();

        var result = await host.TrySendAsync(new ApproveRefund(Guid.Empty), TestCaller.User("manager-1"), Ct);

        Assert.Equal(FailureKind.NotFound, result.Failure);
    }
}
