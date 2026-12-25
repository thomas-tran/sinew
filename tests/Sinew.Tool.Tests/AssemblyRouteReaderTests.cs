using System;
using System.IO;
using System.Linq;
using Sinew.Tool.Tests.Support;

namespace Sinew.Tool.Tests;

public class AssemblyRouteReaderTests
{
    [Fact]
    public void Read_returns_the_routes_the_running_application_reports_for_the_same_assembly()
    {
        var read = AssemblyRouteReader.Read(TestAssembly.Path);

        var runtime = TestAssembly.Runtime().Routes;
        Assert.Equal(TestAssembly.Summarize(runtime), TestAssembly.Summarize(read.OrderBy(r => r.Id, StringComparer.Ordinal)));
    }

    [Fact]
    public void Read_does_not_load_the_assembly_into_the_process()
    {
        using var temp = new TestAssembly.TempDirectory();
        var copy = temp.File("Copied.Shop.dll");
        File.Copy(TestAssembly.Path, copy);

        AssemblyRouteReader.Read(copy);

        Assert.DoesNotContain(
            AppDomain.CurrentDomain.GetAssemblies(),
            assembly => !assembly.IsDynamic && string.Equals(assembly.Location, copy, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Read_when_the_file_does_not_exist_throws_naming_the_path()
    {
        var missing = Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid().ToString("N") + ".dll");

        var ex = Assert.Throws<ToolException>(() => AssemblyRouteReader.Read(missing));

        Assert.Contains(missing, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_when_the_file_is_not_a_managed_assembly_throws_saying_so()
    {
        using var temp = new TestAssembly.TempDirectory();
        var notAssembly = temp.File("text.dll");
        File.WriteAllText(notAssembly, "not an assembly");

        var ex = Assert.Throws<ToolException>(() => AssemblyRouteReader.Read(notAssembly));

        Assert.Contains("managed assembly", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_when_a_route_attribute_has_an_argument_of_the_wrong_type_throws_saying_the_build_does_not_match()
    {
        using var temp = new TestAssembly.TempDirectory();
        var assembly = HostAssembly.WriteWithMalformedRouteAttribute(temp.DirectoryPath, "Malformed.Module");

        var ex = Assert.Throws<ToolException>(() => AssemblyRouteReader.Read(assembly));

        Assert.Contains("different version of Sinew", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_includes_the_routes_of_a_module_assembly_the_target_references_in_its_folder()
    {
        using var temp = new TestAssembly.TempDirectory();
        var module = CopyTestAssemblyInto(temp);
        var host = HostAssembly.Write(temp.DirectoryPath, "Shop.Host", module);

        var read = AssemblyRouteReader.ReadByAssembly([host]);

        var routes = Assert.Single(read, entry => entry.Key == module).Value;
        Assert.Equal(TestAssembly.Summarize(TestAssembly.Runtime().Routes), TestAssembly.Summarize(routes.OrderBy(r => r.Id, StringComparer.Ordinal)));
    }

    [Fact]
    public void Read_does_not_include_an_assembly_in_the_folder_that_the_target_does_not_reference()
    {
        using var temp = new TestAssembly.TempDirectory();
        CopyTestAssemblyInto(temp);
        var host = HostAssembly.Write(temp.DirectoryPath, "Shop.Host", "Shop.Unrelated");

        var ex = Assert.Throws<ToolException>(() => AssemblyRouteReader.ReadByAssembly([host]));

        Assert.Contains("no Sinew routes", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_when_a_module_is_also_given_as_a_target_reads_it_once()
    {
        using var temp = new TestAssembly.TempDirectory();
        var module = CopyTestAssemblyInto(temp);
        var host = HostAssembly.Write(temp.DirectoryPath, "Shop.Host", module);

        var read = AssemblyRouteReader.ReadByAssembly([host, temp.File(module + ".dll"), TestAssembly.Path]);

        Assert.Equal([module], read.Keys);
    }

    [Fact]
    public void Read_when_two_targets_hold_different_builds_with_one_assembly_name_throws_naming_both_files()
    {
        using var first = new TestAssembly.TempDirectory();
        using var second = new TestAssembly.TempDirectory();
        var module = CopyTestAssemblyInto(first);
        CopyTestAssemblyInto(second);
        var hostA = HostAssembly.Write(first.DirectoryPath, "Shop.Host", module);
        var hostB = HostAssembly.Write(second.DirectoryPath, "Shop.Host", module);

        var ex = Assert.Throws<ToolException>(() => AssemblyRouteReader.ReadByAssembly([hostA, hostB]));

        Assert.Contains("Two different builds of assembly 'Shop.Host'", ex.Message, StringComparison.Ordinal);
        Assert.Contains(Path.GetFullPath(hostA), ex.Message, StringComparison.Ordinal);
        Assert.Contains(Path.GetFullPath(hostB), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_when_the_assembly_has_no_sinew_routes_throws_with_the_likely_cause()
    {
        var sinewItself = typeof(IRouteManifest).Assembly.Location;

        var ex = Assert.Throws<ToolException>(() => AssemblyRouteReader.Read(sinewItself));

        Assert.Contains("no Sinew routes", ex.Message, StringComparison.Ordinal);
        Assert.Contains("built with the Sinew source generator", ex.Message, StringComparison.Ordinal);
    }

    // The copy keeps the test assembly's name, which is what a reference names.
    private static string CopyTestAssemblyInto(TestAssembly.TempDirectory temp)
    {
        var name = Path.GetFileNameWithoutExtension(TestAssembly.Path);
        File.Copy(TestAssembly.Path, temp.File(name + ".dll"));
        return name;
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("..\\outside")]
    [InlineData("C:outside")]
    [InlineData("//server/share/outside")]
    public void A_reference_name_that_is_a_path_is_not_followed_out_of_the_folder(string reference)
    {
        using var temp = new TestAssembly.TempDirectory();
        var app = Directory.CreateDirectory(Path.Combine(temp.DirectoryPath, "app")).FullName;
        File.WriteAllText(Path.Combine(temp.DirectoryPath, "outside.dll"), "not an assembly");
        var target = HostAssembly.Write(app, "Host", reference);

        var ex = Assert.Throws<ToolException>(() => AssemblyRouteReader.Read(target));

        Assert.Contains("have no Sinew routes", ex.Message, StringComparison.Ordinal);
    }
}
