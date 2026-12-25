using System;
using System.Linq;
using System.Reflection;

namespace Sinew.Transport.AzureEventHubs.Tests;

/// <summary>The registration methods are the supported way to create the transport, and a connection string is accepted only for the emulator.</summary>
public sealed class PublicSurfaceTests
{
    [Fact]
    public void AzureEventHubsTransport_has_no_public_constructor()
    {
        Assert.Empty(typeof(AzureEventHubsTransport).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
    }

    [Fact]
    public void The_only_connection_string_overload_is_named_for_the_emulator()
    {
        var withConnectionString = typeof(AzureEventHubsRegistration).GetMethods()
            .Where(m => m.GetParameters().Any(p => p.Name!.Contains("connection", StringComparison.OrdinalIgnoreCase)))
            .Select(m => m.Name);

        Assert.Equal([nameof(AzureEventHubsRegistration.UseAzureEventHubsEmulator)], withConnectionString);
    }
}
