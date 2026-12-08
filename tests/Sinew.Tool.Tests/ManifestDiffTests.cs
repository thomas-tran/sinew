using System;
using System.Linq;
using Sinew.Infrastructure;

namespace Sinew.Tool.Tests;

/// <summary>One test per rule of the diff, each with the smallest before and after.</summary>
public class ManifestDiffTests
{
    private static RouteDescriptor Route(
        string id = "Shop.Orders.GetOrderStatus",
        RouteKind kind = RouteKind.Query,
        AccessLevel access = AccessLevel.Protected,
        string? policy = "Orders.Read",
        CallerKinds callers = CallerKinds.User,
        bool validation = false,
        bool authorizer = false,
        params string[] pipeline) =>
        new(id, kind, access, policy, callers, validation, authorizer, pipeline);

    private static ManifestChange[] Compare(RouteDescriptor[] baseline, RouteDescriptor[] current) =>
        [.. ManifestDiff.Compare(baseline, current)];

    private static ManifestChange Single(RouteDescriptor before, RouteDescriptor after) =>
        Assert.Single(Compare([before], [after]));

    [Fact]
    public void Compare_when_manifests_are_equal_reports_nothing()
    {
        var route = Route(pipeline: ["Telemetry", "Handler:Shop.Orders.GetOrderStatusHandler"]);

        Assert.Empty(Compare([route], [route]));
    }

    [Fact]
    public void Compare_when_a_caller_kind_is_added_reports_widening_A2()
    {
        var change = Single(Route(callers: CallerKinds.User), Route(callers: CallerKinds.User | CallerKinds.Agent));

        Assert.Equal((ChangeClass.Widening, "A2", "Shop.Orders.GetOrderStatus"), (change.Class, change.Rule, change.RouteId));
        Assert.Contains("Agent", change.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_when_a_caller_kind_is_removed_reports_narrowing_A10()
    {
        var change = Single(Route(callers: CallerKinds.User | CallerKinds.Agent), Route(callers: CallerKinds.User));

        Assert.Equal((ChangeClass.Narrowing, "A10"), (change.Class, change.Rule));
        Assert.Contains("Agent", change.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_when_a_protected_route_loses_its_policy_reports_widening_A4()
    {
        var change = Single(Route(policy: "Orders.Read"), Route(policy: null));

        Assert.Equal((ChangeClass.Widening, "A4"), (change.Class, change.Rule));
        Assert.Contains("Orders.Read", change.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_when_the_policy_name_changes_reports_widening_A4_because_a_reviewer_must_decide_if_it_is_weaker()
    {
        var change = Single(Route(policy: "Orders.Read"), Route(policy: "Orders.ReadOwn"));

        Assert.Equal((ChangeClass.Widening, "A4"), (change.Class, change.Rule));
        Assert.Contains("Orders.ReadOwn", change.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_when_a_protected_route_gains_a_policy_reports_narrowing_A10()
    {
        var change = Single(Route(policy: null), Route(policy: "Orders.Read"));

        Assert.Equal((ChangeClass.Narrowing, "A10"), (change.Class, change.Rule));
    }

    [Fact]
    public void Compare_when_an_internal_route_becomes_protected_reports_widening_A1()
    {
        var change = Single(
            Route(access: AccessLevel.Internal, policy: null, callers: CallerKinds.None),
            Route(access: AccessLevel.Protected, policy: "Orders.Read", callers: CallerKinds.User));

        Assert.Equal((ChangeClass.Widening, "A1"), (change.Class, change.Rule));
    }

    [Fact]
    public void Compare_when_a_protected_route_becomes_internal_reports_narrowing_A10()
    {
        var change = Single(
            Route(access: AccessLevel.Protected, policy: "Orders.Read", callers: CallerKinds.User),
            Route(access: AccessLevel.Internal, policy: null, callers: CallerKinds.None));

        Assert.Equal((ChangeClass.Narrowing, "A10"), (change.Class, change.Rule));
    }

    [Fact]
    public void Compare_when_a_protected_route_is_added_reports_widening_A1()
    {
        var change = Assert.Single(Compare([], [Route()]));

        Assert.Equal((ChangeClass.Widening, "A1", "Shop.Orders.GetOrderStatus"), (change.Class, change.Rule, change.RouteId));
    }

    [Fact]
    public void Compare_when_an_internal_route_is_added_reports_changed_R1()
    {
        var change = Assert.Single(Compare([], [Route(access: AccessLevel.Internal, policy: null, callers: CallerKinds.None)]));

        Assert.Equal((ChangeClass.Changed, "R1"), (change.Class, change.Rule));
    }

    [Fact]
    public void Compare_when_a_protected_route_is_removed_reports_narrowing_A10()
    {
        var change = Assert.Single(Compare([Route()], []));

        Assert.Equal((ChangeClass.Narrowing, "A10"), (change.Class, change.Rule));
    }

    [Fact]
    public void Compare_when_an_internal_route_is_removed_reports_changed_R1()
    {
        var change = Assert.Single(Compare([Route(access: AccessLevel.Internal, policy: null, callers: CallerKinds.None)], []));

        Assert.Equal((ChangeClass.Changed, "R1"), (change.Class, change.Rule));
    }

    [Fact]
    public void Compare_when_a_resource_authorizer_is_removed_reports_widening_A5()
    {
        var change = Single(Route(authorizer: true), Route(authorizer: false));

        Assert.Equal((ChangeClass.Widening, "A5"), (change.Class, change.Rule));
    }

    [Fact]
    public void Compare_when_a_resource_authorizer_is_added_reports_narrowing_A10()
    {
        var change = Single(Route(authorizer: false), Route(authorizer: true));

        Assert.Equal((ChangeClass.Narrowing, "A10"), (change.Class, change.Rule));
    }

    [Fact]
    public void Compare_when_validation_is_removed_reports_changed_A11()
    {
        var change = Single(Route(validation: true), Route(validation: false));

        Assert.Equal((ChangeClass.Changed, "A11"), (change.Class, change.Rule));
        Assert.Contains("validation", change.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compare_when_a_stage_is_added_to_the_pipeline_reports_changed_A11_naming_the_stage()
    {
        var change = Single(
            Route(pipeline: ["Telemetry", "Handler:H"]),
            Route(pipeline: ["Telemetry", "Behavior:Shop.Platform.AgentAudit", "Handler:H"]));

        Assert.Equal((ChangeClass.Changed, "A11"), (change.Class, change.Rule));
        Assert.Contains("+ Behavior:Shop.Platform.AgentAudit", change.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_when_a_stage_is_removed_from_the_pipeline_reports_changed_A11_naming_the_stage()
    {
        var change = Single(
            Route(pipeline: ["Telemetry", "Behavior:Shop.Platform.TenantAudit", "Handler:H"]),
            Route(pipeline: ["Telemetry", "Handler:H"]));

        Assert.Contains("- Behavior:Shop.Platform.TenantAudit", change.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_when_stages_are_only_reordered_reports_changed_A11()
    {
        var change = Single(
            Route(pipeline: ["Behavior:A", "Behavior:B", "Handler:H"]),
            Route(pipeline: ["Behavior:B", "Behavior:A", "Handler:H"]));

        Assert.Equal((ChangeClass.Changed, "A11"), (change.Class, change.Rule));
        Assert.Contains("order", change.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compare_when_the_route_kind_changes_reports_changed_R1()
    {
        var change = Single(Route(kind: RouteKind.Query), Route(kind: RouteKind.Command));

        Assert.Equal((ChangeClass.Changed, "R1"), (change.Class, change.Rule));
    }

    [Fact]
    public void Compare_when_the_callers_of_an_internal_route_differ_reports_nothing_because_they_are_not_enforced()
    {
        var before = Route(access: AccessLevel.Internal, policy: null, callers: CallerKinds.None);
        var after = Route(access: AccessLevel.Internal, policy: null, callers: CallerKinds.User);

        Assert.Empty(Compare([before], [after]));
    }

    [Fact]
    public void Compare_reports_each_change_of_one_route_once_ordered_by_route_then_rule()
    {
        var before = new[]
        {
            Route("B.Second", callers: CallerKinds.User, authorizer: true),
            Route("A.First", callers: CallerKinds.User),
        };
        var after = new[]
        {
            Route("B.Second", callers: CallerKinds.User | CallerKinds.Agent, authorizer: false),
            Route("A.First", callers: CallerKinds.User | CallerKinds.Device),
        };

        var changes = Compare(before, after);

        Assert.Equal([("A.First", "A2"), ("B.Second", "A2"), ("B.Second", "A5")], changes.Select(c => (c.RouteId, c.Rule)));
    }
}
