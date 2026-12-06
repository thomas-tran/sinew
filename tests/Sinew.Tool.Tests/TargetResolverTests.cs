using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Sinew.Tool.Tests.Support;

namespace Sinew.Tool.Tests;

public class TargetResolverTests
{
    [Fact]
    public void ResolveAssembly_when_the_target_is_a_dll_returns_it_without_running_dotnet()
    {
        var host = new FakeHost();

        var path = new TargetResolver(host).ResolveAssembly(TestAssembly.Path, "Release", framework: null);

        Assert.Equal(TestAssembly.Path, path);
        Assert.Empty(host.Calls);
    }

    [Fact]
    public void ResolveAssembly_when_the_target_is_a_project_builds_it_then_asks_msbuild_for_the_output_path()
    {
        using var temp = new TestAssembly.TempDirectory();
        var project = temp.File("Shop.csproj");
        File.WriteAllText(project, "<Project />");
        var output = temp.File("Shop.dll");
        File.WriteAllText(output, string.Empty);
        var host = new FakeHost { Output = output + Environment.NewLine };

        var path = new TargetResolver(host).ResolveAssembly(project, "Debug", framework: "net10.0");

        Assert.Equal(output, path);
        Assert.Equal(
            [
                $"build {project} --configuration Debug --framework net10.0 --nologo --verbosity quiet",
                $"msbuild {project} -getProperty:TargetPath -p:Configuration=Debug -p:TargetFramework=net10.0 -nologo",
            ],
            host.Calls);
    }

    [Fact]
    public void ResolveAssembly_when_the_target_is_a_directory_with_one_project_uses_that_project()
    {
        using var temp = new TestAssembly.TempDirectory();
        var project = temp.File("Shop.csproj");
        File.WriteAllText(project, "<Project />");
        var output = temp.File("Shop.dll");
        File.WriteAllText(output, string.Empty);
        var host = new FakeHost { Output = output + Environment.NewLine };

        new TargetResolver(host).ResolveAssembly(temp.DirectoryPath, "Release", framework: null);

        Assert.StartsWith($"build {project} ", host.Calls[0], StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveAssembly_when_the_directory_has_two_projects_throws_listing_them()
    {
        using var temp = new TestAssembly.TempDirectory();
        File.WriteAllText(temp.File("A.csproj"), "<Project />");
        File.WriteAllText(temp.File("B.csproj"), "<Project />");

        var ex = Assert.Throws<ToolException>(() => new TargetResolver(new FakeHost()).ResolveAssembly(temp.DirectoryPath, "Release", null));

        Assert.Contains("A.csproj", ex.Message, StringComparison.Ordinal);
        Assert.Contains("B.csproj", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveAssembly_when_the_directory_has_no_project_throws_naming_the_directory()
    {
        using var temp = new TestAssembly.TempDirectory();

        var ex = Assert.Throws<ToolException>(() => new TargetResolver(new FakeHost()).ResolveAssembly(temp.DirectoryPath, "Release", null));

        Assert.Contains(temp.DirectoryPath, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveAssembly_when_the_target_does_not_exist_throws_naming_it()
    {
        var missing = Path.Combine(Path.GetTempPath(), "missing-" + Guid.NewGuid().ToString("N"));

        var ex = Assert.Throws<ToolException>(() => new TargetResolver(new FakeHost()).ResolveAssembly(missing, "Release", null));

        Assert.Contains(missing, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveAssembly_when_the_build_fails_throws_with_the_build_output()
    {
        using var temp = new TestAssembly.TempDirectory();
        var project = temp.File("Shop.csproj");
        File.WriteAllText(project, "<Project />");
        var host = new FakeHost { ExitCode = 1, Output = "error CS1002: ; expected" };

        var ex = Assert.Throws<ToolException>(() => new TargetResolver(host).ResolveAssembly(project, "Release", null));

        Assert.Contains("error CS1002", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveAssembly_when_the_project_targets_several_frameworks_and_none_is_given_asks_for_one()
    {
        using var temp = new TestAssembly.TempDirectory();
        var project = temp.File("Shop.csproj");
        File.WriteAllText(project, "<Project />");
        var host = new FakeHost { Output = Environment.NewLine };

        var ex = Assert.Throws<ToolException>(() => new TargetResolver(host).ResolveAssembly(project, "Release", null));

        Assert.Contains("--framework", ex.Message, StringComparison.Ordinal);
    }

    private sealed class FakeHost : IDotNetHost
    {
        public int ExitCode { get; init; }

        public string Output { get; init; } = string.Empty;

        public List<string> Calls { get; } = [];

        public HostResult Run(IReadOnlyList<string> arguments)
        {
            Calls.Add(string.Join(' ', arguments));
            return new HostResult(ExitCode, Output);
        }
    }
}
