using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Analyzers.Tests.Support;

/// <summary>A one-document C# project that references the real Sinew assemblies, as a consumer's project does.</summary>
internal sealed class SourceProject : IDisposable
{
    private static readonly ImmutableArray<MetadataReference> References = LoadReferences();

    private readonly AdhocWorkspace _workspace;

    private SourceProject(AdhocWorkspace workspace, Document document)
    {
        _workspace = workspace;
        Document = document;
    }

    public Document Document { get; }

    public static SourceProject Create(string source)
    {
        var workspace = new AdhocWorkspace(MefHostServices.Create(MefHostServices.DefaultAssemblies));
        var projectId = ProjectId.CreateNewId();
        var project = workspace
            .AddProject(ProjectInfo.Create(
                projectId,
                VersionStamp.Create(),
                "Shop.Orders",
                "Shop.Orders",
                LanguageNames.CSharp,
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable),
                parseOptions: new CSharpParseOptions(LanguageVersion.Preview),
                metadataReferences: References))
            .AddDocument("Source.cs", source)
            .Project;
        return new SourceProject(workspace, project.Documents.Single());
    }

    public async Task<Compilation> CompileAsync() => (await Document.Project.GetCompilationAsync().ConfigureAwait(false))!;

    public void Dispose() => _workspace.Dispose();

    private static ImmutableArray<MetadataReference> LoadReferences()
    {
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(System.IO.Path.PathSeparator);
        var own = new[]
        {
            typeof(IMessage).Assembly.Location,
            typeof(ServiceCollectionExtensions).Assembly.Location,
        };

        return [.. platform.Concat(own).Distinct(StringComparer.OrdinalIgnoreCase).Select(path => MetadataReference.CreateFromFile(path))];
    }
}
