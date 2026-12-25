using System;
using Azure.Core;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;
using Sinew.Transport.InMemory;

namespace Sinew.ClaimCheck.AzureBlob.Tests.DocSamples;

/// <summary>Samples that the claim check guide page includes. They are compiled and run by <see cref="ClaimCheckSamplesTests"/>.</summary>
internal static class ClaimCheckSamples
{
    #region register-claim-check
    public static IServiceCollection AddReportMessaging(IServiceCollection services, TokenCredential credential) =>
        services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            messaging.AddContract(ReportsJsonContext.Default.ReportReady, destination: "reports");

            // The container must exist. Senders need Storage Blob Data Contributor on it, services that only receive need Storage Blob Data Reader.
            messaging.UseAzureBlobClaimCheck(
                new Uri("https://shopmessages.blob.core.windows.net/claims"),
                credential,
                options => options.Exclude("partner-orders"));

            // The receive limit applies to the stored payload too. The default is 1 MiB.
            messaging.MaxPayloadBytes = 8 * 1024 * 1024;

            messaging.AddContract(ReportsJsonContext.Default.PartnerOrder, destination: "partner-orders");
        });
    #endregion register-claim-check
}
