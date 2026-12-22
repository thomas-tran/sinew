using System.Linq;
using Microsoft.CodeAnalysis;
using Sinew.Generators.Tests.Support;

namespace Sinew.Generators.Tests;

public class DiagnosticTests
{
    [Theory]
    [InlineData(Scenarios.PlaceOrder)]
    [InlineData(Scenarios.OrderPlacedEvent)]
    [InlineData(Scenarios.PolymorphicEventHandler)]
    [InlineData(Scenarios.BehaviorsAndHooks)]
    [InlineData(Scenarios.FullRoute)]
    [InlineData(Scenarios.EventWithoutHandlers)]
    [InlineData(Scenarios.ExplicitImplementations)]
    [InlineData(Scenarios.ResultTypesThatDifferOnlyInAnnotations)]
    [InlineData(Scenarios.NewConstraintSatisfied)]
    public void Valid_sources_report_nothing_and_the_emitted_code_compiles(string source)
    {
        var run = GeneratorRun.Execute(source);

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        Assert.Empty(run.GeneratedCodeWarnings);
    }

    [Theory]
    [InlineData(Scenarios.PrivateValidator, "DenyAll")]
    [InlineData(Scenarios.GenericValidator, "Check")]
    public void A_contract_implemented_by_a_type_generated_code_cannot_create_reports_SNW0003(string source, string typeName)
    {
        var run = GeneratorRun.Execute(source);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0003", diagnostic.Id);
        Assert.Contains($"'{typeName}'", diagnostic.GetMessage(), System.StringComparison.Ordinal);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void A_validator_authorizer_or_hook_for_a_message_whose_handler_is_in_another_project_reports_SNW0016_for_each()
    {
        var run = GeneratorRun.ExecuteWithReference("Shop.WebApi", "Shop.Contracts", Scenarios.ReferencedOrderContracts, Scenarios.ExtensionsWithoutTheHandler);

        var reported = run.Diagnostics.OrderBy(d => d.GetMessage(), System.StringComparer.Ordinal).ToList();
        Assert.All(reported, d => Assert.Equal("SNW0016", d.Id));
        Assert.All(reported, d => Assert.Equal(DiagnosticSeverity.Warning, d.Severity));
        Assert.Equal(["AuditResult", "AuditStart", "OwnOrdersOnly", "ReleaseLock", "StatusValidator"], reported.Select(d => d.GetMessage().Split('\'')[1]).ToArray());
        Assert.All(reported, d => Assert.Contains("'GetOrderStatus'", d.GetMessage(), System.StringComparison.Ordinal));
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void SNW0016_points_at_the_type_that_will_not_run()
    {
        var run = GeneratorRun.ExecuteWithReference("Shop.WebApi", "Shop.Contracts", Scenarios.ReferencedOrderContracts, Scenarios.ExtensionsWithoutTheHandler);

        var authorizer = run.Diagnostics.Single(d => d.GetMessage().Contains("'OwnOrdersOnly'", System.StringComparison.Ordinal));
        Assert.True(authorizer.Location.GetLineSpan().StartLinePosition.Line > 0);
        Assert.Contains("authorizer", authorizer.GetMessage(), System.StringComparison.Ordinal);
    }

    [Fact]
    public void An_extension_for_a_message_that_has_no_handler_anywhere_here_reports_only_SNW0001()
    {
        var run = GeneratorRun.Execute(Scenarios.AuthorizerForMessageWithoutAnyHandler);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0001", diagnostic.Id);
    }

    [Fact]
    public void An_authorizer_for_a_base_type_is_not_reported_when_a_route_here_has_that_base_type()
    {
        var run = GeneratorRun.Execute(Scenarios.AuthorizerForABaseTypeWithARoute);

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void A_partial_type_declared_in_several_parts_with_base_lists_reports_SNW0003_once()
    {
        var run = GeneratorRun.Execute(Scenarios.PartialPrivateValidator);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0003", diagnostic.Id);
    }

    [Fact]
    public void Types_whose_names_differ_only_in_where_the_separators_are_get_distinct_routes()
    {
        var run = GeneratorRun.Execute(Scenarios.NamesThatLookAlike);

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        Assert.Equal(2, run.Result.Results[0].GeneratedSources.Count(s => s.HintName.EndsWith("_Route.g.cs", System.StringComparison.Ordinal)));
    }

    [Fact]
    public void Underscores_next_to_the_separator_do_not_make_two_routes_collide()
    {
        var run = GeneratorRun.Execute(Scenarios.NamesWithUnderscoresNextToTheSeparator);

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        Assert.Equal(2, run.Result.Results[0].GeneratedSources.Count(s => s.HintName.EndsWith("_Route.g.cs", System.StringComparison.Ordinal)));
    }

    [Fact]
    public void A_validator_for_a_shared_interface_is_part_of_the_route_of_every_message_that_has_it()
    {
        var run = GeneratorRun.Execute(Scenarios.SharedInterfaceValidator);

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        var route = Assert.Single(run.Result.Results[0].GeneratedSources, s => s.HintName.EndsWith("GetNote_Route.g.cs", System.StringComparison.Ordinal));
        Assert.Contains("RejectBlankCustomer", route.SourceText.ToString(), System.StringComparison.Ordinal);
    }

    [Fact]
    public void Command_without_a_handler_reports_SNW0001_at_the_message()
    {
        var run = GeneratorRun.Execute(Scenarios.CommandWithoutHandler);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0001", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("'PlaceOrder'", diagnostic.GetMessage(), System.StringComparison.Ordinal);
    }

    [Fact]
    public void Stream_query_without_a_handler_reports_SNW0001_naming_the_stream_handler_contract()
    {
        var run = GeneratorRun.Execute(Scenarios.StreamWithoutHandler);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0001", diagnostic.Id);
        Assert.Contains("IStreamQueryHandler<ListProducts, string>", diagnostic.GetMessage(), System.StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Scenarios.UseStreamBehaviorOnQuery)]
    [InlineData(Scenarios.UseRegularBehaviorOnStream)]
    public void Use_with_a_behavior_written_for_the_other_kind_of_message_reports_SNW0012(string source)
    {
        var run = GeneratorRun.Execute(source);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0012", diagnostic.Id);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void Command_with_two_handlers_reports_SNW0002_once_at_the_extra_handler_and_emits_no_route()
    {
        var run = GeneratorRun.Execute(Scenarios.CommandWithTwoHandlers);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0002", diagnostic.Id);
        Assert.Contains("2 handlers", diagnostic.GetMessage(), System.StringComparison.Ordinal);
        Assert.DoesNotContain(run.Result.Results[0].GeneratedSources, s => s.HintName.Contains("Route", System.StringComparison.Ordinal));
    }

    [Fact]
    public void Use_with_a_type_that_is_not_an_open_behavior_reports_SNW0011()
    {
        var run = GeneratorRun.Execute(Scenarios.UseWithClosedType);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0011", diagnostic.Id);
    }

    [Fact]
    public void ApplyBehavior_with_a_type_that_is_not_an_open_behavior_reports_SNW0011_once_at_the_attribute()
    {
        var run = GeneratorRun.Execute(Scenarios.InvalidAssemblyBehavior);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0011", diagnostic.Id);
        Assert.Equal(4, diagnostic.Location.GetLineSpan().StartLinePosition.Line); // the [assembly: ...] line, after the four usings
    }

    [Fact]
    public void Use_with_a_behavior_whose_constraints_the_message_does_not_satisfy_reports_SNW0012()
    {
        var run = GeneratorRun.Execute(Scenarios.UseWithUnsatisfiedConstraint);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0012", diagnostic.Id);
    }

    [Fact]
    public void Use_with_a_behavior_whose_result_constraint_the_result_does_not_satisfy_reports_SNW0012()
    {
        var run = GeneratorRun.Execute(Scenarios.UseWithUnsatisfiedResultConstraint);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0012", diagnostic.Id);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void ApplyBehavior_skips_a_message_whose_result_does_not_satisfy_the_behavior_constraint()
    {
        var run = GeneratorRun.Execute(Scenarios.ApplyBehaviorWithResultConstraint);

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        Assert.DoesNotContain("AuditResult", run.GeneratedSource("Shop_Orders_GetProduct_Route.g.cs"), System.StringComparison.Ordinal);
        Assert.Contains("AuditResult", run.GeneratedSource("Shop_Orders_GetReceipt_Route.g.cs"), System.StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("IAuditableResult", "string")]
    [InlineData("IAuditableResult", "int")]
    [InlineData("IAuditableResult", "Receipt[]")]
    [InlineData("IAuditableResult", "System.Collections.Generic.IReadOnlyList<Receipt>")]
    [InlineData("GiftReceipt", "Receipt")]
    [InlineData("class", "int")]
    [InlineData("struct", "string")]
    [InlineData("struct", "int?")]
    [InlineData("new()", "Receipt")]
    [InlineData("new()", "Invoice")]
    [InlineData("new()", "Parcel")]
    [InlineData("unmanaged", "Label")]
    [InlineData("unmanaged", "int?")]
    [InlineData("unmanaged", "string")]
    public void ApplyBehavior_skips_a_route_whose_result_does_not_satisfy_the_constraint(string constraint, string result)
    {
        var run = GeneratorRun.Execute(Scenarios.AssemblyBehaviorConstrainedOnTheResult(constraint, result));

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        Assert.Empty(run.GeneratedCodeWarnings);
        Assert.DoesNotContain("Constrained<", run.GeneratedSource("Shop_Orders_GetResult_Route.g.cs"), System.StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("IAuditableResult", "Receipt")]
    [InlineData("Receipt", "Receipt")]
    [InlineData("Receipt", "GiftReceipt")]
    [InlineData("IEquatable<TResult>", "Receipt")]
    [InlineData("class", "IAuditableResult")]
    [InlineData("class?", "string?")]
    [InlineData("struct", "int")]
    [InlineData("new()", "int?")]
    [InlineData("new()", "Draft")]
    [InlineData("new()", "DayOfWeek")]
    [InlineData("unmanaged", "Quantity")]
    [InlineData("notnull", "string")]
    public void ApplyBehavior_wraps_a_route_whose_result_satisfies_the_constraint(string constraint, string result)
    {
        var run = GeneratorRun.Execute(Scenarios.AssemblyBehaviorConstrainedOnTheResult(constraint, result));

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        Assert.Empty(run.GeneratedCodeWarnings);
        Assert.Contains("Constrained<", run.GeneratedSource("Shop_Orders_GetResult_Route.g.cs"), System.StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("IAuditableResult", "Receipt?")]
    [InlineData("class", "string?")]
    [InlineData("notnull", "string?")]
    public void A_nullable_annotation_on_the_result_does_not_remove_a_behavior_because_the_compiler_only_warns(string constraint, string result)
    {
        var run = GeneratorRun.Execute(Scenarios.AssemblyBehaviorConstrainedOnTheResult(constraint, result));

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        Assert.Contains("Constrained<", run.GeneratedSource("Shop_Orders_GetResult_Route.g.cs"), System.StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyBehavior_with_a_result_constraint_skips_a_command_without_a_result()
    {
        var run = GeneratorRun.Execute(Scenarios.ResultConstraintOverACommandWithoutResult);

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        Assert.DoesNotContain("AuditResult", run.GeneratedSource("Shop_Orders_CancelOrder_Route.g.cs"), System.StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(", Namespace = \"Shop.Events\"", "IMessage")]
    [InlineData(", Namespace = \"Shop.Events.*\", Order = 5", "IMessage")]
    [InlineData(", Namespace = \"Shop.Events.Unhandled\"", "IMessage")]
    [InlineData(", Namespace = \"Shop.Events\"", "ICommand<TResult>")]
    [InlineData(", Namespace = \"Shop.Mixed\"", "IEvent")]
    [InlineData(", Namespace = \"Shop.Mixed\"", "IAudited")]
    public void ApplyBehavior_over_a_namespace_where_it_matches_only_events_reports_SNW0017_at_the_attribute(string arguments, string constraint)
    {
        var run = GeneratorRun.Execute(Scenarios.AssemblyBehaviorOverEventsAndQueries(arguments, constraint), "Shop");

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0017", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("'Audit'", diagnostic.GetMessage(), System.StringComparison.Ordinal);
        Assert.Equal(4, diagnostic.Location.GetLineSpan().StartLinePosition.Line); // the [assembly: ...] line, after the four usings
        Assert.Empty(run.CompilationErrors);
    }

    [Theory]
    [InlineData("", "IMessage")]
    [InlineData("", "IEvent")]
    [InlineData(", Namespace = \"*\"", "IEvent")]
    [InlineData(", Namespace = \"Shop\"", "IMessage")]
    [InlineData(", Namespace = \"Shop.Mixed\"", "IMessage")]
    [InlineData(", Namespace = \"Shop.Mixed\"", "ICommand<TResult>")]
    [InlineData(", Namespace = \"Shop.Billing\"", "IMessage")]
    public void ApplyBehavior_without_a_filter_or_over_a_namespace_with_more_than_events_does_not_report_SNW0017(string arguments, string constraint)
    {
        var run = GeneratorRun.Execute(Scenarios.AssemblyBehaviorOverEventsAndQueries(arguments, constraint), "Shop");

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void ApplyBehavior_over_the_namespace_of_a_referenced_event_that_is_handled_here_reports_SNW0017()
    {
        var run = GeneratorRun.ExecuteWithReference("Shop.Handlers", "Shop.Contracts", Scenarios.ContractsAssembly, Scenarios.AssemblyBehaviorOverAReferencedEvent);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0017", diagnostic.Id);
        Assert.Contains("'Shop.Contracts'", diagnostic.GetMessage(), System.StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyBehavior_over_a_referenced_namespace_with_an_event_and_a_query_that_are_handled_here_does_not_report_SNW0017()
    {
        var run = GeneratorRun.ExecuteWithReference("Shop.Handlers", "Shop.Contracts", Scenarios.MixedContractsAssembly, Scenarios.AssemblyBehaviorOverAReferencedEventAndQuery);

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void Use_with_a_behavior_that_swaps_the_contract_arguments_reports_SNW0011()
    {
        var run = GeneratorRun.Execute(Scenarios.UseWithSwappedContractArguments);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0011", diagnostic.Id);
        Assert.Empty(run.CompilationErrors);
    }

    [Theory]
    [InlineData(Scenarios.UseWithNewConstraint)]
    [InlineData(Scenarios.UseWithNewConstraintOnAMessageWithRequiredMembers)]
    public void Use_with_a_new_constraint_the_message_cannot_meet_reports_SNW0012_instead_of_emitting_code_that_does_not_compile(string source)
    {
        var run = GeneratorRun.Execute(source);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0012", diagnostic.Id);
        Assert.Empty(run.CompilationErrors);
    }

    [Theory]
    [InlineData(Scenarios.HandlerForAbstractMessage, "OrderCommandHandler")]
    [InlineData(Scenarios.HandlerForInterfaceMessage, "PricedHandler")]
    public void A_handler_for_an_abstract_or_interface_message_reports_SNW0004_and_gets_no_route(string source, string handler)
    {
        var run = GeneratorRun.Execute(source);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0004", diagnostic.Id);
        Assert.Contains($"'{handler}'", diagnostic.GetMessage(), System.StringComparison.Ordinal);
        Assert.DoesNotContain(run.Result.Results[0].GeneratedSources, s => s.HintName.EndsWith("_Route.g.cs", System.StringComparison.Ordinal));
        Assert.Empty(run.CompilationErrors);
    }

    [Theory]
    [InlineData("A.Core", null, "CoreModule")]
    [InlineData("A.Core", "AlphaCore", "AlphaCoreModule")]
    [InlineData("A.Core", "", "CoreModule")]
    public void The_module_name_comes_from_SinewModuleName_when_set_so_assemblies_that_end_alike_can_coexist(string assembly, string? configured, string expectedClass)
    {
        var run = GeneratorRun.ExecuteWith(assembly, configured, Scenarios.PlaceOrder);

        Assert.Empty(run.Diagnostics);
        var module = run.GeneratedSource("Sinew.Module.g.cs");
        Assert.Contains($"public static class {expectedClass}ServiceCollectionExtensions", module, System.StringComparison.Ordinal);
        Assert.Contains($"Add{expectedClass}(this", module, System.StringComparison.Ordinal);
    }

    [Fact]
    public void A_handler_for_a_foreign_interface_gets_a_route_for_each_public_event_that_implements_it()
    {
        var run = GeneratorRun.ExecuteWithReference("Shop.Handlers", "Shop.Contracts", Scenarios.ContractsAssembly, Scenarios.HandlerForForeignInterface);

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        var routes = run.Result.Results[0].GeneratedSources.Where(s => s.HintName.EndsWith("_EventRoute.g.cs", System.StringComparison.Ordinal)).ToList();
        var route = Assert.Single(routes); // OrderPlaced only: StockLow does not implement the interface and InternalOnly is not visible
        Assert.Contains("OrderPlaced", route.HintName, System.StringComparison.Ordinal);
        Assert.Contains("AuditTrail", route.SourceText.ToString(), System.StringComparison.Ordinal);
    }

    [Fact]
    public void Assembly_without_messages_emits_nothing()
    {
        var run = GeneratorRun.Execute("namespace Shop.Orders; public sealed class Unrelated { }");

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.Result.Results[0].GeneratedSources);
    }
}
