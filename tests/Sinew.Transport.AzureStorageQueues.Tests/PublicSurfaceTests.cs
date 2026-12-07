using System.Reflection;

namespace Sinew.Transport.AzureStorageQueues.Tests;

/// <summary>
/// The registration methods are the supported way to create this type. A public constructor would put SDK client types into
/// a signature that is frozen at 1.0, and would give a second, unvalidated way to build the type.
/// </summary>
public class PublicSurfaceTests
{
    [Fact]
    public void AzureStorageQueuesTransport_has_no_public_constructor()
    {
        var publicConstructors = typeof(AzureStorageQueuesTransport).GetConstructors(BindingFlags.Public | BindingFlags.Instance);

        Assert.Empty(publicConstructors);
    }
}
