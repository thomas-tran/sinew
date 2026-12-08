using System.IO.Compression;
using System.Xml.Linq;

namespace Sinew.Repository.Tests;

/// <summary>
/// The packages <c>dotnet pack</c> wrote, found through <c>SINEW_PACKAGES_DIR</c>. The CI pack job sets it; on a developer machine
/// the package tests skip unless the variable points at a folder of packages (for example <c>artifacts/packages</c>).
/// </summary>
internal static class PackedPackages
{
    public const string DirectoryVariable = "SINEW_PACKAGES_DIR";
    public const string SecondDirectoryVariable = "SINEW_PACKAGES_DIR_REPEAT";

    public static string? Directory => Environment.GetEnvironmentVariable(DirectoryVariable) is { Length: > 0 } value
        ? System.IO.Path.GetFullPath(value, RepositoryRoot.Combine(string.Empty))
        : null;

    public static string? SecondDirectory => Environment.GetEnvironmentVariable(SecondDirectoryVariable) is { Length: > 0 } value
        ? System.IO.Path.GetFullPath(value, RepositoryRoot.Combine(string.Empty))
        : null;

    public static IReadOnlyList<string> PackageFiles(string? directory, string extension) =>
        directory is null || !System.IO.Directory.Exists(directory)
            ? []
            : System.IO.Directory.EnumerateFiles(directory, "*" + extension).Order(StringComparer.Ordinal).ToList();

    public static string IdOf(string packageFile) => Open(packageFile).Id;

    public static Package Open(string packageFile)
    {
        using var zip = ZipFile.OpenRead(packageFile);
        var nuspecEntry = zip.Entries.Single(e => e.FullName.EndsWith(".nuspec", StringComparison.Ordinal) && !e.FullName.Contains('/', StringComparison.Ordinal));
        using var stream = nuspecEntry.Open();
        var nuspec = XDocument.Load(stream);
        return new Package(packageFile, nuspec, zip.Entries.Select(e => e.FullName).ToList());
    }

    public static IReadOnlyDictionary<string, string> AssemblyHashes(string packageFile)
    {
        using var zip = ZipFile.OpenRead(packageFile);
        var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries.Where(e => e.FullName.EndsWith(".dll", StringComparison.Ordinal)))
        {
            using var stream = entry.Open();
            hashes[entry.FullName] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
        }

        return hashes;
    }

    internal sealed record Package(string File, XDocument Nuspec, IReadOnlyList<string> Entries)
    {
        private XNamespace Ns => Nuspec.Root!.GetDefaultNamespace();

        public string Id => Metadata("id")!;

        public string? Metadata(string name) => Nuspec.Root!.Element(Ns + "metadata")!.Element(Ns + name)?.Value;

        public XElement MetadataElement(string name) => Nuspec.Root!.Element(Ns + "metadata")!.Element(Ns + name)!;

        public IEnumerable<(string Id, string Version)> Dependencies() =>
            Nuspec.Descendants(Ns + "dependency").Select(d => (d.Attribute("id")!.Value, d.Attribute("version")!.Value)).Distinct();

        public bool Has(string entry) => Entries.Contains(entry, StringComparer.Ordinal);

        public IEnumerable<string> Under(string prefix) => Entries.Where(e => e.StartsWith(prefix, StringComparison.Ordinal));
    }
}
