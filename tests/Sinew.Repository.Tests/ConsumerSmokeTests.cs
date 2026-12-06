using System.Diagnostics;
using System.Xml.Linq;

namespace Sinew.Repository.Tests;

// Builds and runs a program that references the packed packages (not the projects), the way a consumer does. The repository's
// own samples and tests use project references, so only this test proves the packaged generator, analyzers and build props work.
public class ConsumerSmokeTests
{
    public static TheoryData<string> Frameworks() => ["net10.0", "net11.0"];

    [Theory]
    [MemberData(nameof(Frameworks))]
    public async Task Program_built_from_the_packed_packages_dispatches_and_resolves_messaging(string framework)
    {
        if (PackedPackages.Directory is not { } feed)
        {
            Assert.Skip($"Set {PackedPackages.DirectoryVariable} to a folder of packages from 'dotnet pack' to run the package tests.");
            return;
        }

        if (framework == "net11.0" && !await HasSdkAsync("11."))
        {
            Assert.Skip("The .NET 11 SDK is not installed, so net11.0 cannot be built.");
            return;
        }

        var version = PackedPackages.Open(PackedPackages.PackageFiles(feed, ".nupkg").First(f => Path.GetFileName(f).StartsWith("Sinew.Abstractions.", StringComparison.Ordinal))).Metadata("version")!;
        var work = Path.Combine(Path.GetTempPath(), "sinew-consumer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "nuget.config"), NuGetConfig(feed));
            File.WriteAllText(Path.Combine(work, "ConsumerSmoke.csproj"), Project(framework, version));
            File.WriteAllText(Path.Combine(work, "Program.cs"), Source);

            // A private package cache, so a package of the same version from an earlier run cannot stand in for the one just packed.
            var cache = Path.Combine(work, ".packages");
            var run = await DotnetAsync(work, cache, "run", "-c", "Release", "--nologo");

            Assert.True(run.ExitCode == 0, $"dotnet run failed for {framework} with exit code {run.ExitCode}.{Environment.NewLine}{run.Output}");
            Assert.Contains("dispatched pong:Sinew", run.Output, StringComparison.Ordinal);
            Assert.Contains("messaging resolved", run.Output, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static string NuGetConfig(string feed) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <configuration>
          <packageSources>
            <clear />
            <add key="packed" value="{feed}" />
            <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
          </packageSources>
          <packageSourceMapping>
            <clear />
            <packageSource key="packed">
              <package pattern="Sinew" />
              <package pattern="Sinew.*" />
            </packageSource>
            <packageSource key="nuget.org">
              <package pattern="*" />
            </packageSource>
          </packageSourceMapping>
        </configuration>
        """;

    private static string Project(string framework, string version) => $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>{framework}</TargetFramework>
            <Nullable>enable</Nullable>
            <ImplicitUsings>disable</ImplicitUsings>
            <InvariantGlobalization>true</InvariantGlobalization>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="Sinew" Version="{version}" />
            <PackageReference Include="Sinew.Messaging" Version="{version}" />
            <PackageReference Include="Sinew.Transport.InMemory" Version="{version}" />
            <PackageReference Include="Microsoft.Extensions.DependencyInjection" Version="{ExtensionsVersion(framework)}" />
          </ItemGroup>
        </Project>
        """;

    private const string Source = """
        using System;
        using System.Text.Json.Serialization;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.Extensions.DependencyInjection;
        using Sinew;
        using Sinew.Messaging;
        using Sinew.Transport.InMemory;

        var services = new ServiceCollection()
            .AddSinew()
            .AddConsumerSmokeModule()
            .AddSinewMessaging(messaging =>
            {
                messaging.UseInMemoryStore();
                messaging.UseInMemoryTransport();
                messaging.AddContract(SmokeJson.Default.Pinged, destination: "pings");
            });

        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using (var scope = provider.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("consumer-smoke"));
            var reply = await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new Ping("Sinew"));
            Console.WriteLine("dispatched " + reply);
        }

        _ = provider.GetRequiredService<MessageStager>();
        _ = provider.GetRequiredService<OutboxRelay>();
        Console.WriteLine("messaging resolved");

        [Access(Callers = CallerKinds.System)]
        public sealed record Ping(string Text) : ICommand<string>;

        public sealed class PingHandler : ICommandHandler<Ping, string>
        {
            public ValueTask<string> HandleAsync(Ping command, CancellationToken ct) => new("pong:" + command.Text);
        }

        [Message("smoke.pinged", Version = 1)]
        public sealed record Pinged(string Text);

        [JsonSerializable(typeof(Pinged))]
        internal sealed partial class SmokeJson : JsonSerializerContext
        {
        }
        """;

    private static string ExtensionsVersion(string framework)
    {
        var props = XDocument.Load(RepositoryRoot.Combine("Directory.Packages.props"));
        var versions = props.Descendants("MsExtVersion").ToList();
        var element = framework == "net11.0"
            ? versions.Single(e => e.Attribute("Condition") is not null)
            : versions.Single(e => e.Attribute("Condition") is null);
        return element.Value.Trim();
    }

    private static async Task<bool> HasSdkAsync(string prefix)
    {
        var result = await DotnetAsync(Path.GetTempPath(), null, "--list-sdks");
        return result.Output.Split('\n').Any(line => line.TrimStart().StartsWith(prefix, StringComparison.Ordinal));
    }

    private static async Task<(int ExitCode, string Output)> DotnetAsync(string workingDirectory, string? packageCache, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        if (packageCache is not null)
        {
            start.Environment["NUGET_PACKAGES"] = packageCache;
        }

        // The repository's own build switches must not leak into a program that is not part of it.
        foreach (var name in new[] { "GITHUB_ACTIONS", "ContinuousIntegrationBuild", "RestoreLockedMode" })
        {
            start.Environment.Remove(name);
        }

        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await output + await error);
    }
}
