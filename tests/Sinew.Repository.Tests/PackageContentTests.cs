using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Sinew.Repository.Tests;

// Dry run of a release: reads the packages `dotnet pack` wrote and publishes nothing. CI runs it after packing with
// SINEW_PACKAGES_DIR set; see PackedPackages.
public class PackageContentTests
{
    private static IReadOnlyList<string> Nupkgs => PackedPackages.PackageFiles(PackedPackages.Directory, ".nupkg");

    // One placeholder row when no package folder is set, so the theories skip instead of failing for lack of data.
    public static TheoryData<string> PackageFiles() => PackedPackages.Directory is null ? ["(no package folder)"] : new(Nupkgs.Select(Path.GetFileName)!);

    private static string FileOf(string name) => Path.Combine(PackedPackages.Directory!, name);

    private static PackableProject ProjectOf(PackedPackages.Package package) => PackableProject.All.Single(p => p.Id == package.Id);

    [Fact]
    public void Pack_wrote_one_package_for_every_packable_project()
    {
        if (!RequirePackages())
        {
            return;
        }

        var packed = Nupkgs.Select(PackedPackages.IdOf).Order(StringComparer.Ordinal).ToList();
        var expected = PackableProject.All.Select(p => p.Id).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(expected, packed);
    }

    [Fact]
    public void Every_package_has_the_same_version_and_depends_on_its_siblings_at_that_version()
    {
        if (!RequirePackages())
        {
            return;
        }

        var packages = Nupkgs.Select(PackedPackages.Open).ToList();
        var versions = packages.Select(p => p.Metadata("version")).Distinct().ToList();

        Assert.Single(versions);
        foreach (var package in packages)
        {
            foreach (var (id, version) in package.Dependencies().Where(d => d.Id.StartsWith("Sinew.", StringComparison.Ordinal) || d.Id == "Sinew"))
            {
                Assert.True(version == versions[0], $"{package.Id} depends on {id} {version}, not {versions[0]}.");
            }
        }
    }

    [Theory]
    [MemberData(nameof(PackageFiles))]
    public void Package_metadata_is_complete(string name)
    {
        if (!RequirePackages())
        {
            return;
        }

        var package = PackedPackages.Open(FileOf(name));
        var project = ProjectOf(package);

        Assert.Equal("Apache-2.0", package.MetadataElement("license").Value);
        Assert.Equal("expression", package.MetadataElement("license").Attribute("type")?.Value);
        Assert.Equal("README.md", package.Metadata("readme"));
        Assert.Equal("icon.png", package.Metadata("icon"));
        Assert.True(package.Has("README.md"), $"{package.Id} does not contain README.md.");
        Assert.True(package.Has("icon.png"), $"{package.Id} does not contain icon.png.");
        Assert.Equal(project.Property("Description"), package.Metadata("description"));
        Assert.False(string.IsNullOrWhiteSpace(package.Metadata("authors")));
        Assert.False(string.IsNullOrWhiteSpace(package.Metadata("projectUrl")));
        Assert.Equal("git", package.MetadataElement("repository").Attribute("type")?.Value);
        Assert.False(string.IsNullOrWhiteSpace(package.MetadataElement("repository").Attribute("url")?.Value));
        Assert.Equal(project.IsAotCompatible, (package.Metadata("tags") ?? string.Empty).Split(' ').Contains("aot"));
    }

    // nuget.org answers a push of such a package with 400 "duplicated files in the same folder", after the build, tests and pack passed:
    // 1.0.0-rc.1.1 and 1.0.0-rc.1.2 lost Sinew.Compat.MediatR, and with it the packages that were to be pushed after it, to two README.md files.
    [Theory]
    [MemberData(nameof(PackageFiles))]
    public void Package_has_no_file_twice(string name)
    {
        if (!RequirePackages())
        {
            return;
        }

        var package = PackedPackages.Open(FileOf(name));
        var twice = package.Entries.GroupBy(e => e, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();

        Assert.True(twice.Count == 0, $"{package.Id} contains {string.Join(", ", twice)} more than once.");
    }

    [Theory]
    [MemberData(nameof(PackageFiles))]
    public void Package_carries_an_assembly_and_documentation_for_every_target_framework(string name)
    {
        if (!RequirePackages())
        {
            return;
        }

        var package = PackedPackages.Open(FileOf(name));
        var project = ProjectOf(package);
        if (project.Id == "Sinew.Tool")
        {
            Assert.True(package.Has("tools/net10.0/any/DotnetToolSettings.xml"));
            Assert.True(package.Has("tools/net10.0/any/Sinew.Tool.dll"));
            return;
        }

        var frameworks = project.IsMultiTargeted ? new[] { "net10.0", "net11.0" } : ["net10.0"];
        foreach (var framework in frameworks)
        {
            Assert.True(package.Has($"lib/{framework}/{package.Id}.dll"), $"{package.Id} has no lib/{framework}/{package.Id}.dll.");
            Assert.True(package.Has($"lib/{framework}/{package.Id}.xml"), $"{package.Id} has no XML documentation for {framework}.");
        }

        Assert.DoesNotContain(package.Under("lib/"), entry => entry.EndsWith(".pdb", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(PackageFiles))]
    public void Package_has_a_symbol_package_with_a_portable_pdb_for_every_assembly(string name)
    {
        if (!RequirePackages())
        {
            return;
        }

        var package = PackedPackages.Open(FileOf(name));
        var symbols = Path.ChangeExtension(FileOf(name), ".snupkg");
        Assert.True(File.Exists(symbols), $"{package.Id} has no .snupkg next to the .nupkg.");

        using var snupkg = ZipFile.OpenRead(symbols);
        var pdbs = snupkg.Entries.Select(e => e.FullName).Where(e => e.EndsWith(".pdb", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        var assemblies = package.Under("lib/").Where(e => e.EndsWith($"/{package.Id}.dll", StringComparison.Ordinal)).ToList();
        if (assemblies.Count == 0)
        {
            Assert.NotEmpty(pdbs);
            return;
        }

        foreach (var assembly in assemblies)
        {
            Assert.Contains(Path.ChangeExtension(assembly, ".pdb").Replace((char)92, '/'), pdbs);
        }

        foreach (var entry in snupkg.Entries.Where(e => e.FullName.EndsWith(".pdb", StringComparison.Ordinal)))
        {
            using var stream = entry.Open();
            var magic = new byte[4];
            stream.ReadExactly(magic);
            Assert.True(magic.SequenceEqual("BSJB"u8.ToArray()), $"{entry.FullName} is not a portable PDB (a portable PDB starts with BSJB).");
        }
    }

    // The DDL scripts are embedded resources with explicit names (ADR M15). A store that cannot load its script fails at start, so the
    // packed assembly, not only the build output, must carry them.
    private static readonly Dictionary<string, string[]> EmbeddedScripts = new(StringComparer.Ordinal)
    {
        ["Sinew.Store.PostgreSql"] = ["Sinew.Store.PostgreSql.schema.sql"],
        ["Sinew.Store.EntityFrameworkCore"] = ["Sinew.Store.EntityFrameworkCore.postgresql.schema.sql", "Sinew.Store.EntityFrameworkCore.sqlserver.schema.sql"],
    };

    [Fact]
    public void Store_packages_carry_their_schema_scripts_as_embedded_resources_in_every_assembly()
    {
        if (!RequirePackages())
        {
            return;
        }

        var stores = Nupkgs.Select(PackedPackages.Open).Where(p => EmbeddedScripts.ContainsKey(p.Id)).ToList();
        Assert.Equal(EmbeddedScripts.Count, stores.Count);
        foreach (var package in stores)
        {
            var assemblies = package.Under("lib/").Where(e => e.EndsWith($"/{package.Id}.dll", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(assemblies);
            foreach (var assembly in assemblies)
            {
                var resources = ManifestResourceNames(package.File, assembly);
                foreach (var expected in EmbeddedScripts[package.Id])
                {
                    Assert.True(resources.Contains(expected), $"{assembly} has no embedded resource '{expected}'. It has: {string.Join(", ", resources)}.");
                }
            }
        }
    }

    private static HashSet<string> ManifestResourceNames(string packageFile, string entry)
    {
        using var zip = ZipFile.OpenRead(packageFile);
        using var stream = new MemoryStream();
        using (var source = zip.GetEntry(entry)!.Open())
        {
            source.CopyTo(stream);
        }

        stream.Position = 0;
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        return reader.ManifestResources.Select(h => reader.GetString(reader.GetManifestResource(h).Name)).ToHashSet(StringComparer.Ordinal);
    }

    [Fact]
    public void Sinew_package_carries_the_generator_the_analyzers_and_the_build_props()
    {
        if (!RequirePackages())
        {
            return;
        }

        var package = Nupkgs.Select(PackedPackages.Open).Single(p => p.Id == "Sinew");

        foreach (var entry in new[]
        {
            "analyzers/dotnet/cs/Sinew.Generators.dll",
            "analyzers/dotnet/cs/Sinew.Analyzers.dll",
            "analyzers/dotnet/cs/Sinew.Analyzers.CodeFixes.dll",
            "buildTransitive/Sinew.props",
        })
        {
            Assert.True(package.Has(entry), $"The Sinew package has no {entry}.");
        }
    }

    [Fact]
    public void No_package_depends_on_a_build_or_test_only_package()
    {
        if (!RequirePackages())
        {
            return;
        }

        var forbidden = new[] { "MinVer", "Microsoft.CodeAnalysis.PublicApiAnalyzers", "Microsoft.CodeAnalysis.Analyzers", "BenchmarkDotNet", "Testcontainers" };
        foreach (var package in Nupkgs.Select(PackedPackages.Open))
        {
            foreach (var (id, _) in package.Dependencies())
            {
                Assert.DoesNotContain(id, forbidden);
            }
        }
    }

    // Two packs of the same commit, with bin and obj removed in between, must give byte-identical assemblies. The nupkg files themselves
    // differ (zip timestamps), so the assemblies are compared.
    [Fact]
    public void Packing_the_same_commit_twice_gives_identical_assemblies()
    {
        if (!RequirePackages())
        {
            return;
        }

        var second = PackedPackages.SecondDirectory;
        Assert.SkipWhen(second is null, $"Set {PackedPackages.SecondDirectoryVariable} to a second pack of the same commit to compare the two.");

        var first = Nupkgs.ToDictionary(PackedPackages.IdOf, PackedPackages.AssemblyHashes);
        var again = PackedPackages.PackageFiles(second, ".nupkg").ToDictionary(PackedPackages.IdOf, PackedPackages.AssemblyHashes);

        Assert.Equal(first.Keys.Order(StringComparer.Ordinal), again.Keys.Order(StringComparer.Ordinal));
        foreach (var (id, hashes) in first)
        {
            foreach (var (entry, hash) in hashes)
            {
                Assert.True(again[id].TryGetValue(entry, out var other) && other == hash, $"{id}: {entry} differs between two builds. The build is not deterministic.");
            }
        }
    }

    private static bool RequirePackages()
    {
        if (PackedPackages.Directory is null)
        {
            Assert.Skip($"Set {PackedPackages.DirectoryVariable} to a folder of packages from 'dotnet pack' to run the package tests.");
            return false;
        }

        Assert.NotEmpty(Nupkgs);
        return true;
    }
}
