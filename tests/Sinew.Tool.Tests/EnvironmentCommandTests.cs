using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Sinew.Tool.Tests.Support;

namespace Sinew.Tool.Tests;

/// <summary><c>sinew environment check</c> against a scripted <c>dotnet</c> and the files a build writes next to an assembly.</summary>
public sealed class EnvironmentCommandTests : IDisposable
{
    private const string Runtimes = """
        Microsoft.AspNetCore.App 10.0.16 [/usr/share/dotnet/shared/Microsoft.AspNetCore.App]
        Microsoft.NETCore.App 9.0.23 [/usr/share/dotnet/shared/Microsoft.NETCore.App]
        Microsoft.NETCore.App 10.0.16 [/usr/share/dotnet/shared/Microsoft.NETCore.App]
        """;

    private const string Net10 = """{ "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" } } }""";

    private readonly TestAssembly.TempDirectory _temp = new();
    private readonly ScriptedDotNet _dotnet = new();
    private readonly Dictionary<string, string> _environment = [];

    private sealed record CliResult(int ExitCode, string Output, string Error);

    public void Dispose() => _temp.Dispose();

    private CliResult Run(params string[] args)
    {
        var output = new StringWriter { NewLine = "\n" };
        var error = new StringWriter { NewLine = "\n" };
        var exitCode = SinewCli.RunAsync(["environment", "check", .. args], output, error, _dotnet, environment: _environment.GetValueOrDefault).GetAwaiter().GetResult();
        return new CliResult(exitCode, output.ToString(), error.ToString());
    }

    private string Assembly(string? runtimeConfig = null, params string[] libraries)
    {
        File.WriteAllText(_temp.File("Shop.dll"), string.Empty);
        if (runtimeConfig is not null)
        {
            File.WriteAllText(_temp.File("Shop.runtimeconfig.json"), runtimeConfig);
        }

        if (libraries.Length > 0)
        {
            var entries = string.Join(", ", Array.ConvertAll(libraries, library => $$""" "{{library}}": { "type": "package" }"""));
            File.WriteAllText(_temp.File("Shop.deps.json"), $$"""{ "libraries": { {{entries}} } }""");
        }

        return _temp.File("Shop.dll");
    }

    private static string RuntimeConfig(string version, string rollForward) =>
        $$"""{ "runtimeOptions": { "rollForward": "{{rollForward}}", "framework": { "name": "Microsoft.NETCore.App", "version": "{{version}}" } } }""";

    [Theory]
    [InlineData("10.0.100", 0, "ok")]
    [InlineData("11.0.101", 0, "ok")]
    [InlineData("11.0.100-rc.1.25451.107", 0, "ok")]
    [InlineData("10.0.100-rc.2.25502.107", 1, "fail")]
    [InlineData("9.0.300", 1, "fail")]
    public void Without_a_target_the_SDK_is_checked(string sdk, int exitCode, string status)
    {
        _dotnet.Sdk = new HostResult(0, sdk + "\n");

        var result = Run();

        Assert.Equal(exitCode, result.ExitCode);
        Assert.StartsWith(status, result.Output, StringComparison.Ordinal);
        Assert.Contains(sdk, result.Output, StringComparison.Ordinal);
        Assert.Contains("10.0.100", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void An_SDK_that_global_json_asks_for_and_that_is_not_installed_is_a_failure_with_the_reason()
    {
        _dotnet.Sdk = new HostResult(155, "A compatible .NET SDK was not found.\nRequested SDK version: 12.0.100\n");

        var result = Run();

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Requested SDK version: 12.0.100", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_built_assembly_passes_with_its_runtimes_installed_and_one_Sinew_version()
    {
        var target = Assembly(
            """{ "runtimeOptions": { "frameworks": [ { "name": "Microsoft.NETCore.App", "version": "10.0.0" }, { "name": "Microsoft.AspNetCore.App", "version": "10.0.0" } ] } }""",
            "Sinew/1.0.0", "Sinew.Messaging/1.0.0", "Sinew.Contrib/7.0.0", "Npgsql/10.0.0");

        var result = Run(target);

        Assert.Equal(string.Empty, result.Error);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            """
            ok    Shop: runtime Microsoft.NETCore.App 10.0.0 is satisfied by 10.0.16
            ok    Shop: runtime Microsoft.AspNetCore.App 10.0.0 is satisfied by 10.0.16
            ok    Shop: 2 Sinew packages, all version 1.0.0

            """.ReplaceLineEndings("\n"),
            result.Output);
        Assert.DoesNotContain("--version", _dotnet.Calls);
    }

    [Fact]
    public void A_missing_runtime_fails_and_lists_the_installed_versions()
    {
        var result = Run(Assembly(RuntimeConfig("11.0.0", "Minor")));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("fail  Shop: runtime Microsoft.NETCore.App 11.0.0 (roll forward: Minor) is not installed; found 9.0.23, 10.0.16", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("9.0.0", "Minor", 0)]
    [InlineData("8.0.0", "Minor", 1)]
    [InlineData("8.0.0", "Major", 0)]
    [InlineData("8.0.0", "latestMajor", 0)]
    [InlineData("10.0.17", "Major", 1)]
    [InlineData("9.0.0", "LatestPatch", 0)]
    [InlineData("9.0.24", "LatestMinor", 1)]
    [InlineData("10.0.0", "Disable", 1)]
    [InlineData("10.0.16", "Disable", 0)]
    [InlineData("10.0.0", "sideways", 1)]
    public void The_roll_forward_setting_of_the_target_decides_which_runtime_is_enough(string version, string rollForward, int exitCode) =>
        Assert.Equal(exitCode, Run(Assembly(RuntimeConfig(version, rollForward))).ExitCode);

    [Fact]
    public void LatestPatch_does_not_accept_another_minor_version()
    {
        _dotnet.Runtimes = new HostResult(0, "Microsoft.NETCore.App 10.1.0 [/dotnet/shared/Microsoft.NETCore.App]\n");

        Assert.Equal(1, Run(Assembly(RuntimeConfig("10.0.0", "LatestPatch"))).ExitCode);
        Assert.Equal(0, Run(Assembly(RuntimeConfig("10.0.0", "Minor"))).ExitCode);
    }

    [Fact]
    public void DOTNET_ROLL_FORWARD_overrides_the_setting_of_the_target()
    {
        _environment["DOTNET_ROLL_FORWARD"] = "Major";

        Assert.Equal(0, Run(Assembly(RuntimeConfig("8.0.0", "Minor"))).ExitCode);
    }

    [Theory]
    [InlineData("11.0.0-rc.1.25451.107", 1)]
    [InlineData("11.0.0-rc.2.1", 0)]
    [InlineData("11.0.0-rc.10.1", 0)]
    [InlineData("11.0.0", 0)]
    public void Prerelease_runtimes_are_ordered_as_semantic_versions(string installed, int exitCode)
    {
        _dotnet.Runtimes = new HostResult(0, $"Microsoft.NETCore.App {installed} [/dotnet/shared/Microsoft.NETCore.App]\n");

        Assert.Equal(exitCode, Run(Assembly(RuntimeConfig("11.0.0-rc.2.1", "Minor"))).ExitCode);
    }

    [Fact]
    public void Sinew_packages_of_different_versions_fail_and_are_named()
    {
        var result = Run(Assembly(Net10, "Sinew/1.0.0", "Sinew.Abstractions/1.0.0", "Sinew.Messaging/1.1.0"));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("fail  Shop: Sinew packages of different versions: 1.0.0 (Sinew, Sinew.Abstractions), 1.1.0 (Sinew.Messaging)", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void What_the_build_did_not_write_is_skipped_and_said()
    {
        var library = Run(Assembly(null, "Sinew/1.0.0"));

        Assert.Equal(0, library.ExitCode);
        Assert.Contains("skip  Shop: no Shop.runtimeconfig.json", library.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_self_contained_target_brings_its_runtime()
    {
        var result = Run(Assembly("""{ "runtimeOptions": { "includedFrameworks": [ { "name": "Microsoft.NETCore.App", "version": "12.0.0" } ] } }""", "Sinew/1.0.0"));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("skip  Shop: self-contained", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_target_with_nothing_to_check_exits_2()
    {
        var result = Run(Assembly());

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Shop.deps.json", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_target_without_a_Sinew_package_exits_2_because_it_is_probably_the_wrong_one()
    {
        var result = Run(Assembly(Net10, "Npgsql/10.0.0"));

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("no Sinew package", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{ "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App" } } }""")]
    [InlineData("""{ "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "ten" } } }""")]
    public void A_runtimeconfig_that_cannot_be_read_exits_2_naming_it(string runtimeConfig)
    {
        var result = Run(Assembly(runtimeConfig));

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Shop.runtimeconfig.json", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_project_is_built_and_its_output_checked()
    {
        var assembly = Assembly(Net10, "Sinew/1.0.0");
        var project = _temp.File("Shop.csproj");
        File.WriteAllText(project, "<Project />");
        _dotnet.TargetPath = assembly;

        var result = Run(project);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(".NET SDK", result.Output, StringComparison.Ordinal);
        Assert.Contains("1 Sinew package, version 1.0.0", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_project_is_not_built_with_an_SDK_that_fails_the_check()
    {
        var project = _temp.File("Shop.csproj");
        File.WriteAllText(project, "<Project />");
        _dotnet.Sdk = new HostResult(0, "9.0.300\n");

        var result = Run(project);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains($"skip  {project}: not built", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(_dotnet.Calls, call => call.StartsWith("build", StringComparison.Ordinal));
    }

    [Fact]
    public void The_real_output_of_this_test_project_passes_the_package_check()
    {
        var result = Run(TestAssembly.Path);

        Assert.Contains("Sinew.Tool.Tests: 6 Sinew packages, all version", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Environment_needs_the_check_command()
    {
        var error = new StringWriter();

        Assert.Equal(2, await SinewCli.RunAsync(["environment"], TextWriter.Null, error, _dotnet));
        Assert.Contains("sinew environment check", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_dotnet_that_is_not_on_the_path_is_reported_as_an_error_of_the_tool()
    {
        var host = new ProcessDotNetHost("sinew-no-such-dotnet");

        var error = Assert.Throws<ToolException>(() => host.Run(["--version"]));

        Assert.Contains("sinew-no-such-dotnet", error.Message, StringComparison.Ordinal);
    }

    private sealed class ScriptedDotNet : IDotNetHost
    {
        public HostResult Sdk { get; set; } = new(0, "10.0.116\n");

        public HostResult Runtimes { get; set; } = new(0, EnvironmentCommandTests.Runtimes);

        public string TargetPath { get; set; } = string.Empty;

        public List<string> Calls { get; } = [];

        public HostResult Run(IReadOnlyList<string> arguments)
        {
            Calls.Add(string.Join(' ', arguments));
            return arguments[0] switch
            {
                "--version" => Sdk,
                "--list-runtimes" => Runtimes,
                "build" => new HostResult(0, string.Empty),
                "msbuild" => new HostResult(0, TargetPath + "\n"),
                _ => throw new InvalidOperationException($"Unexpected dotnet {arguments[0]}."),
            };
        }
    }
}
