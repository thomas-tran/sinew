using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Sinew.Repository.Tests;

// Facts about how every package is built, read from the project files. PackageContentTests checks the packed result.
public class PackageMetadataTests
{
    public static TheoryData<string> Packages() => new(PackableProject.All.Select(p => p.Id));

    private static PackableProject Find(string id) => PackableProject.All.Single(p => p.Id == id);

    [Fact]
    public void Every_packable_project_is_found()
    {
        Assert.True(PackableProject.All.Count >= 13, $"Expected at least 13 packable projects, found {PackableProject.All.Count}: {string.Join(", ", PackableProject.All)}.");
    }

    [Fact]
    public void The_environment_check_of_the_tool_knows_every_package()
    {
        var list = File.ReadAllText(RepositoryRoot.Combine("src/Sinew.Tool/SinewPackages.cs"));
        var known = Regex.Matches(list, "^\\s+\"(?<id>[^\"]+)\",\\s*$", RegexOptions.Multiline).Select(match => match.Groups["id"].Value);

        Assert.Equal(PackableProject.All.Select(p => p.Id).Order(StringComparer.Ordinal), known.Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Packages))]
    public void Package_has_a_description_of_its_own(string id)
    {
        var description = Find(id).Property("Description");

        Assert.False(string.IsNullOrWhiteSpace(description), $"{id} has no <Description>. NuGet shows it in search results.");
    }

    [Theory]
    [MemberData(nameof(Packages))]
    public void Package_tracks_its_public_API(string id)
    {
        var project = Find(id);
        if (project.Property("SinewTrackPublicApi") == "false")
        {
            Assert.True(id is "Sinew.Tool", $"{id} opts out of PublicAPI tracking. Only the command line tool, which has no library API, may.");
            return;
        }

        Assert.True(File.Exists(Path.Combine(project.Directory, "PublicAPI.Shipped.txt")), $"{id} has no PublicAPI.Shipped.txt.");
        Assert.True(File.Exists(Path.Combine(project.Directory, "PublicAPI.Unshipped.txt")), $"{id} has no PublicAPI.Unshipped.txt.");
    }

    [Theory]
    [MemberData(nameof(Packages))]
    public void Package_advertises_aot_only_when_it_is_AOT_compatible(string id)
    {
        var project = Find(id);
        var tags = project.Property("PackageTags") ?? string.Empty;

        Assert.Equal(project.IsAotCompatible, tags.Split(';').Contains("aot"));
    }

    [Fact]
    public void Common_package_properties_are_set_for_every_package()
    {
        var packaging = XDocument.Load(RepositoryRoot.Combine("build/Packaging.props"));

        Assert.Equal("Apache-2.0", Value(packaging, "PackageLicenseExpression"));
        Assert.Equal("README.md", Value(packaging, "PackageReadmeFile"));
        Assert.Equal("icon.png", Value(packaging, "PackageIcon"));
        Assert.Equal("true", Value(packaging, "IncludeSymbols"));
        Assert.Equal("snupkg", Value(packaging, "SymbolPackageFormat"));
        Assert.Equal("true", Value(packaging, "EnablePackageValidation"));
        Assert.Equal("true", Value(packaging, "EmbedUntrackedSources"));
        Assert.Contains("https://github.com/", Value(packaging, "RepositoryUrl"), StringComparison.Ordinal);
        Assert.True(File.Exists(RepositoryRoot.Combine("README.md")));
        Assert.True(File.Exists(RepositoryRoot.Combine("build/icon.png")));
        Assert.True(File.Exists(RepositoryRoot.Combine("LICENSE")));
    }

    // nuget.org shows HTML tags in a package readme as text, so the packages carry their own Markdown-only readme, not the
    // repository README.md (which uses HTML for centring on GitHub).
    [Fact]
    public void Packages_carry_a_Markdown_only_readme()
    {
        var packaging = File.ReadAllText(RepositoryRoot.Combine("build/Packaging.props"));
        Assert.Contains("nuget-readme.md\" Pack=\"true\" PackagePath=\"README.md\"", packaging, StringComparison.Ordinal);

        var readme = File.ReadAllText(RepositoryRoot.Combine("build/nuget-readme.md"));
        Assert.DoesNotMatch(@"<\s*/?\s*(p|h[1-6]|img|a|br|div|details|summary|b|table)\b", readme);
        Assert.Contains("https://thomas-tran.github.io/sinew/", readme, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_is_deterministic_and_has_no_SourceLink()
    {
        var props = XDocument.Load(RepositoryRoot.Combine("Directory.Build.props"));

        Assert.Equal("true", Value(props, "Deterministic"));
        Assert.Equal("false", Value(props, "EnableSourceLink"));
        Assert.Contains("GITHUB_ACTIONS", File.ReadAllText(RepositoryRoot.Combine("Directory.Build.props")), StringComparison.Ordinal);
    }

    private static string Value(XDocument document, string name) => document.Descendants(name).Select(e => e.Value.Trim()).FirstOrDefault() ?? string.Empty;
}
