using System.Threading;
using System.Threading.Tasks;
using Sinew.Messaging;
using Sinew.Testing.Conformance;

namespace Sinew.ClaimCheck.AzureBlob.Tests;

[Trait("Category", "Integration")]
public sealed class BlobClaimCheckConformance(AzuriteFixture azurite) : ClaimCheckStoreConformanceTests
{
    protected override async ValueTask<IClaimCheckStore> CreateStoreAsync(CancellationToken ct)
    {
        var container = azurite.NewContainer();
        await container.CreateAsync(cancellationToken: ct);
        return new AzureBlobClaimCheckStore(container);
    }
}
