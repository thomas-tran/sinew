using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Sinew.Hosting.AzureMonitor.Tests.DocSamples;

public sealed class AzureMonitorSamplesTests
{
    private sealed class NoCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => throw new NotSupportedException();

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_sample_signs_in_with_the_credential_and_keeps_nothing_on_disk()
    {
        var credential = new NoCredential();
        var services = new ServiceCollection();
        AzureMonitorSamples.AddShippingTelemetry(services, credential);
        services.PostConfigure<AzureMonitorExporterOptions>(options => options.ConnectionString = "InstrumentationKey=00000000-0000-0000-0000-000000000000");
        await using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<AzureMonitorExporterOptions>>().Value;
        Assert.Same(credential, options.Credential);
        Assert.True(options.DisableOfflineStorage);
    }
}
