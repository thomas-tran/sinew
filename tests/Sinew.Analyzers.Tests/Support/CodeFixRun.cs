using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Sinew.Analyzers.Tests.Support;

/// <summary>Finds a diagnostic in a source snippet, asks a code fix provider for fixes and applies the first one.</summary>
internal static class CodeFixRun
{
    /// <summary>The source after applying the only fix offered for the diagnostic of an analyzer, or <see langword="null"/> when no fix is offered.</summary>
    public static async Task<string?> FixAnalyzerDiagnosticAsync<TAnalyzer, TFix>(string source)
        where TAnalyzer : DiagnosticAnalyzer, new()
        where TFix : CodeFixProvider, new()
    {
        using var project = SourceProject.Create(source);
        var compilation = await project.CompileAsync();
        var diagnostics = await compilation.WithAnalyzers([new TAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        return await ApplyAsync(project, new TFix(), Assert.Single(diagnostics));
    }

    /// <summary>The same for a diagnostic reported by the Sinew source generator, as the IDE shows it.</summary>
    public static async Task<string?> FixGeneratorDiagnosticAsync<TFix>(string source, string id)
        where TFix : CodeFixProvider, new()
    {
        using var project = SourceProject.Create(source);
        var compilation = await project.CompileAsync();
        var driver = CSharpGeneratorDriver.Create(
            [new Sinew.Generators.SinewGenerator().AsSourceGenerator()],
            parseOptions: new CSharpParseOptions(LanguageVersion.Preview));
        var diagnostics = driver.RunGenerators(compilation).GetRunResult().Diagnostics;
        return await ApplyAsync(project, new TFix(), Assert.Single(diagnostics, d => d.Id == id));
    }

    private static async Task<string?> ApplyAsync(SourceProject project, CodeFixProvider provider, Diagnostic diagnostic)
    {
        var actions = new List<CodeAction>();
        var context = new CodeFixContext(project.Document, diagnostic, (action, _) => actions.Add(action), CancellationToken.None);
        await provider.RegisterCodeFixesAsync(context);
        if (actions.Count == 0)
        {
            return null;
        }

        var operations = await Assert.Single(actions).GetOperationsAsync(CancellationToken.None);
        var changed = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution;
        var fixedDocument = changed.GetDocument(project.Document.Id)!;
        await AssertCompiles(fixedDocument);
        return (await fixedDocument.GetTextAsync()).ToString();
    }

    // A fix that produces code that does not compile is worse than no fix.
    private static async Task AssertCompiles(Document document)
    {
        var compilation = await document.Project.GetCompilationAsync();
        var errors = compilation!.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, "The fixed code must compile: " + string.Join("; ", errors));
    }
}
