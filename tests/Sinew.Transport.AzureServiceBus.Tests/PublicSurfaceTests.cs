using System.Reflection;

namespace Sinew.Transport.AzureServiceBus.Tests;

/// <summary>
/// The registration methods are the supported way to create this type. A public constructor would put SDK client types into
/// a signature that is frozen at 1.0, and would give a second, unvalidated way to build the type.
/// </summary>
public class PublicSurfaceTests
{
    [Fact]
    public void AzureServiceBusTransport_has_no_public_constructor()
    {
        var publicConstructors = typeof(AzureServiceBusTransport).GetConstructors(BindingFlags.Public | BindingFlags.Instance);

        Assert.Empty(publicConstructors);
    }
}
