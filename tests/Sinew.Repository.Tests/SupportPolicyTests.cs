namespace Sinew.Repository.Tests;

// Gate 10 of docs/engineering/v1-plan.md: a support policy and a changelog exist and keep their shape.
public class SupportPolicyTests
{
    [Fact]
    public void Changelog_has_an_Unreleased_section_before_any_released_version()
    {
        var lines = File.ReadAllLines(RepositoryRoot.Combine("CHANGELOG.md"));
        var unreleased = Array.FindIndex(lines, l => l.StartsWith("## [Unreleased]", StringComparison.Ordinal));
        var firstRelease = Array.FindIndex(lines, l => l.StartsWith("## [", StringComparison.Ordinal) && !l.StartsWith("## [Unreleased]", StringComparison.Ordinal));

        Assert.True(unreleased >= 0, "CHANGELOG.md has no '## [Unreleased]' heading (Keep a Changelog). New changes go there.");
        Assert.True(firstRelease < 0 || unreleased < firstRelease, "'## [Unreleased]' must come before every released version.");
    }

    [Fact]
    public void Changelog_uses_only_the_Keep_a_Changelog_section_names()
    {
        string[] allowed = ["Added", "Changed", "Deprecated", "Removed", "Fixed", "Security", "Not included"];
        var sections = File.ReadAllLines(RepositoryRoot.Combine("CHANGELOG.md")).Where(l => l.StartsWith("### ", StringComparison.Ordinal)).Select(l => l[4..].Trim());

        Assert.All(sections, section => Assert.Contains(section, allowed));
    }

    [Fact]
    public void Support_policy_covers_versions_deprecation_public_api_and_target_frameworks()
    {
        var text = File.ReadAllText(RepositoryRoot.Combine("SUPPORT.md"));

        string[] required = ["## Versioning", "## Which versions get fixes", "## Public API and breaking changes", "## Deprecation", "## Supported .NET versions", "PublicAPI.Shipped.txt", "net10.0", "net11.0"];
        Assert.All(required, heading => Assert.Contains(heading, text, StringComparison.Ordinal));
    }

    [Fact]
    public void Security_policy_links_the_support_policy_and_the_threat_model()
    {
        var text = File.ReadAllText(RepositoryRoot.Combine("SECURITY.md"));

        Assert.Contains("SUPPORT.md", text, StringComparison.Ordinal);
        Assert.Contains("docs/engineering/threat-model.md", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Docs_site_has_a_support_page_in_the_guide_sidebar()
    {
        Assert.True(File.Exists(RepositoryRoot.Combine("docs/guide/support.md")));
        Assert.Contains("/guide/support", File.ReadAllText(RepositoryRoot.Combine("docs/.vitepress/config.mts")), StringComparison.Ordinal);
    }
}
