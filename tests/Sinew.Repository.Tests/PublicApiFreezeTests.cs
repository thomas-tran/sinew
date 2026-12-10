using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Sinew.Repository.Tests;

// The public API surface is recorded in PublicAPI.Shipped.txt once the owner tags the first release candidate. These tests
// check the bookkeeping around that: the files are in the shape the analyzer needs, the review page counts match, and the
// package validation baseline is a switch with one definition. They read files only.
public partial class PublicApiFreezeTests
{
    private const string NullableHeader = "#nullable enable";

    public static TheoryData<string> TrackedPackages() =>
        new(PackableProject.All.Where(p => p.Property("SinewTrackPublicApi") != "false").Select(p => p.Id));

    [Theory]
    [MemberData(nameof(TrackedPackages))]
    public void Shipped_file_starts_with_the_nullable_header_and_lists_the_surface(string id)
    {
        var lines = ReadLines(id, "PublicAPI.Shipped.txt");
        var neverReleased = PackableProject.All.Single(p => p.Id == id).Property("PackageValidationBaselineVersion") == string.Empty;

        Assert.True(
            lines.Count > 0 && lines[0] == NullableHeader && (neverReleased || lines.Count > 1),
            $"{id}: PublicAPI.Shipped.txt must start with '{NullableHeader}' and list the public surface. Only a package that has never been released (an empty PackageValidationBaselineVersion) may have the header alone.");
    }

    [Theory]
    [MemberData(nameof(TrackedPackages))]
    public void Unshipped_file_repeats_nothing_from_Shipped(string id)
    {
        var shipped = ReadLines(id, "PublicAPI.Shipped.txt").ToHashSet(StringComparer.Ordinal);
        var repeated = ReadLines(id, "PublicAPI.Unshipped.txt").Where(l => l != NullableHeader && shipped.Contains(l)).ToList();

        Assert.True(repeated.Count == 0, $"{id}: {repeated.Count} line(s) are in both files, for example '{repeated.FirstOrDefault()}'. A line moves from Unshipped to Shipped, it is not copied.");
    }

    // The inventory rows of public-api-review.md say "N types, M members (path)". A type is an entry with no signature ("->"),
    // a member is every other entry. Compared with Shipped only, so an addition waiting in Unshipped does not fail this; when a
    // release moves it to Shipped, refresh the rows (the failure message gives the numbers).
    [Fact]
    public void Public_api_review_inventory_matches_the_Shipped_files()
    {
        var page = File.ReadAllText(RepositoryRoot.Combine("docs/engineering/public-api-review.md"));
        var rows = InventoryRow().Matches(page)
            .ToDictionary(m => m.Groups["path"].Value, m => (Types: int.Parse(m.Groups["types"].Value), Members: int.Parse(m.Groups["members"].Value)));

        var mismatches = new List<string>();
        foreach (var id in PackableProject.All.Where(p => p.Property("SinewTrackPublicApi") != "false").Select(p => p.Id))
        {
            var project = PackableProject.All.Single(p => p.Id == id);
            var path = RepositoryRoot.Relative(Path.Combine(project.Directory, "PublicAPI.Shipped.txt"));
            var entries = ReadLines(id, "PublicAPI.Shipped.txt").Where(l => l != NullableHeader).ToList();
            var actual = (Types: entries.Count(l => !l.Contains(" -> ", StringComparison.Ordinal)), Members: entries.Count(l => l.Contains(" -> ", StringComparison.Ordinal)));

            if (!rows.TryGetValue(path, out var documented))
            {
                mismatches.Add($"{path}: no inventory row. Add '{actual.Types} types, {actual.Members} members (`{path}`)' under its heading.");
            }
            else if (documented != actual)
            {
                mismatches.Add($"{path}: page says {documented.Types} types, {documented.Members} members; file has {actual.Types} types, {actual.Members} members.");
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches));
    }

    // Nothing is published, so the baseline is empty (EnablePackageValidation still compares the target frameworks inside a
    // package). The one switch is SinewApiBaselineVersion; the SDK property is derived from it in one place.
    [Fact]
    public void Baseline_switch_is_empty_or_a_version_and_feeds_the_SDK_property_only_when_set()
    {
        var packaging = XDocument.Load(RepositoryRoot.Combine("build/Packaging.props"));

        var switches = packaging.Descendants("SinewApiBaselineVersion").ToList();
        var value = Assert.Single(switches).Value.Trim();
        Assert.True(value.Length == 0 || StableOrRelease().IsMatch(value), $"SinewApiBaselineVersion is '{value}'; it must be empty or a version that exists on the feed, such as 1.0.0 or 1.0.0-rc.1.");

        var derived = Assert.Single(packaging.Descendants("PackageValidationBaselineVersion"));
        Assert.Equal("$(SinewApiBaselineVersion)", derived.Value.Trim());
        Assert.Equal("'$(SinewApiBaselineVersion)' != ''", (string?)derived.Parent!.Attribute("Condition"));
    }

    // A package that was not in the baseline (a new package after 1.0) has no earlier version to compare with, so its project
    // may clear the baseline, and only clear it. Setting a version in a project would hide the switch above.
    [Fact]
    public void Projects_and_other_props_never_set_a_baseline_version()
    {
        var files = RepositoryRoot.Files("*.csproj").Concat(RepositoryRoot.Files("*.props")).Concat(RepositoryRoot.Files("*.targets"))
            .Where(f => RepositoryRoot.Relative(f) != "build/Packaging.props");

        foreach (var file in files)
        {
            foreach (var element in XDocument.Load(file).Descendants().Where(e => e.Name.LocalName is "PackageValidationBaselineVersion" or "SinewApiBaselineVersion"))
            {
                Assert.True(element.Value.Trim().Length == 0, $"{RepositoryRoot.Relative(file)} sets {element.Name.LocalName} to '{element.Value.Trim()}'. Only build/Packaging.props sets a baseline; a project may only clear it.");
            }
        }
    }

    private static List<string> ReadLines(string id, string file)
    {
        var project = PackableProject.All.Single(p => p.Id == id);
        return File.ReadAllLines(Path.Combine(project.Directory, file)).Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToList();
    }

    [GeneratedRegex(@"(?<types>\d+) types, (?<members>\d+) members \(`(?<path>[^`]+)`\)")]
    private static partial Regex InventoryRow();

    [GeneratedRegex(@"^\d+\.\d+\.\d+(-[0-9A-Za-z][0-9A-Za-z.-]*)?$")]
    private static partial Regex StableOrRelease();
}
