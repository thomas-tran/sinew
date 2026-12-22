using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Sinew.Generators.Tests.Support;

namespace Sinew.Generators.Tests;

/// <summary>
/// Open-generic handlers are closed by the generator, over the closed message types written in this project's source.
/// Nothing is closed at run time, so these tests read the emitted code, not a container.
/// </summary>
public class OpenGenericTests
{
    private const string CreateProduct = "global::Shop.Catalog.Create<global::Shop.Catalog.Product>";
    private const string CreateCustomer = "global::Shop.Catalog.Create<global::Shop.Catalog.Customer>";

    private static string RouteFile(string messageFqn) => Naming.RouteClass(messageFqn) + ".g.cs";

    private static string EventRouteFile(string eventFqn) => Naming.EventRouteClass(eventFqn) + ".g.cs";

    private static bool HasRoute(GeneratorRun run, string messageFqn) =>
        run.Result.Results[0].GeneratedSources.Any(s => s.HintName.EndsWith(RouteFile(messageFqn), StringComparison.Ordinal));

    [Fact]
    public void A_generic_handler_is_closed_over_each_closed_message_written_in_source()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.CommandFamily, "Shop.Catalog");

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        Assert.Empty(run.GeneratedCodeWarnings);
        Assert.True(HasRoute(run, CreateProduct));
        Assert.True(HasRoute(run, CreateCustomer));
        Assert.False(HasRoute(run, "global::Shop.Catalog.Create<global::Shop.Catalog.Order>"));
    }

    [Fact]
    public void Route_closed_over_a_generic_message_matches_the_snapshot()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.CommandFamily, "Shop.Catalog");

        Snapshot.Verify("CreateProduct.route", run.GeneratedSource(RouteFile(CreateProduct)));
    }

    [Fact]
    public void Module_registers_the_closed_handler_types_and_not_the_open_one()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.CommandFamily, "Shop.Catalog");

        Snapshot.Verify("Module.opengeneric", run.GeneratedSource("Sinew.Module.g.cs"));
    }

    [Fact]
    public void Manifest_lists_each_closed_route_under_its_closed_type_name()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.CommandFamily, "Shop.Catalog");

        var manifest = run.GeneratedSource("Sinew.Manifest.g.cs");

        Assert.Contains("SinewRoute(\"Shop.Catalog.Create<Shop.Catalog.Customer>\"", manifest, StringComparison.Ordinal);
        Assert.Contains("SinewRoute(\"Shop.Catalog.Create<Shop.Catalog.Product>\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"Handler:Shop.Catalog.CreateHandler\"", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void A_type_parameter_that_is_also_the_result_is_closed_from_the_message()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.QueryFamily, "Shop.Catalog");

        var route = run.GeneratedSource(RouteFile("global::Shop.Catalog.GetById<global::Shop.Catalog.Product>"));

        Assert.Contains("Route<global::Shop.Catalog.GetById<global::Shop.Catalog.Product>, global::Shop.Catalog.Product>", route, StringComparison.Ordinal);
        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void A_closed_type_that_fails_a_constraint_of_the_handler_gets_no_route_and_reports_SNW0001()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.QueryClosedOverTypeThatFailsConstraint, "Shop.Catalog");

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0001", diagnostic.Id);
        Assert.Contains("'GetById<Customer>'", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.False(HasRoute(run, "global::Shop.Catalog.GetById<global::Shop.Catalog.Customer>"));
        Assert.True(HasRoute(run, "global::Shop.Catalog.GetById<global::Shop.Catalog.Product>"));
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void A_type_parameter_nested_in_the_handled_message_is_found_by_structure()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.NestedPattern, "Shop.Catalog");

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        Assert.Contains(
            "StoreWrapped<global::Shop.Catalog.Product>",
            run.GeneratedSource("Sinew.Module.g.cs"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Two_type_parameters_are_inferred_together_and_each_closed_pair_gets_its_own_route()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.TwoTypeParameters, "Shop.Catalog");

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        Assert.True(HasRoute(run, "global::Shop.Catalog.Convert<string, global::Shop.Catalog.Money>"));
        Assert.True(HasRoute(run, "global::Shop.Catalog.Convert<int, global::Shop.Catalog.Money>"));
    }

    [Fact]
    public void A_generic_event_handler_is_closed_over_the_closed_event()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.EventFamily, "Shop.Catalog");

        var route = run.GeneratedSource(EventRouteFile("global::Shop.Catalog.EntityCreated<global::Shop.Catalog.Product>"));

        Snapshot.Verify("EntityCreated.eventroute", route);
        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void A_handler_for_a_bare_type_parameter_is_closed_over_each_event_that_satisfies_its_constraint()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.EventFamily, "Shop.Catalog");

        var audited = run.GeneratedSource(EventRouteFile("global::Shop.Catalog.ProductRenamed"));

        Assert.Contains("AuditEverything<global::Shop.Catalog.ProductRenamed>", audited, StringComparison.Ordinal);
        Assert.DoesNotContain(
            run.Result.Results[0].GeneratedSources,
            s => s.HintName.EndsWith(EventRouteFile("global::Shop.Catalog.OrderPlaced"), StringComparison.Ordinal));
    }

    [Fact]
    public void A_handler_for_a_bare_type_parameter_does_not_reach_a_closed_event_that_fails_its_constraint()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.EventFamily, "Shop.Catalog");

        var created = run.GeneratedSource(EventRouteFile("global::Shop.Catalog.EntityCreated<global::Shop.Catalog.Product>"));

        Assert.DoesNotContain("AuditEverything", created, StringComparison.Ordinal);
    }

    [Fact]
    public void A_closed_handler_for_a_generic_message_still_gets_its_route()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.ClosedHandlerForGenericMessage, "Shop.Catalog");

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        Assert.True(HasRoute(run, CreateProduct));
    }

    [Fact]
    public void An_open_and_a_closed_handler_for_one_message_report_SNW0002()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.OpenAndClosedHandlerForOneMessage, "Shop.Catalog");

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0002", diagnostic.Id);
        Assert.Contains("'Create<Product>'", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.True(HasRoute(run, CreateCustomer));
        Assert.False(HasRoute(run, CreateProduct));
    }

    [Fact]
    public void A_generic_message_written_in_source_with_no_handler_reports_SNW0001()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.ClosedMessageWithoutHandler, "Shop.Catalog");

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0001", diagnostic.Id);
        Assert.Contains("'Create<Product>'", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void An_open_handler_with_no_closed_message_in_source_reports_SNW0008()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.OpenHandlerNeverClosed, "Shop.Catalog");

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0008", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("'CreateHandler<T>'", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void An_open_handler_that_was_closed_does_not_report_SNW0008()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.CommandFamily, "Shop.Catalog");

        Assert.DoesNotContain(run.Diagnostics, d => d.Id == "SNW0008");
    }

    [Fact]
    public void A_handler_for_a_bare_type_parameter_message_reports_SNW0007()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.BareTypeParameterCommand, "Shop.Catalog");

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0007", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("'HandleAnything<T>'", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("type parameter", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void A_type_parameter_that_the_handled_message_does_not_determine_reports_SNW0007_naming_it()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.UninferableTypeParameter, "Shop.Catalog");

        var diagnostic = Assert.Single(run.Diagnostics, d => d.Id == "SNW0007");
        Assert.Contains("'TAudit'", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.False(HasRoute(run, CreateProduct));
    }

    [Fact]
    public void Routes_of_long_closed_names_get_distinct_file_names_of_at_most_120_characters()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.LongClosedNames, "Northwind.Catalog");

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        var files = run.Result.Results[0].GeneratedSources.Select(s => s.HintName).Where(n => n.StartsWith("Routes/", StringComparison.Ordinal)).Select(n => n["Routes/".Length..]).ToList();
        Assert.Equal(4, files.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(files, f => Assert.InRange(f.Length, 1, 120));
        Assert.Equal(2, files.Count(f => f.EndsWith("_Route.g.cs", StringComparison.Ordinal)));
        Assert.Equal(2, files.Count(f => f.EndsWith("_EventRoute.g.cs", StringComparison.Ordinal)));
    }

    // The literal pins the hash: a name that changed between runs, machines or versions would show up here.
    [Fact]
    public void A_long_route_file_name_keeps_a_readable_start_and_ends_in_a_stable_hash()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.LongClosedNames, "Northwind.Catalog");

        Assert.Contains(
            run.Result.Results[0].GeneratedSources,
            s => s.HintName == "Routes/Northwind_Catalog_ProductManagement_Contracts_ReplaceEntityAndRecordAuditTrail_3c_Northwind__97cae4716f40c4ed_Route.g.cs");
    }

    [Fact]
    public void A_route_file_name_is_shortened_only_when_it_is_over_the_limit()
    {
        var atLimit = new string('a', 120 - "_Route.g.cs".Length);

        Assert.Equal(atLimit + "_Route.g.cs", Naming.RouteFile("global::" + atLimit));
        Assert.Equal(120, Naming.RouteFile("global::" + atLimit + "a").Length);
        Assert.NotEqual(Naming.RouteFile(atLimit + "ab"), Naming.RouteFile(atLimit + "ac"));
    }

    [Fact]
    public void A_nullable_value_type_does_not_satisfy_a_struct_constraint_and_reports_SNW0001()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.StructConstraintOverANullableValueType, "Shop.Catalog");

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0001", diagnostic.Id);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void An_unmanaged_constraint_reports_SNW0007_because_it_cannot_be_checked_from_symbols_alone()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.UnmanagedConstraint, "Shop.Catalog");

        var diagnostic = Assert.Single(run.Diagnostics, d => d.Id == "SNW0007");
        Assert.Contains("unmanaged", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_generic_validator_is_still_rejected_with_SNW0003()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.GenericValidatorForGenericMessage, "Shop.Catalog");

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0003", diagnostic.Id);
        Assert.Contains("'CheckCreate'", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void A_closed_type_with_an_argument_generated_code_cannot_name_reports_SNW0007_instead_of_failing_to_compile()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.ClosedOverPrivateNestedType, "Shop.Catalog");

        var diagnostic = Assert.Single(run.Diagnostics, d => d.Id == "SNW0007");
        Assert.Contains("Hidden", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void The_same_closed_type_with_and_without_a_nullable_annotation_gets_one_route()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.AnnotationVariants, "Shop.Catalog");

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        Assert.Single(run.Result.Results[0].GeneratedSources, s => s.HintName.EndsWith("_Route.g.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void Assembly_wide_behaviors_apply_to_routes_of_closed_generic_messages()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.BehaviorsOnGenericMessages, "Shop.Catalog");

        var route = run.GeneratedSource(RouteFile(CreateProduct));

        Assert.Contains("Audit<global::Shop.Catalog.Create<global::Shop.Catalog.Product>, global::System.Guid>", route, StringComparison.Ordinal);
        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void Access_declared_on_a_generic_message_applies_to_every_closed_route()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.ProtectedGenericMessage, "Shop.Catalog");

        var route = run.GeneratedSource(RouteFile("global::Shop.Catalog.Rename<global::Shop.Catalog.Product>"));

        Assert.Contains("AccessLevel.Protected, \"Catalog.Write\", (global::Sinew.CallerKinds)1", route, StringComparison.Ordinal);
        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void The_lifetime_of_an_open_handler_applies_to_each_closed_registration()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.SingletonOpenHandler, "Shop.Catalog");

        Assert.Contains("TryAddSingleton<global::Shop.Catalog.EchoHandler<int>>", run.GeneratedSource("Sinew.Module.g.cs"), StringComparison.Ordinal);
        Assert.Empty(run.Diagnostics);
    }

    [Fact]
    public void A_generic_message_defined_in_a_referenced_assembly_is_closed_over_the_handler_here()
    {
        var run = GeneratorRun.ExecuteWithReference(
            "Shop.Catalog",
            "Shop.Contracts",
            OpenGenericScenarios.ReferencedMessageDefinition,
            OpenGenericScenarios.HandlerForReferencedMessage);

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        Assert.True(HasRoute(run, "global::Shop.Contracts.Create<global::Shop.Catalog.Product>"));
    }

    [Theory]
    [InlineData("public Create<Product> Field = default!;")]
    [InlineData("public Type Describe() => typeof(Create<Product>);")]
    [InlineData("public void Take(Create<Product> command) { }")]
    [InlineData("public object Build() => new Create<Product>(new Product(Guid.Empty, \"x\"));")]
    [InlineData("public List<Create<Product>> Batch = [];")]
    [InlineData("public void Local() { Create<Product>? maybe = null; _ = maybe; }")]
    public void A_closed_type_is_found_wherever_its_name_is_written(string member)
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.WhereTheClosedTypeIsWritten(member), "Shop.Catalog");

        Assert.True(HasRoute(run, CreateProduct));
        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void A_closed_type_that_is_only_inferred_never_written_is_not_found_and_no_route_is_made()
    {
        var run = GeneratorRun.Execute(OpenGenericScenarios.ClosedTypeOnlyInferred, "Shop.Catalog");

        Assert.False(HasRoute(run, CreateProduct));
        Assert.Contains(run.Diagnostics, d => d.Id == "SNW0008");
    }

    [Fact]
    public void Emitted_code_is_deterministic_across_runs()
    {
        var first = GeneratorRun.Execute(OpenGenericScenarios.CommandFamily, "Shop.Catalog");
        var second = GeneratorRun.Execute(OpenGenericScenarios.CommandFamily, "Shop.Catalog");

        var firstSources = first.Result.Results[0].GeneratedSources.Select(s => (s.HintName, Text: s.SourceText.ToString()));
        var secondSources = second.Result.Results[0].GeneratedSources.Select(s => (s.HintName, Text: s.SourceText.ToString()));
        Assert.Equal(firstSources, secondSources);
    }

    [Fact]
    public void An_unrelated_edit_reuses_every_step_including_the_closed_message_discovery()
    {
        var first = GeneratorRun.Execute(OpenGenericScenarios.CommandFamily, "Shop.Catalog");

        var second = first.Edit(_ => first.WithSource("namespace Shop.Unrelated; public sealed class Helper { public int Add(int a, int b) => a + b; }"));

        AssertReused(second, SinewGenerator.Steps.Types);
        AssertReused(second, SinewGenerator.Steps.Assembly);
        AssertReused(second, SinewGenerator.Steps.ClosedMessages);
        var outputs = second.Result.Results[0].TrackedOutputSteps.Values.SelectMany(steps => steps).SelectMany(s => s.Outputs).Select(o => o.Reason).ToList();
        Assert.NotEmpty(outputs);
        Assert.All(outputs, reason => Assert.Contains(reason, new[] { IncrementalStepRunReason.Cached, IncrementalStepRunReason.Unchanged }));
    }

    [Fact]
    public void Writing_a_new_closed_type_adds_its_route()
    {
        var first = GeneratorRun.Execute(OpenGenericScenarios.CommandFamily, "Shop.Catalog");

        var second = first.Edit(_ => first.WithSource("namespace Shop.Catalog; public static class MoreSeeds { public static Create<Order> NewOrder() => new(new Order(System.Guid.Empty)); }"));

        Assert.False(HasRoute(first, "global::Shop.Catalog.Create<global::Shop.Catalog.Order>"));
        Assert.True(HasRoute(second, "global::Shop.Catalog.Create<global::Shop.Catalog.Order>"));
    }

    private static void AssertReused(GeneratorRun run, string step)
    {
        var reasons = run.Result.Results[0].TrackedSteps[step].SelectMany(s => s.Outputs).Select(o => o.Reason).ToList();
        Assert.NotEmpty(reasons);
        Assert.All(reasons, reason => Assert.Contains(reason, new[] { IncrementalStepRunReason.Cached, IncrementalStepRunReason.Unchanged }));
    }
}
