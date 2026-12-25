using System;
using Azure.Core;
using Azure.Identity;
using Azure.Storage.Blobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sinew.Messaging;

namespace Sinew.ClaimCheck.AzureBlob;

/// <summary>Registers the Azure Blob Storage claim-check store with the messaging builder.</summary>
public static class AzureBlobClaimCheckRegistration
{
    /// <summary>
    /// Keeps payloads that are too large for the broker in a blob container, with Microsoft Entra ID. The container must exist: the host
    /// checks it at startup and never creates it. A service that sends needs the role <c>Storage Blob Data Contributor</c> on the
    /// container, one that only receives <c>Storage Blob Data Reader</c>. Blobs are never deleted, so give the container a lifecycle rule.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="containerUri">The container, <c>https://{account}.blob.core.windows.net/{container}</c>, without a shared access signature.</param>
    /// <param name="credential">The credential. Defaults to <see cref="DefaultAzureCredential"/>, which uses managed identity in Azure.</param>
    /// <param name="configure">Sets which payloads are stored.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="containerUri"/> is not an https container URI, or it carries a shared access signature.</exception>
    /// <exception cref="InvalidOperationException">A claim-check store was already set.</exception>
    public static SinewMessagingBuilder UseAzureBlobClaimCheck(
        this SinewMessagingBuilder builder, Uri containerUri, TokenCredential? credential = null, Action<ClaimCheckOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(containerUri);
        RequireContainer(containerUri);
        return builder.UseAzureBlobClaimCheck(_ => new BlobContainerClient(containerUri, credential ?? new DefaultAzureCredential()), configure);
    }

    /// <summary>
    /// Keeps payloads that are too large for the broker in a blob container, with a client you create. For the Azurite emulator, or for an
    /// account that cannot use Microsoft Entra ID.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="containerFactory">Creates the container client. It is called once.</param>
    /// <param name="configure">Sets which payloads are stored.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="InvalidOperationException">A claim-check store was already set.</exception>
    public static SinewMessagingBuilder UseAzureBlobClaimCheck(
        this SinewMessagingBuilder builder, Func<IServiceProvider, BlobContainerClient> containerFactory, Action<ClaimCheckOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(containerFactory);
        builder.UseClaimCheck(static sp => sp.GetRequiredService<AzureBlobClaimCheckStore>(), configure);
        builder.Services.AddSingleton(sp => new AzureBlobClaimCheckStore(containerFactory(sp)));
        builder.Services.AddSingleton<IHostedService>(static sp => new AzureBlobClaimCheckStartupCheck(sp.GetRequiredService<AzureBlobClaimCheckStore>()));
        return builder;
    }

    // The messages never repeat the URI: a signature in its query is a secret.
    private static void RequireContainer(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("The claim-check container needs an absolute https URI, https://{account}.blob.core.windows.net/{container}.", nameof(uri));
        }

        if (uri.Query.Length > 0 || uri.UserInfo.Length > 0)
        {
            throw new ArgumentException("The claim-check container URI has a query or user information, such as a shared access signature. Leave it out: this overload signs in with Microsoft Entra ID.", nameof(uri));
        }

        var parts = new BlobUriBuilder(uri);
        if (parts.BlobContainerName.Length == 0 || parts.BlobName.Length > 0)
        {
            throw new ArgumentException("The claim-check URI must name a container and nothing below it, https://{account}.blob.core.windows.net/{container}.", nameof(uri));
        }
    }
}
