using System;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Sinew.Messaging;

namespace Sinew.ClaimCheck.AzureBlob;

internal sealed class AzureBlobClaimCheckStore(BlobContainerClient container) : IClaimCheckStore
{
    private static readonly BlobUploadOptions Overwrite = new() { HttpHeaders = new BlobHttpHeaders { ContentType = "application/octet-stream" } };

    public async ValueTask PutAsync(string name, ReadOnlyMemory<byte> payload, CancellationToken ct) =>
        await container.GetBlobClient(name).UploadAsync(BinaryData.FromBytes(payload), Overwrite, ct).ConfigureAwait(false);

    public async ValueTask<ReadOnlyMemory<byte>?> GetAsync(string name, int maxBytes, CancellationToken ct)
    {
        try
        {
            var blob = await container.GetBlobClient(name)
                .DownloadContentAsync(new BlobDownloadOptions { Range = new HttpRange(0, maxBytes) }, ct).ConfigureAwait(false);
            return blob.Value.Content.ToMemory();
        }
        catch (RequestFailedException ex) when (ex.ErrorCode == BlobErrorCode.BlobNotFound)
        {
            // Only this 404. A missing container is a configuration fault that would refuse every message, so it throws.
            return null;
        }
        catch (RequestFailedException ex) when (ex.ErrorCode == BlobErrorCode.InvalidRange)
        {
            // The service has no range of an empty blob.
            return ReadOnlyMemory<byte>.Empty;
        }
    }

    public async Task CheckAsync(CancellationToken ct)
    {
        if (!await container.ExistsAsync(ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                $"The claim-check container '{container.Name}' does not exist in storage account '{container.AccountName}'. Create it with public access off and a lifecycle rule that outlasts the messages; Sinew does not create it.");
        }
    }
}
