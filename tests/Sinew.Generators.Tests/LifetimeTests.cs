using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Sinew.Generators.Tests.Support;

namespace Sinew.Generators.Tests;

/// <summary>Handler lifetimes: what the module registers, and what can be diagnosed at build time.</summary>
public class LifetimeTests
{
    [Fact]
    public void Module_registers_each_handler_with_the_lifetime_declared_on_it()
    {
        var run = GeneratorRun.Execute(LifetimeScenarios.MixedLifetimes);

        Snapshot.Verify("Module.lifetimes", run.GeneratedSource("Sinew.Module.g.cs"));
        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
        Assert.Empty(run.GeneratedCodeWarnings);
    }

    [Fact]
    public void An_undefined_lifetime_value_registers_the_handler_as_scoped()
    {
        var run = GeneratorRun.Execute(LifetimeScenarios.UndefinedLifetimeValue);

        var module = run.GeneratedSource("Sinew.Module.g.cs");

        Assert.Contains("TryAddScoped<global::Shop.Orders.GetProductHandler>", module, StringComparison.Ordinal);
        Assert.Empty(run.CompilationErrors);
    }

    [Theory]
    [InlineData("IDispatcher")]
    [InlineData("ICallerContext")]
    [InlineData("ICallerContextAccessor")]
    public void A_singleton_handler_that_takes_a_scoped_Sinew_service_reports_SNW0005(string dependency)
    {
        var run = GeneratorRun.Execute(LifetimeScenarios.SingletonWith(dependency));

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0005", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("'GetProductHandler'", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains($"'{dependency}'", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_singleton_handler_that_takes_a_type_the_module_registers_as_scoped_reports_SNW0005()
    {
        var run = GeneratorRun.Execute(LifetimeScenarios.SingletonWith("SkuValidator", LifetimeScenarios.ScopedValidatorType));

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0005", diagnostic.Id);
        Assert.Contains("'SkuValidator'", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_singleton_handler_that_takes_a_type_Sinew_knows_nothing_about_reports_nothing()
    {
        var run = GeneratorRun.Execute(LifetimeScenarios.SingletonWith("StockCache"));

        Assert.Empty(run.Diagnostics);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void A_singleton_handler_is_checked_against_its_largest_constructor()
    {
        var run = GeneratorRun.Execute(LifetimeScenarios.SingletonWithSeveralConstructors);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0005", diagnostic.Id);
    }

    [Fact]
    public void A_transient_handler_may_take_a_scoped_service()
    {
        var run = GeneratorRun.Execute(LifetimeScenarios.TransientWithScopedDependency);

        Assert.Empty(run.Diagnostics);
        Assert.Contains("TryAddTransient<global::Shop.Orders.GetProductHandler>", run.GeneratedSource("Sinew.Module.g.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_transient_handler_that_is_disposable_reports_SNW0009()
    {
        var run = GeneratorRun.Execute(LifetimeScenarios.TransientDisposableHandler);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0009", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("'GetProductHandler'", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Empty(run.CompilationErrors);
    }

    [Fact]
    public void A_scoped_handler_that_is_disposable_reports_nothing()
    {
        var run = GeneratorRun.Execute(LifetimeScenarios.ScopedDisposableHandler);

        Assert.Empty(run.Diagnostics);
    }

    [Fact]
    public void A_lifetime_on_a_type_that_is_not_a_handler_reports_SNW0006_and_is_ignored()
    {
        var run = GeneratorRun.Execute(LifetimeScenarios.LifetimeOnValidatorOnly);

        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("SNW0006", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("'SkuValidator'", diagnostic.GetMessage(), StringComparison.Ordinal);
        var module = run.GeneratedSource("Sinew.Module.g.cs");
        Assert.Contains("TryAddScoped<global::Shop.Orders.SkuValidator>", module, StringComparison.Ordinal);
        Assert.DoesNotContain("TryAddSingleton", module, StringComparison.Ordinal);
    }

    [Fact]
    public void Routes_resolve_handlers_the_same_way_whatever_the_lifetime()
    {
        var run = GeneratorRun.Execute(LifetimeScenarios.MixedLifetimes);

        var routes = run.Result.Results[0].GeneratedSources
            .Where(s => s.HintName.StartsWith("Routes/", StringComparison.Ordinal))
            .Select(s => s.SourceText.ToString())
            .ToList();

        Assert.NotEmpty(routes);
        Assert.All(routes, route => Assert.DoesNotContain("Lifetime", route, StringComparison.Ordinal));
    }
}
