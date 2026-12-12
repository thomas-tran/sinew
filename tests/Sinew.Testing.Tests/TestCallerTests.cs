using System;

namespace Sinew.Testing.Tests;

public class TestCallerTests
{
    [Fact]
    public void Each_factory_builds_the_matching_kind_and_identity()
    {
        Assert.Equal((CallerKind.User, "u1", null), (TestCaller.User("u1").Kind, TestCaller.User("u1").UserId, TestCaller.User("u1").Tenant));
        Assert.Equal(("seller-42", "tenant-user"), (TestCaller.Tenant("seller-42").Tenant, TestCaller.Tenant("seller-42").UserId));
        Assert.Equal((CallerKind.Service, "billing"), (TestCaller.Service("billing").Kind, TestCaller.Service("billing").ServiceId));
        Assert.Equal((CallerKind.Workload, "worker"), (TestCaller.Workload("worker").Kind, TestCaller.Workload("worker").ServiceId));
        Assert.Equal((CallerKind.Device, "kiosk-1"), (TestCaller.Device("kiosk-1").Kind, TestCaller.Device("kiosk-1").ServiceId));
        Assert.Equal((CallerKind.System, "system:repricing"), (TestCaller.System("repricing").Kind, TestCaller.System("repricing").ServiceId));
    }

    [Fact]
    public void Agent_carries_the_user_it_acts_for()
    {
        var agent = TestCaller.Agent("support-bot", actingFor: "user-1");

        Assert.Equal(CallerKind.Agent, agent.Kind);
        Assert.Equal("user-1", agent.ActingFor);
    }

    [Fact]
    public void System_without_a_reason_throws() =>
        Assert.Throws<ArgumentException>(() => TestCaller.System(" "));

    [Fact]
    public void WithDeadline_keeps_the_identity_and_sets_the_deadline()
    {
        var deadline = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var caller = TestCaller.WithDeadline(TestCaller.User("u1", "tenant-a"), deadline);

        Assert.Equal(("u1", "tenant-a", deadline), (caller.UserId, caller.Tenant, caller.Deadline));
        Assert.Throws<ArgumentNullException>(() => TestCaller.WithDeadline(null!, deadline));
    }

    [Fact]
    public void WithDeadline_keeps_the_audited_reason_and_entry_of_a_system_caller()
    {
        var deadline = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var caller = (CallerContext)TestCaller.WithDeadline(TestCaller.System("repricing"), deadline);

        Assert.Equal(("repricing", "job"), (caller.Reason, caller.Entry));
    }
}
