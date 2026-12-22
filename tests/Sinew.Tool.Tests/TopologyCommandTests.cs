using System;
using System.IO;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;
using Sinew.Tool.Tests.Support;
using Sinew.Transport.InMemory;

namespace Sinew.Tool.Tests;

/// <summary><c>sinew topology</c> against the file a real application writes, so the two halves are checked together.</summary>
public sealed class TopologyCommandTests : IDisposable
{
    private readonly TestAssembly.TempDirectory _temp = new();

    private sealed record CliResult(int ExitCode, string Output, string Error);

    public void Dispose() => _temp.Dispose();

    private static CliResult Run(params string[] args)
    {
        var output = new StringWriter { NewLine = "\n" };
        var error = new StringWriter { NewLine = "\n" };
        var exitCode = SinewCli.RunAsync(args, output, error, new NoDotNetHost()).GetAwaiter().GetResult();
        return new CliResult(exitCode, output.ToString(), error.ToString());
    }

    private string TopologyFile(string name, Action<SinewMessagingBuilder>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSinew().AddTestsModule();
        services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore().UseInMemoryTransport().UseHost();
            messaging.AddContract(TopologyContracts.Default.StockReserved, destination: "stock", orderingKey: e => e.Sku);
            messaging.Subscribe("stock", "projection");
            configure?.Invoke(messaging);
        });
        var provider = services.BuildServiceProvider();
        var path = _temp.File(name);
        File.WriteAllText(path, provider.GetRequiredService<MessagingTopology>().ToJson());
        provider.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return path;
    }

    [Fact]
    public void Topology_shows_what_is_sent_and_received_and_which_identity_needs_which_right()
    {
        var result = Run("topology", TopologyFile("topology.json"));

        Assert.Equal(string.Empty, result.Error);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            """
            Transport: memory (ordering: singleActiveConsumer)

            Sends (1)
            DESTINATION  CONTRACT             VERSION  ORDERING KEY  ENCRYPTED  THROUGH
            stock        shop.stock-reserved  1        yes           no         outbox

            Subscriptions (1)
            CONSUMER    SOURCE  MODE       ORDERED
            projection  stock   competing  no

            Rights (2), without the right to create or inspect entities
            IDENTITY             RIGHT    KIND         ENTITY
            consumer:projection  receive  destination  stock
            relay                send     destination  stock

            """.ReplaceLineEndings("\n"),
            result.Output);
    }

    [Fact]
    public void Topology_replaces_control_characters_from_the_file()
    {
        var path = _temp.File("hostile.json");
        File.WriteAllText(path, """
            { "topologyVersion": 1, "transport": { "name": "bus\u001b[31m", "ordering": "none" }, "sends": [], "subscriptions": [], "access": [] }
            """);

        var result = Run("topology", path);

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain('\u001b', result.Output);
        Assert.Contains("bus?[31m", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Topology_check_passes_when_nothing_changed()
    {
        var result = Run("topology", "check", TopologyFile("now.json"), "--baseline", TopologyFile("baseline.json"));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("matches the baseline", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Topology_check_fails_and_names_every_entry_that_was_added_or_removed()
    {
        var baseline = TopologyFile("baseline.json");
        var now = TopologyFile("now.json", messaging =>
        {
            messaging.AddContract(TopologyContracts.Default.StockCounted, destination: "counts");
            messaging.Subscribe("counts", "reporting", o => o.OrderedByKey = true);
        });

        var added = Run("topology", "check", now, "--baseline", baseline);
        var removed = Run("topology", "check", baseline, "--baseline", now);

        Assert.Equal(1, added.ExitCode);
        Assert.Contains("+ right: consumer:reporting receive destination counts\n", added.Output, StringComparison.Ordinal);
        Assert.Contains("+ right: relay send destination counts\n", added.Output, StringComparison.Ordinal);
        Assert.Contains("+ send: counts shop.stock-counted version 1, through outbox\n", added.Output, StringComparison.Ordinal);
        Assert.Contains("+ subscription: reporting reads counts, competing, ordered\n", added.Output, StringComparison.Ordinal);
        Assert.Contains("4 differences", added.Output, StringComparison.Ordinal);
        Assert.Equal(1, removed.ExitCode);
        Assert.Contains("- right: consumer:reporting receive destination counts\n", removed.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Topology_check_reports_another_transport()
    {
        var baseline = _temp.File("baseline.json");
        File.WriteAllText(baseline, File.ReadAllText(TopologyFile("now.json")).Replace("\"name\": \"memory\"", "\"name\": \"service-bus\"", StringComparison.Ordinal));

        var result = Run("topology", "check", TopologyFile("now.json"), "--baseline", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("- transport: service-bus", result.Output, StringComparison.Ordinal);
        Assert.Contains("+ transport: memory", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Topology_check_reports_names_that_differ_only_in_a_control_character()
    {
        const string template = """
            { "topologyVersion": 1, "transport": { "name": "bus", "ordering": "none" }, "sends": [], "subscriptions": [],
              "access": [ { "identity": "relay", "right": "send", "kind": "queue", "entity": "ENTITY" } ] }
            """;
        var baseline = _temp.File("baseline.json");
        var now = _temp.File("now.json");
        File.WriteAllText(baseline, template.Replace("ENTITY", "orders?", StringComparison.Ordinal));
        File.WriteAllText(now, template.Replace("ENTITY", "orders\\u0007", StringComparison.Ordinal));

        var result = Run("topology", "check", now, "--baseline", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.DoesNotContain('\u0007', result.Output);
    }

    [Fact]
    public void Topology_of_an_assembly_exits_2_and_says_why_an_assembly_has_none()
    {
        var result = Run("topology", TestAssembly.Path);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("MessagingTopology", result.Error, StringComparison.Ordinal);
        Assert.Contains("run time", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing.json", "missing.json")]
    [InlineData("broken.json", "broken.json")]
    public void Topology_of_a_file_that_cannot_be_read_exits_2(string name, string expected)
    {
        File.WriteAllText(_temp.File("broken.json"), "{}");

        var result = Run("topology", _temp.File(name));

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(expected, result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Topology_needs_one_file_and_check_needs_a_baseline()
    {
        var file = TopologyFile("topology.json");

        Assert.Equal(2, Run("topology").ExitCode);
        Assert.Equal(2, Run("topology", file, file).ExitCode);
        Assert.Contains("--baseline", Run("topology", "check", file).Error, StringComparison.Ordinal);
        Assert.Equal(2, Run("topology", file, "--url", "https://example.com").ExitCode);
    }
}

[Message("shop.stock-reserved", Version = 1)]
public sealed record StockReserved(string Sku) : IIntegrationEvent;

[Message("shop.stock-counted", Version = 1)]
public sealed record StockCounted(int Count) : IIntegrationEvent;

[JsonSerializable(typeof(StockReserved))]
[JsonSerializable(typeof(StockCounted))]
internal sealed partial class TopologyContracts : JsonSerializerContext;
