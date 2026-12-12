using System;
using System.Linq;
using Sinew.Generators.Tests.Support;

namespace Sinew.Generators.Tests;

/// <summary>The emitted code is the product, so its shape is pinned with snapshots and a few direct checks.</summary>
public class EmissionTests
{
    [Fact]
    public void Command_route_matches_the_snapshot()
    {
        var run = GeneratorRun.Execute(Scenarios.PlaceOrder);

        Snapshot.Verify("PlaceOrder.route", run.GeneratedSource("Shop_Orders_PlaceOrder_Route.g.cs"));
    }

    [Fact]
    public void Route_with_behaviors_and_hooks_matches_the_snapshot()
    {
        var run = GeneratorRun.Execute(Scenarios.BehaviorsAndHooks);

        Snapshot.Verify("ShipOrder.route", run.GeneratedSource("Shop_Orders_ShipOrder_Route.g.cs"));
        Snapshot.Verify("GetProduct.route", run.GeneratedSource("Shop_Orders_GetProduct_Route.g.cs"));
    }

    [Fact]
    public void Route_with_authorizer_and_after_and_finally_hooks_matches_the_snapshot()
    {
        var run = GeneratorRun.Execute(Scenarios.FullRoute);

        Snapshot.Verify("GetOrderStatus.route", run.GeneratedSource("Shop_Orders_GetOrderStatus_Route.g.cs"));
    }

    [Fact]
    public void Stream_route_with_behavior_hooks_and_validation_matches_the_snapshot()
    {
        var run = GeneratorRun.Execute(Scenarios.StreamWithHooksAndBehavior);

        Snapshot.Verify("WatchStock.streamroute", run.GeneratedSource("Shop_Orders_WatchStock_Route.g.cs"));
        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void Stream_route_without_hooks_or_behaviors_calls_the_handler_directly()
    {
        var run = GeneratorRun.Execute(Scenarios.PlainStream);

        var route = run.GeneratedSource("Shop_Orders_ListProducts_Route.g.cs");

        Assert.Contains("StreamRoute<global::Shop.Orders.ListProducts, string>", route, StringComparison.Ordinal);
        Assert.Contains("RouteKind.Stream", route, StringComparison.Ordinal);
        Assert.DoesNotContain("async", route, StringComparison.Ordinal);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void Assembly_wide_behaviors_apply_only_to_the_kind_of_message_they_were_written_for()
    {
        var run = GeneratorRun.Execute(Scenarios.AssemblyBehaviorsSkipOtherKind);

        var query = run.GeneratedSource("Shop_Orders_GetProduct_Route.g.cs");
        var stream = run.GeneratedSource("Shop_Orders_ListProducts_Route.g.cs");

        Assert.Contains("Audit<", query, StringComparison.Ordinal);
        Assert.DoesNotContain("Throttle<", query, StringComparison.Ordinal);
        Assert.Contains("Throttle<", stream, StringComparison.Ordinal);
        Assert.DoesNotContain("Audit<", stream, StringComparison.Ordinal);
        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void Caller_kinds_written_as_a_complement_compile()
    {
        var run = GeneratorRun.Execute(Scenarios.CallersAsComplement);

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void Event_route_matches_the_snapshot()
    {
        var run = GeneratorRun.Execute(Scenarios.OrderPlacedEvent);

        Snapshot.Verify("OrderPlaced.eventroute", run.GeneratedSource("Shop_Orders_OrderPlaced_EventRoute.g.cs"));
    }

    [Fact]
    public void Event_route_carries_the_access_attribute_of_the_event()
    {
        var run = GeneratorRun.Execute(Scenarios.ProtectedEvent);

        var route = run.GeneratedSource("Shop_Orders_RefundIssued_EventRoute.g.cs");

        Assert.Contains("AccessLevel.Protected, \"Refunds.Publish\", (global::Sinew.CallerKinds)2", route, StringComparison.Ordinal);
    }

    [Fact]
    public void Module_registration_matches_the_snapshot()
    {
        var run = GeneratorRun.ExecuteAll("Shop.Orders", Scenarios.PlaceOrder, Scenarios.OrderPlacedEvent);

        Snapshot.Verify("Module", run.GeneratedSource("Sinew.Module.g.cs"));
    }

    [Fact]
    public void Manifest_attributes_match_the_snapshot()
    {
        var run = GeneratorRun.ExecuteAll("Shop.Orders", Scenarios.PlaceOrder, Scenarios.OrderPlacedEvent);

        Snapshot.Verify("Manifest", run.GeneratedSource("Sinew.Manifest.g.cs"));
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void Manifest_lists_every_route_kind_in_route_id_order()
    {
        var run = GeneratorRun.ExecuteAll("Shop.Orders", Scenarios.StreamWithHooksAndBehavior, Scenarios.FullRoute, Scenarios.OrderPlacedEvent);

        var manifest = run.GeneratedSource("Sinew.Manifest.g.cs");

        var ids = new[] { "Shop.Orders.GetOrderStatus", "Shop.Orders.OrderPlaced", "Shop.Orders.WatchStock" }
            .Select(id => manifest.IndexOf($"SinewRoute(\"{id}\"", StringComparison.Ordinal))
            .ToArray();
        Assert.All(ids, index => Assert.True(index > 0));
        Assert.Equal(ids.Order(), ids);
        Assert.Contains("RouteKind.Stream", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void Assembly_without_routes_emits_no_manifest()
    {
        var run = GeneratorRun.Execute(Scenarios.EventWithoutHandlers);

        Assert.DoesNotContain(run.Result.Results[0].GeneratedSources, s => s.HintName == "Sinew.Manifest.g.cs");
    }

    [Fact]
    public void Polymorphic_handler_is_registered_for_every_event_that_implements_the_interface()
    {
        var run = GeneratorRun.Execute(Scenarios.PolymorphicEventHandler);

        var cancelled = run.GeneratedSource("Shop_Orders_OrderCancelled_EventRoute.g.cs");
        var shipped = run.GeneratedSource("Shop_Orders_OrderShipped_EventRoute.g.cs");

        Assert.Contains("AuditOrderEvents", cancelled, StringComparison.Ordinal);
        Assert.Contains("AuditOrderEvents", shipped, StringComparison.Ordinal);
    }

    [Fact]
    public void Module_name_is_the_last_segment_of_the_assembly_name()
    {
        var run = GeneratorRun.Execute(Scenarios.PlaceOrder, assemblyName: "Acme.Storefront.Checkout");

        Assert.Contains("AddCheckoutModule", run.GeneratedSource("Sinew.Module.g.cs"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Shop.Orders", "Orders")]
    [InlineData("Orders", "Orders")]
    [InlineData("Acme.2Fast", "Module2Fast")]
    [InlineData("Acme.Order-Service", "OrderService")]
    public void ModuleName_yields_a_valid_identifier(string assemblyName, string expected) =>
        Assert.Equal(expected, RoutePlanner.ModuleName(assemblyName));

    [Fact]
    public void Output_is_deterministic_across_runs()
    {
        var first = GeneratorRun.Execute(Scenarios.BehaviorsAndHooks);
        var second = GeneratorRun.Execute(Scenarios.BehaviorsAndHooks);

        var firstSources = first.Result.Results[0].GeneratedSources.Select(s => (s.HintName, Text: s.SourceText.ToString()));
        var secondSources = second.Result.Results[0].GeneratedSources.Select(s => (s.HintName, Text: s.SourceText.ToString()));
        Assert.Equal(firstSources, secondSources);
    }
}
