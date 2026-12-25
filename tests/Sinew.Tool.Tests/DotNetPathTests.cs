using System;
using System.Collections.Generic;
using System.IO;

namespace Sinew.Tool.Tests;

/// <summary>The tool runs in folders it does not trust (a cloned repository), so it never lets the current folder decide which dotnet runs.</summary>
public class DotNetPathTests
{
    private static readonly string FileName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\" : "/";

    private static string Folder(string name) => Path.Combine(Root, name);

    private static string? Find(Dictionary<string, string> variables, params string[] files) =>
        DotNetPath.Find(name => variables.GetValueOrDefault(name), path => Array.IndexOf(files, path) >= 0);

    [Fact]
    public void The_host_that_started_the_tool_comes_first_then_the_configured_root_then_the_path()
    {
        var host = Path.Combine(Folder("host"), FileName);
        var root = Path.Combine(Folder("root"), FileName);
        var path = Path.Combine(Folder("path"), FileName);
        var variables = new Dictionary<string, string> { ["DOTNET_HOST_PATH"] = host, ["DOTNET_ROOT"] = Folder("root"), ["PATH"] = Folder("path") };

        Assert.Equal(host, Find(variables, host, root, path));
        Assert.Equal(root, Find(variables, root, path));
        Assert.Equal(path, Find(variables, path));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("")]
    [InlineData("tools")]
    public void A_relative_entry_never_selects_a_program(string entry)
    {
        var variables = new Dictionary<string, string> { ["DOTNET_HOST_PATH"] = Path.Combine(entry, FileName), ["DOTNET_ROOT"] = entry, ["PATH"] = entry };

        Assert.Null(Find(variables, Path.Combine(entry, FileName), FileName));
    }

    [Fact]
    public void A_quoted_path_entry_is_read_without_its_quotes()
    {
        var path = Path.Combine(Folder("dir with space"), FileName);

        Assert.Equal(path, Find(new() { ["PATH"] = "\"" + Folder("dir with space") + "\"" }, path));
    }

    [Fact]
    public void The_real_environment_has_a_dotnet_with_a_full_path() =>
        Assert.True(Path.IsPathFullyQualified(DotNetPath.Find(Environment.GetEnvironmentVariable, File.Exists)!));
}
