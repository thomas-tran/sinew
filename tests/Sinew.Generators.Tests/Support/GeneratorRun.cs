using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Generators.Tests.Support;

/// <summary>Runs the real generator over a source snippet and exposes what it produced.</summary>
internal sealed class GeneratorRun
{
    private static readonly ImmutableArray<MetadataReference> References = LoadReferences();

    private GeneratorRun(GeneratorDriver driver, Compilation input, Compilation output, ImmutableArray<Diagnostic> diagnostics)
    {
        Driver = driver;
        Input = input;
        Output = output;
        Diagnostics = diagnostics;
    }

    public GeneratorDriver Driver { get; }

    public Compilation Input { get; }

    public Compilation Output { get; }

    public ImmutableArray<Diagnostic> Diagnostics { get; }

    public GeneratorDriverRunResult Result => Driver.GetRunResult();

    /// <summary>Errors of the compilation with the generated code added. Empty means the emitted code compiles.</summary>
    public ImmutableArray<Diagnostic> CompilationErrors =>
        [.. Output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];

    /// <summary>Warnings in the generated files only. A consumer that treats warnings as errors would fail on these.</summary>
    public ImmutableArray<Diagnostic> GeneratedCodeWarnings =>
        [.. Output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Warning && d.Location.SourceTree?.FilePath.Contains(".g.cs", System.StringComparison.Ordinal) == true)];

    public static GeneratorRun Execute(string source, string assemblyName = "Shop.Orders") =>
        ExecuteAll(assemblyName, source);

    public static GeneratorRun ExecuteAll(string assemblyName, params string[] sources) =>
        ExecuteWith(assemblyName, moduleName: null, sources);

    /// <summary>Runs with the <c>SinewModuleName</c> MSBuild property set, as a project file would set it.</summary>
    /// <summary>Runs over <paramref name="sources"/> in an assembly that references a second assembly built from <paramref name="referencedSource"/>.</summary>
    public static GeneratorRun ExecuteWithReference(string assemblyName, string referencedAssemblyName, string referencedSource, params string[] sources)
    {
        using var image = new System.IO.MemoryStream();
        var emitted = CreateCompilation(referencedAssemblyName, [referencedSource]).Emit(image);
        if (!emitted.Success)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        }

        var reference = MetadataReference.CreateFromImage(image.ToArray());
        var compilation = CreateCompilation(assemblyName, sources).AddReferences(reference);
        var driver = CreateDriver().RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        return new GeneratorRun(driver, compilation, output, diagnostics);
    }

    public static GeneratorRun ExecuteWith(string assemblyName, string? moduleName, params string[] sources)
    {
        var compilation = CreateCompilation(assemblyName, sources);
        var driver = CreateDriver(moduleName).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        return new GeneratorRun(driver, compilation, output, diagnostics);
    }

    /// <summary>Applies an edit and runs the same driver again, which is what the IDE does on every keystroke.</summary>
    public GeneratorRun Edit(Func<Compilation, Compilation> change)
    {
        var edited = change(Input);
        var driver = Driver.RunGeneratorsAndUpdateCompilation(edited, out var output, out var diagnostics);
        return new GeneratorRun(driver, edited, output, diagnostics);
    }

    public string GeneratedSource(string hintNameEnd) =>
        Result.Results[0].GeneratedSources.Single(s => s.HintName.EndsWith(hintNameEnd, StringComparison.Ordinal)).SourceText.ToString();

    public Compilation WithSource(string source) =>
        Input.AddSyntaxTrees(CSharpSyntaxTree.ParseText(source, CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview)));

    private static CSharpGeneratorDriver CreateDriver(string? moduleName = null) =>
        CSharpGeneratorDriver.Create(
            [new SinewGenerator().AsSourceGenerator()],
            optionsProvider: new BuildProperties(moduleName),
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true),
            parseOptions: CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview));

    private sealed class BuildProperties(string? moduleName) : Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptionsProvider
    {
        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GlobalOptions { get; } = new Options(moduleName);

        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;

        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;

        private sealed class Options(string? moduleName) : Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value)
            {
                value = key == "build_property.SinewModuleName" ? moduleName : null;
                return value is not null;
            }
        }
    }

    private static CSharpCompilation CreateCompilation(string assemblyName, string[] sources) =>
        CSharpCompilation.Create(
            assemblyName,
            sources.Select(source => CSharpSyntaxTree.ParseText(source, CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview))),
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    private static ImmutableArray<MetadataReference> LoadReferences()
    {
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(System.IO.Path.PathSeparator);
        var own = new[]
        {
            typeof(IMessage).Assembly.Location,
            typeof(ServiceCollectionExtensions).Assembly.Location,
            typeof(IServiceCollection).Assembly.Location,
            typeof(Microsoft.Extensions.Logging.ILogger).Assembly.Location,
        };

        return [.. platform.Concat(own).Distinct(StringComparer.OrdinalIgnoreCase).Select(path => MetadataReference.CreateFromFile(path))];
    }
}
