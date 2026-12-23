using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Sinew.Generators.Tests.Support;

namespace Sinew.Generators.Tests;

/// <summary>Batch handlers: what the module registers, when it leaves them alone, and what is an error.</summary>
public class BatchHandlerTests
{
    private const string Registration = "IBatchHandler<global::Shop.Orders.OrderPlaced>, global::Shop.Orders.ImportOrders>(\"Sinew.BatchHandler\"";

    private static GeneratorRun Run(string source) => GeneratorRun.ExecuteAll("Shop.Orders", BatchScenarios.MessagingStub, source);

    private static string Module(GeneratorRun run) => run.GeneratedSource("Sinew.Module.g.cs");

    private static void AssertNothingGenerated(GeneratorRun run)
    {
        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.Result.Results[0].GeneratedSources);
    }

    [Fact]
    public void Module_registers_each_batch_handler_with_the_lifetime_declared_on_it()
    {
        var run = Run(BatchScenarios.MixedLifetimes);

        Snapshot.Verify("Module.batch", Module(run));
        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        Assert.Empty(run.GeneratedCodeWarnings);
    }

    [Fact]
    public void A_project_with_only_a_batch_handler_gets_a_module()
    {
        var run = Run(BatchScenarios.OneHandler());

        Assert.Contains("AddOrdersModule", Module(run), StringComparison.Ordinal);
        Assert.Contains(Registration, Module(run), StringComparison.Ordinal);
        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        Assert.Empty(run.GeneratedCodeWarnings);
    }

    [Fact]
    public void A_handler_that_gets_the_contract_from_a_generic_base_class_is_registered()
    {
        var run = Run(BatchScenarios.InheritedContract);

        Assert.Contains(Registration, Module(run), StringComparison.Ordinal);
        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void An_obsolete_contract_or_handler_adds_no_warning_to_the_build()
    {
        var run = Run(BatchScenarios.OneHandler("[Obsolete]", more: """
            [Obsolete("Use OrderPlaced.")]
            public sealed record OrderPlacedV1(Guid OrderId);

            #pragma warning disable CS0618
            public sealed class ImportOldOrders : IBatchHandler<OrderPlacedV1>
            {
                public ValueTask HandleAsync(MessageBatch<OrderPlacedV1> batch, CancellationToken ct) => default;
            }
            """));

        Assert.Contains("ImportOldOrders", Module(run), StringComparison.Ordinal);
        Assert.Empty(run.GeneratedCodeWarnings);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void An_interface_with_the_same_name_in_another_namespace_is_ignored() =>
        AssertNothingGenerated(GeneratorRun.Execute(BatchScenarios.OtherLibrary));

    [Fact]
    public void A_project_without_the_messaging_package_gets_the_same_module_as_before()
    {
        var run = GeneratorRun.Execute(LifetimeScenarios.MixedLifetimes);

        Assert.DoesNotContain("BatchHandler", Module(run), StringComparison.Ordinal);
    }

    [Fact]
    public void Handlers_that_generated_code_cannot_create_are_left_alone_without_a_diagnostic()
    {
        var run = Run(BatchScenarios.NotDiscoverable);

        AssertNothingGenerated(run);
        Assert.Empty(run.CompilationErrors);
    }

    [Theory]
    [InlineData("services.AddScoped<IBatchHandler<OrderPlaced>, ImportOrders>();")]
    [InlineData("services.AddSingleton<IBatchHandler<OrderPlaced>>(new ImportOrders());")]
    [InlineData("services.AddTransient<IBatchHandler<OrderPlaced>>(static _ => new ImportOrders());")]
    [InlineData("services.AddScoped(typeof(IBatchHandler<OrderPlaced>), typeof(ImportOrders));")]
    [InlineData("services.TryAddScoped<IBatchHandler<OrderPlaced>, ImportOrders>();")]
    [InlineData("services.TryAdd(new ServiceDescriptor(typeof(IBatchHandler<OrderPlaced>), typeof(ImportOrders), ServiceLifetime.Scoped));")]
    [InlineData("services.Add(ServiceDescriptor.Scoped<IBatchHandler<OrderPlaced>, ImportOrders>());")]
    [InlineData("services.AddScoped<Sinew.Messaging.IBatchHandler<Shop.Orders.OrderPlaced>, ImportOrders>();")]
    [InlineData("ServiceCollectionServiceExtensions.AddScoped<IBatchHandler<OrderPlaced>, ImportOrders>(services);")]
    public void A_contract_registered_by_hand_in_the_project_is_left_to_that_registration(string registration) =>
        AssertNothingGenerated(Run(BatchScenarios.Setup(registration)));

    [Theory]
    [InlineData("provider.GetRequiredService<IBatchHandler<OrderPlaced>>();")]
    [InlineData("services.AddSingleton<object>(static p => p.GetRequiredService<IBatchHandler<OrderPlaced>>());")]
    [InlineData("services.AddScoped<IBatchHandler<string>>(static _ => null!);")]
    public void Code_that_does_not_register_the_contract_does_not_turn_discovery_off(string code)
    {
        var run = Run(BatchScenarios.Setup(code));

        Assert.Contains(Registration, Module(run), StringComparison.Ordinal);
        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void Two_batch_handlers_for_one_contract_report_SNW0018_and_neither_is_registered()
    {
        var run = Run(BatchScenarios.TwoHandlers());

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0018", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.StartsWith("'OrderPlaced' has 2 batch handlers: ArchiveOrders, ImportOrders.", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Empty(run.Result.Results[0].GeneratedSources);
    }

    [Fact]
    public void Two_batch_handlers_for_one_contract_report_nothing_when_the_project_registers_one_by_hand() =>
        AssertNothingGenerated(Run(BatchScenarios.TwoHandlers("services.AddScoped<IBatchHandler<OrderPlaced>, ImportOrders>();")));

    [Fact]
    public void Two_contracts_that_differ_only_in_nullable_annotations_are_one_contract()
    {
        var run = Run(BatchScenarios.OneHandler(more: """
            public sealed class ImportNames : IBatchHandler<System.Collections.Generic.List<string>>
            {
                public ValueTask HandleAsync(MessageBatch<System.Collections.Generic.List<string>> batch, CancellationToken ct) => default;
            }

            public sealed class ImportNullableNames : IBatchHandler<System.Collections.Generic.List<string?>>
            {
                public ValueTask HandleAsync(MessageBatch<System.Collections.Generic.List<string?>> batch, CancellationToken ct) => default;
            }
            """));

        Assert.Equal("SNW0018", Assert.Single(run.Diagnostics).Id);
    }

    [Fact]
    public void A_singleton_batch_handler_that_takes_a_scoped_Sinew_service_reports_SNW0005()
    {
        var run = Run(BatchScenarios.OneHandler("[HandlerLifetime(HandlerLifetime.Singleton)]", "(IDispatcher dispatcher)"));

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0005", diagnostic.Id);
        Assert.Contains("'ImportOrders'", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_transient_batch_handler_that_is_disposable_reports_SNW0009()
    {
        var run = Run(BatchScenarios.OneHandler("[HandlerLifetime(HandlerLifetime.Transient)]", bases: ", IDisposable", members: "public void Dispose() { }"));

        Assert.Equal("SNW0009", Assert.Single(run.Diagnostics).Id);
    }

    [Theory]
    [InlineData("[HandlerLifetime(HandlerLifetime.Singleton)]", "(IDispatcher dispatcher)", "", "")]
    [InlineData("[HandlerLifetime(HandlerLifetime.Transient)]", "()", ", IDisposable", "public void Dispose() { }")]
    public void The_lifetime_is_not_checked_when_the_contract_is_registered_by_hand(string attribute, string constructor, string bases, string members)
    {
        const string setup = "public static class Setup { public static void Configure(IServiceCollection services) => services.AddScoped<IBatchHandler<OrderPlaced>, ImportOrders>(); }";

        AssertNothingGenerated(Run(BatchScenarios.OneHandler(attribute, constructor, bases, members, setup)));
    }

    [Fact]
    public void HandlerLifetime_on_a_batch_handler_is_not_reported_as_having_no_effect()
    {
        var run = Run(BatchScenarios.OneHandler("[HandlerLifetime(HandlerLifetime.Singleton)]"));

        Assert.Empty(run.Diagnostics);
        Assert.Contains("KeyedSingleton<", Module(run), StringComparison.Ordinal);
    }
}
