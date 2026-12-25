using System.Text.RegularExpressions;

namespace Sinew.Repository.Tests;

// Supply-chain rules for .github: pinned actions, least-privilege tokens, no leaked checkout credentials, bounded jobs.
// Text checks, not a YAML parse: the workflows are plain block YAML, and a rule that cannot be read from the text is a rule to simplify.
public partial class WorkflowTests
{
    private static readonly string[] CompositeActions = [".github/actions/setup/action.yml"];

    public static TheoryData<string> Workflows() => new(RepositoryRoot.Files("*.yml", ".github/workflows").Select(RepositoryRoot.Relative));

    private static string[] Lines(string relative) => File.ReadAllLines(RepositoryRoot.Combine(relative));

    [Fact]
    public void Workflows_are_found()
    {
        Assert.True(RepositoryRoot.Files("*.yml", ".github/workflows").Count() >= 7);
    }

    [Theory]
    [MemberData(nameof(Workflows))]
    public void Every_external_action_is_pinned_to_a_full_commit_SHA_with_its_version_in_a_comment(string workflow)
    {
        foreach (var line in Lines(workflow).Concat(CompositeActions.SelectMany(Lines)).Where(l => l.TrimStart().StartsWith("- uses:", StringComparison.Ordinal) || l.TrimStart().StartsWith("uses:", StringComparison.Ordinal)))
        {
            var reference = line.Split("uses:", 2)[1].Trim();
            if (reference.StartsWith("./", StringComparison.Ordinal))
            {
                continue;
            }

            Assert.True(PinnedAction().IsMatch(reference), $"{workflow}: '{reference}' is not pinned to a 40-character commit SHA followed by '# vX.Y.Z'.");
        }
    }

    [Theory]
    [MemberData(nameof(Workflows))]
    public void Workflow_declares_read_only_token_permissions_at_the_top(string workflow)
    {
        var lines = Lines(workflow);
        var top = Array.FindIndex(lines, l => l.StartsWith("permissions:", StringComparison.Ordinal));

        Assert.True(top >= 0, $"{workflow} has no top-level 'permissions:'; the token would get the repository default.");
        Assert.Equal("  contents: read", lines[top + 1]);
        Assert.DoesNotContain(lines, l => l.Contains("write-all", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Workflows))]
    public void Write_permissions_are_granted_per_job_never_at_the_top(string workflow)
    {
        var lines = Lines(workflow);
        var jobs = Array.FindIndex(lines, l => l.StartsWith("jobs:", StringComparison.Ordinal));

        Assert.DoesNotContain(lines.Take(jobs).Skip(1), l => l.Contains(": write", StringComparison.Ordinal) && l.StartsWith("  ", StringComparison.Ordinal) && lines.Take(jobs).Any(p => p.StartsWith("permissions:", StringComparison.Ordinal)) && IsTopLevelPermission(lines, l));
    }

    [Theory]
    [MemberData(nameof(Workflows))]
    public void Checkout_does_not_keep_the_token_in_the_working_copy(string workflow)
    {
        var lines = Lines(workflow);
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].Contains("uses: actions/checkout@", StringComparison.Ordinal))
            {
                continue;
            }

            var step = lines.Skip(i + 1).TakeWhile(l => !l.TrimStart().StartsWith("- ", StringComparison.Ordinal)).ToList();
            Assert.Contains(step, l => l.Trim() == "persist-credentials: false");
        }
    }

    [Theory]
    [MemberData(nameof(Workflows))]
    public void Every_job_that_runs_on_a_runner_has_a_timeout(string workflow)
    {
        var lines = Lines(workflow);
        var starts = lines.Select((line, index) => (line, index)).Where(t => JobKey().IsMatch(t.line) && t.index > Array.FindIndex(lines, l => l.StartsWith("jobs:", StringComparison.Ordinal))).Select(t => t.index).ToList();
        foreach (var start in starts)
        {
            var end = starts.Where(s => s > start).DefaultIfEmpty(lines.Length).Min();
            var job = lines[start..end];
            if (job.Any(l => l.StartsWith("    uses:", StringComparison.Ordinal)))
            {
                continue; // a call to a reusable workflow; the called job sets its own timeout
            }

            Assert.True(job.Any(l => l.StartsWith("    timeout-minutes:", StringComparison.Ordinal)), $"{workflow}: job '{lines[start].Trim()}' has no timeout-minutes; a hung job would run for six hours.");
        }
    }

    [Theory]
    [MemberData(nameof(Workflows))]
    public void Workflow_does_not_run_fork_code_with_secrets_or_a_write_token(string workflow)
    {
        Assert.DoesNotContain(Lines(workflow), l => l.Contains("pull_request_target", StringComparison.Ordinal));
        Assert.DoesNotContain(Lines(workflow), l => l.Contains("workflow_run", StringComparison.Ordinal) && l.TrimStart().StartsWith("workflow_run:", StringComparison.Ordinal));
    }

    // The lock files record packages whose version follows the SDK (Microsoft.NET.ILLink.Tasks, ILCompiler). A floating
    // "10.0.x" installs each month's new SDK, and locked restore then fails in every job until the lock files are regenerated.
    // Exact versions make an SDK update a commit that regenerates the lock files with it.
    // An advisory published after a commit is seen only by a job that runs without one.
    [Theory]
    [InlineData("bash build/check-vulnerable-packages.sh Sinew.slnx")]
    [InlineData("npm --prefix docs audit --audit-level=moderate")]
    public void The_nightly_run_checks_every_dependency_graph_for_new_advisories(string command)
    {
        Assert.Contains(Lines(".github/workflows/nightly.yml"), line => line.TrimEnd().EndsWith(command, StringComparison.Ordinal));
    }

    [Fact]
    public void CI_installs_exact_SDK_versions()
    {
        var files = CompositeActions.Concat(Directory.GetFiles(RepositoryRoot.Combine(".github/workflows"), "*.yml").Select(f => ".github/workflows/" + Path.GetFileName(f)));
        var floating = files.SelectMany(f => Lines(f).Select((line, i) => (f, i, line)))
            .Where(x => Regex.IsMatch(x.line, @"^\s*(dotnet-version:\s*)?1[01]\.\d+\.x\s*$"))
            .Select(x => $"{x.f}:{x.i + 1}: {x.line.Trim()}")
            .ToList();

        Assert.True(floating.Count == 0, "Floating SDK versions:\n" + string.Join('\n', floating));
        Assert.Contains(Lines(CompositeActions[0]), line => Regex.IsMatch(line, @"^\s*10\.0\.\d{3}\s*$"));
        Assert.Contains(Lines(CompositeActions[0]), line => Regex.IsMatch(line, @"^\s*11\.0\.\d{3}\s*$"));
    }

    [Fact]
    public void Release_publishes_only_from_the_environment_that_needs_a_reviewer_with_a_short_lived_key()
    {
        var lines = Lines(".github/workflows/release.yml");
        var publish = Array.FindIndex(lines, l => l.StartsWith("  publish:", StringComparison.Ordinal));

        Assert.True(publish > 0);
        Assert.Contains(lines.Skip(publish), l => l.Trim() == "environment: nuget");
        // Trusted publishing: the job trades its OIDC token for a key that lives minutes. No long-lived key is stored as a secret,
        // and the key only ever appears in the publish job.
        Assert.DoesNotContain(lines, l => l.Contains("secrets.NUGET_API_KEY", StringComparison.Ordinal));
        Assert.DoesNotContain(lines.Take(publish), l => l.Contains("NUGET_API_KEY", StringComparison.Ordinal));
        Assert.Contains(lines.Skip(publish), l => l.Contains("uses: NuGet/login@", StringComparison.Ordinal));
        Assert.Contains(lines.Skip(publish), l => l.Contains("steps.login.outputs.NUGET_API_KEY", StringComparison.Ordinal));
    }

    // The OIDC token is the credential that publishes and attests. Only the two jobs that need it may ask for it.
    [Fact]
    public void Release_grants_id_token_write_only_to_the_attest_and_publish_jobs()
    {
        var lines = Lines(".github/workflows/release.yml");
        string? job = null;
        var holders = new List<string>();
        foreach (var line in lines)
        {
            if (line.Length > 2 && line[0] == ' ' && line[1] == ' ' && line[2] != ' ' && line.TrimEnd().EndsWith(':'))
            {
                job = line.Trim().TrimEnd(':');
            }
            else if (line.Trim() == "id-token: write" && job is not null)
            {
                holders.Add(job);
            }
        }

        Assert.Equal(["attest", "publish"], holders);
    }

    // A tag can point at any commit, including one on an unreviewed branch. The release branch is where review and CI happen, so a tag
    // whose commit is not an ancestor of it must stop the run before anything is built, attested or published.
    [Fact]
    public void Release_stops_unless_the_tagged_commit_is_reachable_from_the_release_branch()
    {
        var lines = Lines(".github/workflows/release.yml");
        var test = Array.FindIndex(lines, l => l.StartsWith("  test:", StringComparison.Ordinal));
        var attest = Array.FindIndex(lines, l => l.StartsWith("  attest:", StringComparison.Ordinal));
        var testJob = lines[test..attest];
        var check = Array.FindIndex(testJob, l => l.Contains("git merge-base --is-ancestor", StringComparison.Ordinal));
        var build = Array.FindIndex(testJob, l => l.Contains("dotnet build", StringComparison.Ordinal));

        Assert.True(check > 0, "release.yml has no 'git merge-base --is-ancestor' check in the test job.");
        Assert.True(check < build, "The branch check must run before the build, so a tag on another branch builds and publishes nothing.");
        Assert.Contains("RELEASE_BRANCH", testJob[check], StringComparison.Ordinal);
        Assert.Contains("GITHUB_SHA", testJob[check], StringComparison.Ordinal);
    }

    [Fact]
    public void Release_branch_check_has_the_full_history_it_needs_and_cannot_be_skipped_or_ignored()
    {
        var lines = Lines(".github/workflows/release.yml").Where(l => !l.TrimStart().StartsWith('#')).ToArray();
        var test = Array.FindIndex(lines, l => l.StartsWith("  test:", StringComparison.Ordinal));
        var checkout = Array.FindIndex(lines, test, l => l.Contains("uses: actions/checkout@", StringComparison.Ordinal));
        var checkoutStep = lines.Skip(checkout + 1).TakeWhile(l => !l.TrimStart().StartsWith("- ", StringComparison.Ordinal)).Select(l => l.Trim()).ToList();

        Assert.Contains("fetch-depth: 0", checkoutStep);
        Assert.DoesNotContain(lines, l => l.Contains("continue-on-error", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("|| true", StringComparison.Ordinal));
        Assert.Matches(@"^[a-z][\w./-]*$", ReleaseBranch(lines));
    }

    [Fact]
    public void Release_is_triggered_only_by_version_tags_or_by_hand()
    {
        var lines = Lines(".github/workflows/release.yml");
        var on = Array.FindIndex(lines, l => l.StartsWith("on:", StringComparison.Ordinal));
        var permissions = Array.FindIndex(lines, l => l.StartsWith("permissions:", StringComparison.Ordinal));
        var trigger = lines[(on + 1)..permissions].Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith('#')).Select(l => l.Trim()).ToList();

        // A manual run is the dry run: the test below makes sure it cannot attest or publish.
        Assert.Equal(["push:", "tags: [\"v*\"]", "workflow_dispatch:"], trigger);
    }

    // A manual run has no tag. Attesting writes a permanent public record and publishing pushes to NuGet, so neither job may run unless
    // the ref is a tag, whatever the trigger.
    [Theory]
    [InlineData("  attest:")]
    [InlineData("  publish:")]
    public void Release_jobs_with_lasting_effects_run_only_for_a_tag(string job)
    {
        var lines = Lines(".github/workflows/release.yml");
        var start = Array.FindIndex(lines, l => l.StartsWith(job, StringComparison.Ordinal));
        var body = lines.Skip(start + 1).TakeWhile(l => !(l.Length > 2 && l[0] == ' ' && l[1] == ' ' && l[2] != ' ' && l.TrimEnd().EndsWith(':')));

        Assert.True(start > 0, job + " not found in release.yml.");
        Assert.Contains(body, l => l.Trim() == "if: github.ref_type == 'tag'");
    }

    [Theory]
    [MemberData(nameof(Workflows))]
    public void No_workflow_creates_or_pushes_a_tag_or_a_commit(string workflow)
    {
        foreach (var line in Lines(workflow).Where(l => !l.TrimStart().StartsWith('#')))
        {
            Assert.DoesNotContain("git tag", line, StringComparison.Ordinal);
            Assert.DoesNotContain("git push", line, StringComparison.Ordinal);
        }
    }

    // docs.yml deploys to GitHub Pages, which needs id-token: write for that one deploy job; it never writes attestations.
    [Theory]
    [MemberData(nameof(Workflows))]
    public void Only_the_release_attest_job_may_write_attestations_and_only_it_and_Pages_may_request_an_OIDC_token(string workflow)
    {
        var lines = Lines(workflow);
        var grants = lines.Select((l, i) => (l, i)).Where(t => !t.l.TrimStart().StartsWith('#') && (t.l.Contains("id-token: write", StringComparison.Ordinal) || t.l.Contains("attestations: write", StringComparison.Ordinal))).ToList();

        if (workflow == ".github/workflows/docs.yml")
        {
            Assert.DoesNotContain(grants, g => g.l.Contains("attestations", StringComparison.Ordinal));
            return;
        }

        if (workflow != ".github/workflows/release.yml")
        {
            Assert.Empty(grants);
            return;
        }

        var attest = Array.FindIndex(lines, l => l.StartsWith("  attest:", StringComparison.Ordinal));
        var next = lines.Select((l, i) => (l, i)).Where(t => t.i > attest && JobKey().IsMatch(t.l)).Select(t => t.i).DefaultIfEmpty(lines.Length).Min();

        // attest: id-token and attestations. publish: id-token only, for the NuGet trusted-publishing login (its own test names the jobs).
        var attestGrants = grants.Where(g => g.i > attest && g.i < next).ToList();
        Assert.Equal(2, attestGrants.Count);
        Assert.Single(grants, g => g.l.Contains("attestations: write", StringComparison.Ordinal));
        Assert.Equal(3, grants.Count);
    }

    [Fact]
    public void Release_attests_the_packages_and_the_SBOM_before_anything_is_published()
    {
        var text = File.ReadAllText(RepositoryRoot.Combine(".github/workflows/release.yml"));
        var lines = Lines(".github/workflows/release.yml");
        var publish = Array.FindIndex(lines, l => l.StartsWith("  publish:", StringComparison.Ordinal));

        Assert.Contains("actions/attest-build-provenance@", text, StringComparison.Ordinal);
        Assert.Contains("artifacts/packages/*.nupkg", text, StringComparison.Ordinal);
        Assert.Contains("artifacts/sbom/sinew.spdx.json", text, StringComparison.Ordinal);
        Assert.Equal("    needs: [test, attest]", lines[publish + 1]);
    }

    // A version on nuget.org cannot be replaced. With --skip-duplicate, a re-run after a moved tag skipped the versions already there and left
    // nuget.org and the attested GitHub release on different builds (1.0.0-rc.1.3).
    [Fact]
    public void Release_stops_before_attesting_or_pushing_when_nuget_org_has_a_version_from_another_commit()
    {
        var lines = Lines(".github/workflows/release.yml").Where(l => !l.TrimStart().StartsWith('#')).ToArray();
        var test = Array.FindIndex(lines, l => l.StartsWith("  test:", StringComparison.Ordinal));
        var attest = Array.FindIndex(lines, l => l.StartsWith("  attest:", StringComparison.Ordinal));
        var publish = Array.FindIndex(lines, l => l.StartsWith("  publish:", StringComparison.Ordinal));
        const string Check = "bash build/check-published-commit.sh artifacts/packages";

        var inTest = Array.FindIndex(lines, test, attest - test, l => l.Contains(Check, StringComparison.Ordinal));
        var upload = Array.FindIndex(lines, test, attest - test, l => l.Contains("uses: actions/upload-artifact@", StringComparison.Ordinal));
        Assert.True(inTest > 0 && inTest < upload, "The test job must run the nuget.org commit check before it hands the packages to the attest job.");

        var inPublish = Array.FindIndex(lines, publish, l => l.Contains(Check + " already-published.txt", StringComparison.Ordinal));
        var login = Array.FindIndex(lines, publish, l => l.Contains("uses: NuGet/login@", StringComparison.Ordinal));
        Assert.True(inPublish > 0 && inPublish < login, "The publish job must run the nuget.org commit check before it gets a NuGet key.");

        Assert.DoesNotContain(lines, l => l.Contains("--skip-duplicate", StringComparison.Ordinal));
        Assert.True(File.Exists(RepositoryRoot.Combine("build/check-published-commit.sh")), "build/check-published-commit.sh is missing.");
    }

    [Fact]
    public void Release_checks_the_tagged_dependencies_for_vulnerabilities_before_handing_packages_to_attestation()
    {
        var lines = Lines(".github/workflows/release.yml").Where(l => !l.TrimStart().StartsWith('#')).ToArray();
        var test = Array.FindIndex(lines, l => l.StartsWith("  test:", StringComparison.Ordinal));
        var attest = Array.FindIndex(lines, l => l.StartsWith("  attest:", StringComparison.Ordinal));
        const string Check = "bash build/check-vulnerable-packages.sh Sinew.slnx";

        var inTest = Array.FindIndex(lines, test, attest - test, l => l.Contains(Check, StringComparison.Ordinal));
        var upload = Array.FindIndex(lines, test, attest - test, l => l.Contains("uses: actions/upload-artifact@", StringComparison.Ordinal));
        Assert.True(inTest > 0 && inTest < upload, "The test job must check for vulnerable dependencies before it hands the packages to the attest job.");
        Assert.Contains(Lines(".github/workflows/nightly.yml"), l => l.Contains(Check, StringComparison.Ordinal));

        var script = File.ReadAllText(RepositoryRoot.Combine("build/check-vulnerable-packages.sh"));
        Assert.Contains("--format json", script, StringComparison.Ordinal);
        Assert.Contains("--include-transitive", script, StringComparison.Ordinal);
    }

    [Fact]
    public void The_SBOM_tool_is_pinned_to_an_exact_version_in_the_tool_manifest()
    {
        var manifest = File.ReadAllText(RepositoryRoot.Combine(".config/dotnet-tools.json"));

        Assert.Matches(""""
            "microsoft\.sbom\.dotnettool"\s*:\s*\{\s*"version"\s*:\s*"\d+\.\d+\.\d+"
            """", manifest);
    }

    [Fact]
    public void Dependabot_updates_the_actions_in_the_workflows_and_in_the_composite_action()
    {
        var text = File.ReadAllText(RepositoryRoot.Combine(".github/dependabot.yml"));
        var block = text[text.IndexOf("package-ecosystem: github-actions", StringComparison.Ordinal)..];

        Assert.Contains("/.github/actions/setup", block, StringComparison.Ordinal);
    }

    [Fact]
    public void Dependency_review_denies_licences_the_project_does_not_allow()
    {
        var text = File.ReadAllText(RepositoryRoot.Combine(".github/workflows/dependency-review.yml"));

        Assert.Contains("deny-licenses:", text, StringComparison.Ordinal);
        Assert.Contains("fail-on-severity: high", text, StringComparison.Ordinal);
    }

    // The authoring standard (docs/_authoring/STYLE.md) is enforced by scripts; the docs workflow must keep running them.
    // The front matter check stays non-strict until every page on its baseline is rewritten, so '--strict' here would fail the build.
    [Fact]
    public void Docs_workflow_runs_the_front_matter_check_without_strict_and_the_diagram_check()
    {
        var steps = Lines(".github/workflows/docs.yml").Select(l => l.Trim()).Where(l => l.StartsWith("- run:", StringComparison.Ordinal)).ToList();

        Assert.Contains("- run: node docs/scripts/check-front-matter.mjs", steps);
        Assert.Contains("- run: node docs/scripts/gen-diagrams.mjs --check", steps);
        Assert.Contains(steps, s => s.Contains("docs/scripts/check-front-matter.test.mjs", StringComparison.Ordinal) && s.Contains("docs/scripts/gen-diagrams.test.mjs", StringComparison.Ordinal));
        Assert.DoesNotContain(steps, s => s.Contains("--strict", StringComparison.Ordinal));
    }

    private static string ReleaseBranch(string[] lines)
    {
        var declaration = lines.Single(l => l.StartsWith("  RELEASE_BRANCH:", StringComparison.Ordinal));
        return declaration.Split(':', 2)[1].Trim();
    }

    private static bool IsTopLevelPermission(string[] lines, string line)
    {
        var index = Array.IndexOf(lines, line);
        var top = Array.FindIndex(lines, l => l.StartsWith("permissions:", StringComparison.Ordinal));
        var jobs = Array.FindIndex(lines, l => l.StartsWith("jobs:", StringComparison.Ordinal));
        return index > top && index < jobs;
    }

    [GeneratedRegex(@"^[\w./-]+@[0-9a-f]{40} # v\d+(\.\d+)*$")]
    private static partial Regex PinnedAction();

    [GeneratedRegex(@"^  [a-z0-9_-]+:\s*$")]
    private static partial Regex JobKey();
}
