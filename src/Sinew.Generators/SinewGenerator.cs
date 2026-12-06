using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Sinew.Generators;

/// <summary>
/// Finds handlers, hooks and validators and emits one route per message, plus the module registration.
/// The work is split into extraction (symbols to facts), planning (facts to a plan) and emission (plan to source).
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class SinewGenerator : IIncrementalGenerator
{
    /// <summary>Names of the pipeline steps, so tests can check that an unrelated edit does not re-run them.</summary>
    internal static class Steps
    {
        public const string Types = nameof(Types);
        public const string Assembly = nameof(Assembly);
    }

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var types = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => node is TypeDeclarationSyntax { BaseList: not null } and not InterfaceDeclarationSyntax,
                static (syntax, ct) => syntax.SemanticModel.GetDeclaredSymbol((TypeDeclarationSyntax)syntax.Node, ct) is INamedTypeSymbol symbol
                    ? Extraction.ReadType(symbol)
                    : null)
            .Where(static facts => facts is not null)
            .Select(static (facts, _) => facts!)
            .WithTrackingName(Steps.Types);

        var assembly = context.CompilationProvider.Select(static (compilation, _) => Extraction.ReadAssembly(compilation))
            .WithTrackingName(Steps.Assembly);

        // Set in the project file; see build/Sinew.props, which makes the property visible to the generator.
        var moduleName = context.AnalyzerConfigOptionsProvider.Select(static (options, _) =>
            options.GlobalOptions.TryGetValue("build_property.SinewModuleName", out var value) ? value : null);
        var assemblyWithName = assembly.Combine(moduleName).Select(static (pair, _) => pair.Left with { ModuleNameOverride = pair.Right });

        context.RegisterSourceOutput(types.Collect().Combine(assemblyWithName), static (output, input) => Generate(output, input.Left, input.Right));
    }

    private static void Generate(SourceProductionContext output, ImmutableArray<TypeFacts> types, AssemblyFacts assembly)
    {
        var plan = RoutePlanner.Plan(types, assembly);

        foreach (var diagnostic in plan.Diagnostics)
        {
            output.ReportDiagnostic(diagnostic);
        }

        if (plan.Routes.IsEmpty && plan.Events.IsEmpty)
        {
            return;
        }

        foreach (var route in plan.Routes)
        {
            Add(output, $"Routes/{Naming.RouteClass(route.Message.Fqn)}.g.cs", RouteEmitter.Emit(route));
        }

        foreach (var evt in plan.Events)
        {
            Add(output, $"Routes/{Naming.EventRouteClass(evt.Event.Fqn)}.g.cs", EventAndModuleEmitter.EmitEventRoute(evt));
        }

        Add(output, "Sinew.Module.g.cs", EventAndModuleEmitter.EmitModule(plan));
        Add(output, "Sinew.Manifest.g.cs", EventAndModuleEmitter.EmitManifest(plan));
    }

    private static void Add(SourceProductionContext output, string hintName, string source) =>
        output.AddSource(hintName, SourceText.From(source, Encoding.UTF8));
}
