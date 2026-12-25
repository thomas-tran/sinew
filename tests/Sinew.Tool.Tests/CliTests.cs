using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Sinew.Infrastructure;
using Sinew.Tool.Tests.Support;

namespace Sinew.Tool.Tests;

public class CliTests
{
    private sealed record CliResult(int ExitCode, string Output, string Error);

    private static CliResult Run(params string[] args)
    {
        var output = new StringWriter { NewLine = "\n" };
        var error = new StringWriter { NewLine = "\n" };
        var exitCode = SinewCli.RunAsync(args, output, error, new NoDotNetHost()).GetAwaiter().GetResult();
        return new CliResult(exitCode, output.ToString(), error.ToString());
    }

    private static string BaselineFile(TestAssembly.TempDirectory temp, Func<IReadOnlyList<RouteDescriptor>, IEnumerable<RouteDescriptor>>? change = null)
    {
        var routes = TestAssembly.Runtime().Routes;
        var path = temp.File("baseline.json");
        File.WriteAllText(path, RouteManifestJson.Write([.. change?.Invoke(routes) ?? routes]));
        return path;
    }

    private static RouteDescriptor With(
        RouteDescriptor route,
        string? policy = "<keep>",
        CallerKinds? callers = null,
        bool? authorizer = null,
        IReadOnlyList<string>? pipeline = null) =>
        new(
            route.Id,
            route.Kind,
            route.Access,
            policy == "<keep>" ? route.Policy : policy,
            callers ?? route.Callers,
            route.HasValidation,
            authorizer ?? route.HasResourceAuthorizer,
            pipeline ?? route.Pipeline);

    private static string IdOf<T>() => typeof(T).FullName!;

    [Fact]
    public void Manifest_writes_exactly_what_the_running_application_reports_to_the_out_file()
    {
        using var temp = new TestAssembly.TempDirectory();
        var file = temp.File("manifest.json");

        var result = Run("manifest", TestAssembly.Path, "--out", file);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(TestAssembly.Runtime().ToJson(), File.ReadAllText(file));
    }

    [Fact]
    public void Manifest_without_out_prints_the_json_to_standard_output()
    {
        var result = Run("manifest", TestAssembly.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(TestAssembly.Runtime().ToJson(), result.Output);
    }

    [Fact]
    public void Manifest_with_out_reports_the_route_count_and_path()
    {
        using var temp = new TestAssembly.TempDirectory();
        var file = temp.File("manifest.json");

        var result = Run("manifest", TestAssembly.Path, "--out", file);

        Assert.Contains($"Wrote {TestAssembly.Runtime().Routes.Count} routes to {file}", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_without_a_target_exits_2_with_usage()
    {
        var result = Run("manifest");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Usage: sinew manifest", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_check_when_the_baseline_matches_exits_0()
    {
        using var temp = new TestAssembly.TempDirectory();

        var result = Run("manifest", "check", TestAssembly.Path, "--baseline", BaselineFile(temp));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains($"matches the baseline ({TestAssembly.Runtime().Routes.Count} routes)", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_check_when_a_caller_kind_was_added_exits_1_and_shows_the_route_and_the_change()
    {
        using var temp = new TestAssembly.TempDirectory();
        var baseline = BaselineFile(temp, routes => routes.Select(r => r.Id == IdOf<GetOrderStatus>() ? With(r, callers: CallerKinds.User) : r));

        var result = Run("manifest", "check", TestAssembly.Path, "--baseline", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("WIDENING (1)", result.Output, StringComparison.Ordinal);
        Assert.Contains(IdOf<GetOrderStatus>(), result.Output, StringComparison.Ordinal);
        Assert.Contains("A2", result.Output, StringComparison.Ordinal);
        Assert.Contains("Device", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_check_when_a_protected_route_lost_its_policy_exits_1()
    {
        using var temp = new TestAssembly.TempDirectory();
        var baseline = BaselineFile(temp, routes => routes.Select(r => r.Id == IdOf<WatchStock>() ? With(r, policy: "Stock.Watch") : r));

        var result = Run("manifest", "check", TestAssembly.Path, "--baseline", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("A4", result.Output, StringComparison.Ordinal);
        Assert.Contains("Stock.Watch", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_check_when_access_was_narrowed_also_exits_1_so_the_baseline_is_updated_deliberately()
    {
        using var temp = new TestAssembly.TempDirectory();
        var baseline = BaselineFile(temp, routes => routes.Select(r => r.Id == IdOf<PlaceOrder>() ? With(r, callers: CallerKinds.All) : r));

        var result = Run("manifest", "check", TestAssembly.Path, "--baseline", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("NARROWING (1)", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_check_when_only_the_pipeline_differs_exits_1_by_default_so_the_baseline_never_goes_stale()
    {
        using var temp = new TestAssembly.TempDirectory();
        var baseline = BaselineFile(temp, routes => routes.Select(r => r.Id == IdOf<ShipOrder>() ? With(r, pipeline: ["Telemetry", "Handler:Old.Handler"]) : r));

        var result = Run("manifest", "check", TestAssembly.Path, "--baseline", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("CHANGED (1)", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_check_with_fail_on_widening_and_narrowing_exits_0_for_a_pipeline_only_difference_and_lists_it_as_changed()
    {
        using var temp = new TestAssembly.TempDirectory();
        var baseline = BaselineFile(temp, routes => routes.Select(r => r.Id == IdOf<ShipOrder>() ? With(r, pipeline: ["Telemetry", "Handler:Old.Handler"]) : r));

        var result = Run("manifest", "check", TestAssembly.Path, "--baseline", baseline, "--fail-on", "widening,narrowing");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("CHANGED (1)", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_of_a_host_without_routes_writes_the_routes_of_the_modules_it_references()
    {
        using var temp = new TestAssembly.TempDirectory();
        var module = Path.GetFileNameWithoutExtension(TestAssembly.Path);
        File.Copy(TestAssembly.Path, temp.File(module + ".dll"));
        var host = HostAssembly.Write(temp.DirectoryPath, "Shop.Host", module);

        var result = Run("manifest", host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(TestAssembly.Runtime().ToJson(), result.Output);
        Assert.Contains($"Routes read from {module} ({TestAssembly.Runtime().Routes.Count}).", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_check_with_fail_on_any_exits_1_for_a_pipeline_only_difference()
    {
        using var temp = new TestAssembly.TempDirectory();
        var baseline = BaselineFile(temp, routes => routes.Select(r => r.Id == IdOf<ShipOrder>() ? With(r, pipeline: ["Telemetry", "Handler:Old.Handler"]) : r));

        var result = Run("manifest", "check", TestAssembly.Path, "--baseline", baseline, "--fail-on", "any");

        Assert.Equal(1, result.ExitCode);
    }

    [Fact]
    public void Manifest_check_with_fail_on_widening_exits_0_when_access_was_only_narrowed()
    {
        using var temp = new TestAssembly.TempDirectory();
        var baseline = BaselineFile(temp, routes => routes.Select(r => r.Id == IdOf<PlaceOrder>() ? With(r, callers: CallerKinds.All) : r));

        var result = Run("manifest", "check", TestAssembly.Path, "--baseline", baseline, "--fail-on", "widening");

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public void Manifest_check_when_a_route_is_missing_from_the_baseline_exits_1_naming_it()
    {
        using var temp = new TestAssembly.TempDirectory();
        var baseline = BaselineFile(temp, routes => routes.Where(r => r.Id != IdOf<GetOrderStatus>()));

        var result = Run("manifest", "check", TestAssembly.Path, "--baseline", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("A1", result.Output, StringComparison.Ordinal);
        Assert.Contains(IdOf<GetOrderStatus>(), result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_check_when_the_result_is_a_failure_tells_how_to_accept_the_change()
    {
        using var temp = new TestAssembly.TempDirectory();
        var baseline = BaselineFile(temp, routes => routes.Where(r => r.Id != IdOf<GetOrderStatus>()));

        var result = Run("manifest", "check", TestAssembly.Path, "--baseline", baseline);

        Assert.Contains("sinew manifest", result.Output, StringComparison.Ordinal);
        Assert.Contains("--out", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_check_without_baseline_exits_2_with_usage()
    {
        var result = Run("manifest", "check", TestAssembly.Path);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--baseline", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_check_when_the_baseline_file_does_not_exist_exits_2_naming_it()
    {
        var missing = Path.Combine(Path.GetTempPath(), "no-baseline-" + Guid.NewGuid().ToString("N") + ".json");

        var result = Run("manifest", "check", TestAssembly.Path, "--baseline", missing);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(missing, result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_check_when_the_baseline_is_not_a_manifest_exits_2()
    {
        using var temp = new TestAssembly.TempDirectory();
        var baseline = temp.File("baseline.json");
        File.WriteAllText(baseline, "{ \"hello\": 1 }");

        var result = Run("manifest", "check", TestAssembly.Path, "--baseline", baseline);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("baseline", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Manifest_check_with_an_unknown_fail_on_class_exits_2_listing_the_valid_ones()
    {
        using var temp = new TestAssembly.TempDirectory();

        var result = Run("manifest", "check", TestAssembly.Path, "--baseline", BaselineFile(temp), "--fail-on", "everything");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("widening", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",")]
    [InlineData(" , ")]
    public void Manifest_check_with_an_empty_fail_on_exits_2_instead_of_passing_every_difference(string failOn)
    {
        using var temp = new TestAssembly.TempDirectory();
        var baseline = BaselineFile(temp, routes => routes.Skip(1));

        var result = Run("manifest", "check", TestAssembly.Path, "--baseline", baseline, "--fail-on", failOn);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--fail-on", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_check_when_the_baseline_repeats_a_route_id_exits_2_naming_it()
    {
        using var temp = new TestAssembly.TempDirectory();
        var baseline = BaselineFile(temp, routes => routes.Concat(routes.Take(1)));

        var result = Run("manifest", "check", TestAssembly.Path, "--baseline", baseline);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(TestAssembly.Runtime().Routes[0].Id, result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_with_an_out_path_that_cannot_be_written_exits_2_with_a_message()
    {
        using var temp = new TestAssembly.TempDirectory();
        var file = Path.Combine(temp.DirectoryPath, "missing-folder", "manifest.json");

        var result = Run("manifest", TestAssembly.Path, "--out", file);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("error:", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Manifest_check_when_the_baseline_path_is_a_folder_exits_2_with_a_message()
    {
        using var temp = new TestAssembly.TempDirectory();

        var result = Run("manifest", "check", TestAssembly.Path, "--baseline", temp.DirectoryPath);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("error:", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Explain_prints_every_stage_of_the_route_in_order_with_what_it_does()
    {
        var result = Run("explain", IdOf<ShipOrder>(), TestAssembly.Path);

        Assert.Equal(0, result.ExitCode);
        var lines = result.Output.Split('\n');
        int Line(string text) => Array.FindIndex(lines, l => l.Contains(text, StringComparison.Ordinal));
        Assert.Contains($"{IdOf<ShipOrder>()} (command)", result.Output, StringComparison.Ordinal);
        Assert.True(Line(". Admission") < Line(". Access"));
        Assert.True(Line(". Access") < Line(". Behavior"));
        Assert.True(Line(". Behavior") < Line(". Before"));
        Assert.True(Line(". Before") < Line(". Handler"));
        Assert.True(Line(". Handler") < Line(". Finally"));
        Assert.Contains(IdOf<Timing<ShipOrder, string>>().Split('`')[0], result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Explain_prints_the_access_of_a_protected_route()
    {
        var result = Run("explain", IdOf<PlaceOrder>(), TestAssembly.Path);

        Assert.Contains("protected", result.Output, StringComparison.Ordinal);
        Assert.Contains("Orders.Place", result.Output, StringComparison.Ordinal);
        Assert.Contains("Service, User", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Explain_reads_a_committed_manifest_when_given_manifest_instead_of_an_assembly()
    {
        using var temp = new TestAssembly.TempDirectory();
        var manifest = BaselineFile(temp);

        var result = Run("explain", IdOf<PlaceOrder>(), "--manifest", manifest);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Validator", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Text_from_a_manifest_is_printed_without_control_characters()
    {
        using var temp = new TestAssembly.TempDirectory();
        var manifest = temp.File("routes.json");
        Run("manifest", TestAssembly.Path, "--out", manifest);
        var policy = TestAssembly.Runtime().Routes.First(r => r.Id == IdOf<PlaceOrder>()).Policy!;
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace(policy, "Orders\\u001b[2J\\u202E", StringComparison.Ordinal));

        var explained = Run("explain", IdOf<PlaceOrder>(), "--manifest", manifest);
        var compared = Run("manifest", "check", TestAssembly.Path, "--baseline", manifest);

        Assert.Contains("Orders?[2J?", explained.Output, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', explained.Output + compared.Output + compared.Error);
    }

    [Fact]
    public void Explain_lists_the_handlers_of_an_event()
    {
        var result = Run("explain", IdOf<OrderPlaced>(), TestAssembly.Path);

        Assert.Contains(IdOf<ReserveStock>(), result.Output, StringComparison.Ordinal);
        Assert.Contains(IdOf<SendConfirmation>(), result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Explain_when_the_message_is_unknown_exits_2_and_suggests_routes_that_contain_the_text()
    {
        var result = Run("explain", "PlaceOrde", TestAssembly.Path);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("No route 'PlaceOrde'", result.Error, StringComparison.Ordinal);
        Assert.Contains(IdOf<PlaceOrder>(), result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Explain_without_a_message_exits_2_with_usage()
    {
        var result = Run("explain");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Usage: sinew explain", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void No_arguments_prints_usage_and_exits_2()
    {
        var result = Run();

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Usage: sinew", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Help_prints_usage_to_standard_output_and_exits_0()
    {
        var result = Run("--help");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("sinew manifest check", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Help_warns_that_a_project_target_runs_the_projects_build_code()
    {
        var result = Run("--help");

        Assert.Contains("runs the project's own build code", result.Output, StringComparison.Ordinal);
        Assert.Contains("only for projects you trust", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_project_target_prints_the_build_notice_to_standard_error_and_keeps_standard_output_clean()
    {
        using var temp = new TestAssembly.TempDirectory();
        var project = temp.File("Shop.csproj");
        File.WriteAllText(project, "<Project />");
        var output = new StringWriter { NewLine = "\n" };
        var error = new StringWriter { NewLine = "\n" };

        var exitCode = await SinewCli.RunAsync(["manifest", project], output, error, new BuiltAssemblyHost());

        Assert.Equal(0, exitCode);
        Assert.Contains("runs the project's build code", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("build code", output.ToString(), StringComparison.Ordinal);
        Assert.StartsWith("{", output.ToString().TrimStart(), StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_command_exits_2_naming_it()
    {
        var result = Run("frobnicate");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("frobnicate", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_option_exits_2_naming_it()
    {
        var result = Run("manifest", TestAssembly.Path, "--colour", "red");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--colour", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_usage_error_keeps_its_lines()
    {
        var result = Run("frobnicate");

        Assert.DoesNotContain("??", result.Error, StringComparison.Ordinal);
        Assert.StartsWith("error: Unknown command 'frobnicate'.", result.Error.ReplaceLineEndings("\n").Split('\n')[0], StringComparison.Ordinal);
        Assert.True(result.Error.ReplaceLineEndings("\n").Split('\n').Length > 5);
    }

    [Fact]
    public void An_option_without_its_value_exits_2_naming_the_option()
    {
        var result = Run("manifest", TestAssembly.Path, "--out");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--out", result.Error, StringComparison.Ordinal);
    }

    private sealed class BuiltAssemblyHost : IDotNetHost
    {
        public HostResult Run(IReadOnlyList<string> arguments) => new(0, TestAssembly.Path + Environment.NewLine);
    }
}
