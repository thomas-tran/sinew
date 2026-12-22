using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Sinew.Generators.Tests.Support;

namespace Sinew.Generators.Tests;

/// <summary>An IDE re-runs the generator on every keystroke, so an edit that cannot change the output must not redo the work.</summary>
public class IncrementalityTests
{
    private static readonly IncrementalStepRunReason[] Reusable = [IncrementalStepRunReason.Cached, IncrementalStepRunReason.Unchanged];

    [Fact]
    public void Unrelated_edit_reuses_every_step()
    {
        var first = GeneratorRun.Execute(Scenarios.BehaviorsAndHooks);

        var second = first.Edit(_ => first.WithSource("namespace Shop.Unrelated; public sealed class Helper { public int Add(int a, int b) => a + b; }"));

        AssertReused(second, SinewGenerator.Steps.Types);
        AssertReused(second, SinewGenerator.Steps.Assembly);
        AssertOutputsReused(second);
    }

    [Fact]
    public void Editing_a_handler_body_in_its_own_file_reuses_the_facts_of_every_type()
    {
        const string message = "namespace Shop.Orders; public sealed record Cancel(string OrderId) : Sinew.ICommand;";
        const string handler = "namespace Shop.Orders; public sealed class CancelHandler : Sinew.ICommandHandler<Cancel> { public System.Threading.Tasks.ValueTask HandleAsync(Cancel command, System.Threading.CancellationToken ct) => default; }";
        var first = GeneratorRun.ExecuteAll("Shop.Orders", message, handler);
        var handlerTree = first.Input.SyntaxTrees.Last();
        var edited = handlerTree.WithChangedText(SourceText.From(handlerTree.ToString().Replace("=> default;", "{ System.GC.KeepAlive(command); return default; }", System.StringComparison.Ordinal)));

        var second = first.Edit(c => c.ReplaceSyntaxTree(handlerTree, edited));

        AssertReused(second, SinewGenerator.Steps.Types);
        AssertOutputsReused(second);
    }

    [Fact]
    public void Unrelated_edit_reuses_every_step_when_a_behavior_is_applied_to_events_only()
    {
        var first = GeneratorRun.Execute(Scenarios.AssemblyBehaviorOverEventsAndQueries(", Namespace = \"Shop.Events\""), "Shop");
        Assert.Single(first.Diagnostics);

        var second = first.Edit(_ => first.WithSource("namespace Shop.Unrelated; public sealed class Helper { public int Add(int a, int b) => a + b; }"));

        AssertReused(second, SinewGenerator.Steps.Types);
        AssertReused(second, SinewGenerator.Steps.Assembly);
        AssertOutputsReused(second);
    }

    [Fact]
    public void Unrelated_edit_reuses_every_step_when_route_file_names_are_shortened()
    {
        var first = GeneratorRun.Execute(OpenGenericScenarios.LongClosedNames, "Northwind.Catalog");

        var second = first.Edit(_ => first.WithSource("namespace Shop.Unrelated; public sealed class Helper { public int Add(int a, int b) => a + b; }"));

        AssertReused(second, SinewGenerator.Steps.ClosedMessages);
        AssertOutputsReused(second);
    }

    [Fact]
    public void Adding_a_query_to_the_namespace_of_the_events_removes_SNW0017()
    {
        var first = GeneratorRun.Execute(Scenarios.AssemblyBehaviorOverEventsAndQueries(", Namespace = \"Shop.Events\""), "Shop");

        var second = first.Edit(_ => first.WithSource("""
            namespace Shop.Events;
            public sealed record GetReceipt(string Id) : Sinew.IQuery<string>;
            public sealed class GetReceiptHandler : Sinew.IQueryHandler<GetReceipt, string>
            {
                public System.Threading.Tasks.ValueTask<string> HandleAsync(GetReceipt query, System.Threading.CancellationToken ct) => new(query.Id);
            }
            """));

        Assert.Equal("SNW0017", Assert.Single(first.Diagnostics).Id);
        Assert.Empty(second.Diagnostics);
    }

    [Fact]
    public void Unrelated_edit_reuses_every_step_when_the_project_has_batch_handlers()
    {
        var first = GeneratorRun.ExecuteAll(
            "Shop.Orders", BatchScenarios.MessagingStub, BatchScenarios.MixedLifetimes, "namespace Shop.Returns;" + RegisterByHand("string"));

        var second = first.Edit(_ => first.WithSource("namespace Shop.Unrelated; public sealed class Helper { public int Add(int a, int b) => a + b; }"));

        AssertReused(second, SinewGenerator.Steps.Types);
        AssertReused(second, SinewGenerator.Steps.BatchRegistrations);
        AssertOutputsReused(second);
    }

    [Fact]
    public void Registering_a_batch_handler_by_hand_removes_it_from_the_module()
    {
        var first = GeneratorRun.ExecuteAll("Shop.Orders", BatchScenarios.MessagingStub, BatchScenarios.MixedLifetimes);

        var second = first.Edit(_ => first.WithSource("namespace Shop.Orders;" + RegisterByHand("OrderPlaced")));

        Assert.Contains("ImportOrders", first.GeneratedSource("Sinew.Module.g.cs"), System.StringComparison.Ordinal);
        Assert.DoesNotContain("ImportOrders", second.GeneratedSource("Sinew.Module.g.cs"), System.StringComparison.Ordinal);
        Assert.Contains("ImportStock", second.GeneratedSource("Sinew.Module.g.cs"), System.StringComparison.Ordinal);
    }

    private static string RegisterByHand(string contract) => $$"""
         public static class Setup
        {
            public static void Configure(Microsoft.Extensions.DependencyInjection.IServiceCollection services) =>
                Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<Sinew.Messaging.IBatchHandler<{{contract}}>>(services, static _ => null!);
        }
        """;

    [Fact]
    public void Adding_a_handler_changes_the_event_route()
    {
        var first = GeneratorRun.Execute(Scenarios.OrderPlacedEvent);

        var second = first.Edit(_ => first.WithSource("""
            namespace Shop.Orders;
            public sealed class TrackAnalytics : Sinew.IEventHandler<OrderPlaced>
            {
                public System.Threading.Tasks.ValueTask HandleAsync(OrderPlaced evt, System.Threading.CancellationToken ct) => default;
            }
            """));

        Assert.Contains("TrackAnalytics", second.GeneratedSource("Shop_Orders_OrderPlaced_EventRoute.g.cs"), System.StringComparison.Ordinal);
        Assert.DoesNotContain("TrackAnalytics", first.GeneratedSource("Shop_Orders_OrderPlaced_EventRoute.g.cs"), System.StringComparison.Ordinal);
    }

    private static void AssertReused(GeneratorRun run, string step)
    {
        var reasons = run.Result.Results[0].TrackedSteps[step].SelectMany(s => s.Outputs).Select(o => o.Reason).ToList();
        Assert.NotEmpty(reasons); // an empty sequence would let Assert.All pass without checking anything
        Assert.All(reasons, reason => Assert.Contains(reason, Reusable));
    }

    private static void AssertOutputsReused(GeneratorRun run)
    {
        var reasons = run.Result.Results[0].TrackedOutputSteps.Values.SelectMany(steps => steps).SelectMany(s => s.Outputs).Select(o => o.Reason).ToList();
        Assert.NotEmpty(reasons); // an empty sequence would let Assert.All pass without checking anything
        Assert.All(reasons, reason => Assert.Contains(reason, Reusable));
    }
}
