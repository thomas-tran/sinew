using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Infrastructure;

namespace Sinew.Tool.Tests.Support;

/// <summary>The assembly that holds the test routes, and what the container says about them.</summary>
internal static class TestAssembly
{
    /// <summary>This assembly: it holds the generated routes of <c>Shop.cs</c>.</summary>
    public static string Path { get; } = typeof(PlaceOrder).Assembly.Location;

    /// <summary>What the running application would report for the same routes, which is what the tool must match.</summary>
    public static IRouteManifest Runtime()
    {
        using var provider = new ServiceCollection().AddSinew().AddTestsModule().BuildServiceProvider();
        return provider.GetRequiredService<IRouteManifest>();
    }

    public static string Summarize(RouteDescriptor route) =>
        $"{route.Id}|{route.Kind}|{route.Access}|{route.Policy}|{(int)route.Callers}|{route.HasValidation}|{route.HasResourceAuthorizer}|{string.Join(',', route.Pipeline)}";

    public static string[] Summarize(System.Collections.Generic.IEnumerable<RouteDescriptor> routes) => [.. routes.Select(Summarize)];

    /// <summary>A scratch directory that is removed with the test.</summary>
    public sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            DirectoryPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sinew-tool-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(DirectoryPath);
        }

        public string DirectoryPath { get; }

        public string File(string name) => System.IO.Path.Combine(DirectoryPath, name);

        public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }
}
