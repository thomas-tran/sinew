using System.Linq;
using System.Threading.Tasks;
using Azure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sinew.Messaging;

namespace Sinew.ClaimCheck.AzureBlob.Tests.DocSamples;

public class ClaimCheckSamplesTests
{
    [Fact]
    public async Task The_registration_sample_stores_payloads_in_Blob_Storage_and_adds_a_startup_check()
    {
        var services = new ServiceCollection();
        ClaimCheckSamples.AddReportMessaging(services, new DefaultAzureCredential());
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        Assert.IsType<AzureBlobClaimCheckStore>(provider.GetRequiredService<IClaimCheckStore>());
        Assert.Single(provider.GetServices<IHostedService>().OfType<AzureBlobClaimCheckStartupCheck>());
    }
}
