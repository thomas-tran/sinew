using System.Xml.Linq;

namespace Sinew.Repository.Tests;

/// <summary>A project under <c>src</c> that <c>dotnet pack</c> turns into a NuGet package.</summary>
internal sealed record PackableProject(string Id, string ProjectPath)
{
    public static IReadOnlyList<PackableProject> All { get; } = RepositoryRoot.Files("*.csproj", "src")
        .Where(file => !string.Equals(Property(file, "IsPackable"), "false", StringComparison.OrdinalIgnoreCase))
        .Select(file => new PackableProject(Path.GetFileNameWithoutExtension(file), RepositoryRoot.Relative(file)))
        .ToList();

    public string Directory => Path.GetDirectoryName(RepositoryRoot.Combine(ProjectPath))!;

    public string? Property(string name) => Property(RepositoryRoot.Combine(ProjectPath), name);

    public bool IsAotCompatible => PropertyValues(RepositoryRoot.Combine(ProjectPath), "IsAotCompatible").Any(v => v == "true");

    public bool IsMultiTargeted => File.ReadAllText(RepositoryRoot.Combine(ProjectPath)).Contains("$(SinewTargetFrameworks)", StringComparison.Ordinal);

    public override string ToString() => Id;

    private static string? Property(string projectFile, string name) => PropertyValues(projectFile, name).FirstOrDefault();

    private static IEnumerable<string> PropertyValues(string projectFile, string name) =>
        XDocument.Load(projectFile).Descendants(name).Select(e => e.Value.Trim());
}
