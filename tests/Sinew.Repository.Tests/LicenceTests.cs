namespace Sinew.Repository.Tests;

// Gate 3 of docs/engineering/v1-plan.md: every dependency is MIT, Apache-2.0, BSD or MPL-2.0, or has a written exception in
// build/licence-allowlist.json. Reads the NuGet cache, so run `dotnet restore Sinew.slnx` first. See docs/engineering/dependency-licences.md.
public class LicenceTests
{
    private static readonly Lazy<IReadOnlyList<DependencyLicences.PackageRef>> Packages = new(DependencyLicences.PackagesInLockFiles);

    private static readonly Lazy<IReadOnlyList<DependencyLicences.Finding>> Findings = new(() => [.. Packages.Value.Select(DependencyLicences.Read).OfType<DependencyLicences.Finding>()]);

    [Fact]
    public void Lock_files_list_the_packages_to_check()
    {
        Assert.NotEmpty(Packages.Value);
    }

    [Fact]
    public void Packages_missing_from_the_NuGet_cache_fail_only_on_a_machine_that_must_have_restored_everything()
    {
        var missing = Packages.Value.Where(p => DependencyLicences.Read(p) is null).Select(p => $"{p.Id} {p.Version}").ToList();

        // CI restores with both SDKs, so every package in every lock file is cached there. A developer machine with only the .NET 10 SDK
        // never restores the net11.0-only versions; CI is where those are checked.
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
        {
            Assert.True(missing.Count == 0, "Not in the NuGet cache (restore first): " + string.Join(", ", missing));
        }

        Assert.True(missing.Count * 2 <= Packages.Value.Count, $"More than half of the {Packages.Value.Count} packages are not in {DependencyLicences.CacheDirectory()}; run 'dotnet restore Sinew.slnx'.");
    }

    [Fact]
    public void Every_cached_package_has_an_allowed_licence_or_a_written_exception()
    {
        var exceptions = DependencyLicences.LoadAllowlist();
        var problems = new List<string>();

        foreach (var finding in Findings.Value)
        {
            if (DependencyLicences.IsAllowed(finding.Licence))
            {
                continue;
            }

            var exception = exceptions.FirstOrDefault(e => string.Equals(e.Package, finding.Package.Id, StringComparison.OrdinalIgnoreCase) && (e.Version is null || e.Version == finding.Package.Version));
            if (exception is null)
            {
                problems.Add($"{finding.Package.Id} {finding.Package.Version}: '{finding.Licence}' ({finding.Source}) is not MIT, Apache-2.0, BSD or MPL-2.0. Replace the package, or add a justified entry to build/licence-allowlist.json.");
            }
            else if (exception.License != finding.Licence)
            {
                problems.Add($"{finding.Package.Id} {finding.Package.Version}: the allowlist records '{exception.License}' but the package now says '{finding.Licence}'. Re-read the licence and update the entry.");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void No_package_is_commercial_or_source_available()
    {
        string[] markers = ["COMMERCIAL", "RPL", "BUSL", "SSPL", "Elastic", "PolyForm"];
        var banned = Findings.Value.Where(f => markers.Any(m => f.Licence.Contains(m, StringComparison.Ordinal))).ToList();

        // An allowlist entry must never rescue one of these, so this test does not read the allowlist.
        Assert.True(banned.Count == 0, string.Join(", ", banned.Select(f => $"{f.Package.Id} {f.Package.Version} ({f.Licence})")));
    }

    [Fact]
    public void Every_package_in_the_central_props_file_is_resolved_by_some_project_and_therefore_checked()
    {
        var resolved = Packages.Value.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.All(DependencyLicences.PackageIdsInCentralProps(), id => Assert.True(resolved.Contains(id), $"{id} is in Directory.Packages.props but no packages.lock.json resolves it; remove it or restore the projects."));
    }

    [Fact]
    public void Every_allowlist_entry_has_a_justification_and_still_matches_a_package_in_use()
    {
        var inUse = Packages.Value.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in DependencyLicences.LoadAllowlist())
        {
            Assert.True(entry.Justification.Length >= 40, $"{entry.Package}: write what the licence is and why it is acceptable.");
            Assert.True(inUse.Contains(entry.Package), $"{entry.Package} is on the licence allowlist but no project uses it; remove the entry.");
            Assert.False(DependencyLicences.IsAllowed(entry.License), $"{entry.Package}: '{entry.License}' is already allowed; remove the entry.");
        }
    }

    [Theory]
    [InlineData("MIT", true)]
    [InlineData("Apache-2.0", true)]
    [InlineData("MIT OR Apache-2.0", true)]
    [InlineData("(MIT AND BSD-3-Clause)", true)]
    [InlineData("MIT AND PostgreSQL", false)]
    [InlineData("MIT OR GPL-3.0-only", true)]
    [InlineData("GPL-3.0-only", false)]
    [InlineData("GPL-2.0-only WITH Classpath-exception-2.0", false)]
    [InlineData("RPL-1.5", false)]
    [InlineData("BUSL-1.1", false)]
    [InlineData("LicenseRef-Commercial", false)]
    [InlineData("UNKNOWN (no licence metadata)", false)]
    [InlineData("", false)]
    public void Licence_expressions_are_judged_correctly(string expression, bool allowed)
    {
        Assert.Equal(allowed, DependencyLicences.IsAllowed(expression));
    }
}
