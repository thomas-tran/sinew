using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;

namespace Sinew.Store.CosmosDb;

/// <summary>
/// The store's logical partition. Documents travel as streams in the store's own JSON, so the serializer the application configured on
/// its client cannot change them. Errors carry a status and an activity ID, never an ID, a query or a document.
/// </summary>
internal sealed class CosmosPartition
{
    private static readonly TransactionalBatchPatchItemRequestOptions NoContent = new() { EnableContentResponseOnWrite = false };

    private readonly byte[] _partitionPrefix;

    public CosmosPartition(Container container, CosmosDbStoreOptions options)
    {
        Container = container;
        Key = new PartitionKey(options.Partition);
        _partitionPrefix = [(byte)'{', .. JsonSerializer.SerializeToUtf8Bytes(options.PartitionKeyProperty, StoreDocuments.TypeInfo<string>()), (byte)':',
            .. JsonSerializer.SerializeToUtf8Bytes(options.Partition, StoreDocuments.TypeInfo<string>()), (byte)','];
    }

    public Container Container { get; }

    public PartitionKey Key { get; }

    public byte[] Serialize(StoreDocument document)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(document, StoreDocuments.TypeInfo(document.GetType()));
        return [.. _partitionPrefix, .. json.AsSpan(1)];
    }

    public async Task<T?> ReadAsync<T>(string id, CancellationToken ct)
        where T : StoreDocument
    {
        using var response = await Container.ReadItemStreamAsync(id, Key, cancellationToken: ct).ConfigureAwait(false);
        if (IsMissingDocument(response))
        {
            return null;
        }

        Require(response, "read a document");
        return await JsonSerializer.DeserializeAsync(response.Content, StoreDocuments.TypeInfo<T>(), ct).ConfigureAwait(false);
    }

    /// <summary>Creates the document. Returns its ETag, or <see langword="null"/> when the ID exists.</summary>
    public async Task<string?> TryCreateAsync(StoreDocument document, CancellationToken ct)
    {
        using var body = Body(Serialize(document));
        using var response = await Container.CreateItemStreamAsync(body, Key, cancellationToken: ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            return null;
        }

        Require(response, "create a document");
        return response.Headers.ETag;
    }

    /// <summary>Replaces the version named by <paramref name="etag"/>. Returns the new ETag, or <see langword="null"/> when that version is gone.</summary>
    public async Task<string?> TryReplaceAsync(StoreDocument document, string etag, CancellationToken ct)
    {
        using var body = Body(Serialize(document));
        using var response = await Container.ReplaceItemStreamAsync(body, document.Id, Key, new ItemRequestOptions { IfMatchEtag = etag }, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PreconditionFailed || IsMissingDocument(response))
        {
            return null;
        }

        Require(response, "replace a document");
        return response.Headers.ETag;
    }

    public async Task<bool> TryDeleteAsync(string id, string etag, CancellationToken ct)
    {
        using var response = await Container.DeleteItemStreamAsync(id, Key, new ItemRequestOptions { IfMatchEtag = etag }, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PreconditionFailed || IsMissingDocument(response))
        {
            return false;
        }

        Require(response, "delete a document");
        return true;
    }

    /// <summary>Patches the document when the condition holds. Returns the new ETag, or <see langword="null"/> when it does not hold or the document is gone.</summary>
    public async Task<string?> TryPatchAsync(string id, IReadOnlyList<PatchOperation> operations, PatchCondition condition, CancellationToken ct)
    {
        var options = new PatchItemRequestOptions { IfMatchEtag = condition.ETag, FilterPredicate = condition.Predicate, EnableContentResponseOnWrite = false };
        using var response = await Container.PatchItemStreamAsync(id, Key, operations, options, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PreconditionFailed || IsMissingDocument(response))
        {
            return null;
        }

        Require(response, "patch a document");
        return response.Headers.ETag;
    }

    public async Task<List<T>> QueryAsync<T>(QueryDefinition query, CancellationToken ct)
    {
        var results = new List<T>();
        using var pages = Container.GetItemQueryStreamIterator(query, requestOptions: new QueryRequestOptions { PartitionKey = Key });
        while (pages.HasMoreResults)
        {
            using var response = await pages.ReadNextAsync(ct).ConfigureAwait(false);
            Require(response, "query the container");
            using var page = await JsonDocument.ParseAsync(response.Content, cancellationToken: ct).ConfigureAwait(false);
            foreach (var item in page.RootElement.GetProperty("Documents").EnumerateArray())
            {
                results.Add(item.Deserialize(StoreDocuments.TypeInfo<T>())!);
            }
        }

        return results;
    }

    /// <summary>
    /// Runs the operations as one transaction. Returns whether they were applied or refused; throws when the service did not say
    /// (<see cref="IsOutcomeUnknown(Exception, CancellationToken)"/>).
    /// </summary>
    public async Task<BatchResult> ExecuteAsync(IEnumerable<Action<TransactionalBatch>> operations, CancellationToken ct)
    {
        var batch = Container.CreateTransactionalBatch(Key);
        foreach (var add in operations)
        {
            add(batch);
        }

        using var response = await batch.ExecuteAsync(ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            return BatchResult.Applied(response.Count > 0 ? response[0].ETag : null);
        }

        if (IsOutcomeUnknown(response.StatusCode))
        {
            throw Failure(response.StatusCode, 0, response.ActivityId, response.RequestCharge, "commit a transactional batch");
        }

        for (var i = 0; i < response.Count; i++)
        {
            if (response[i].StatusCode != HttpStatusCode.FailedDependency && !response[i].IsSuccessStatusCode)
            {
                return BatchResult.Refused(i, response[i].StatusCode, response.ActivityId);
            }
        }

        return BatchResult.Refused(-1, response.StatusCode, response.ActivityId);
    }

    public static Action<TransactionalBatch> Patch(string id, IReadOnlyList<PatchOperation> operations, PatchCondition condition) =>
        batch => batch.PatchItem(id, operations, new TransactionalBatchPatchItemRequestOptions
        {
            IfMatchEtag = condition.ETag,
            FilterPredicate = condition.Predicate,
            EnableContentResponseOnWrite = false,
        });

    public static Action<TransactionalBatch> Delete(string id, string etag) =>
        batch => batch.DeleteItem(id, new TransactionalBatchItemRequestOptions { IfMatchEtag = etag });

    public static Action<TransactionalBatch> Create(byte[] document) => batch => batch.CreateItemStream(Body(document), NoContent);

    public static Action<TransactionalBatch> Upsert(byte[] document) => batch => batch.UpsertItemStream(Body(document), NoContent);

    public static Action<TransactionalBatch> Replace(string id, byte[] document, string etag) =>
        batch => batch.ReplaceItemStream(id, Body(document), new TransactionalBatchItemRequestOptions { IfMatchEtag = etag, EnableContentResponseOnWrite = false });

    /// <summary>Whether a write may or may not have been applied: the request was sent and no usable answer came back.</summary>
    public static bool IsOutcomeUnknown(Exception exception, CancellationToken ct) => !ct.IsCancellationRequested && exception switch
    {
        CosmosException cosmos => IsOutcomeUnknown(cosmos.StatusCode),
        HttpRequestException or IOException or TimeoutException or OperationCanceledException => true,
        _ => false,
    };

    public static CosmosException Failure(HttpStatusCode status, int subStatus, string? activityId, double requestCharge, string operation)
    {
        var hint = status switch
        {
            HttpStatusCode.TooManyRequests => " The container or its logical partition is out of request units: raise the throughput or lower the load.",
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => " Give the identity the role Cosmos DB Built-in Data Contributor on the container.",
            HttpStatusCode.NotFound => " Check that the database and the container exist.",
            _ => "",
        };
        return new CosmosException(
            string.Create(CultureInfo.InvariantCulture, $"Azure Cosmos DB answered {(int)status} (substatus {subStatus}) to a request to {operation}. Activity ID {activityId}.{hint}"),
            status, subStatus, activityId, requestCharge);
    }

    private static bool IsOutcomeUnknown(HttpStatusCode status) => status == HttpStatusCode.RequestTimeout || (int)status >= 500;

    // A missing database or container is also a 404, with a substatus.
    private static bool IsMissingDocument(ResponseMessage response) => response.StatusCode == HttpStatusCode.NotFound && SubStatus(response) == 0;

    private static int SubStatus(ResponseMessage response) =>
        int.TryParse(response.Headers["x-ms-substatus"], NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static void Require(ResponseMessage response, string operation)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw Failure(response.StatusCode, SubStatus(response), response.Headers.ActivityId, response.Headers.RequestCharge, operation);
        }
    }

    private static MemoryStream Body(byte[] document) => new(document, writable: false);
}

/// <summary>
/// What must hold for a patch. A predicate has no parameters in Cosmos DB, so one is built from numbers and the store's own clock only,
/// never from text that came from a message or a caller.
/// </summary>
internal readonly record struct PatchCondition(string? ETag, string? Predicate)
{
    public static PatchCondition Version(string etag) => new(etag, null);

    public static PatchCondition ClaimedBy(long sequence, long fence) => new(null, string.Create(
        CultureInfo.InvariantCulture, $"FROM c WHERE IS_DEFINED(c.claimKey) AND c.sequence = {sequence} AND c.claimFence = {fence}"));

    public static PatchCondition NeverClaimed(DateTimeOffset now) => new(
        null, $"FROM c WHERE IS_DEFINED(c.claimKey) AND NOT IS_DEFINED(c.claimFence) AND c.heldUntil <= '{StoreTime.Text(now)}'");
}

/// <summary>The service's answer to a transactional batch.</summary>
/// <param name="Succeeded">Whether every operation was applied. Otherwise none was.</param>
/// <param name="FirstETag">The ETag of the first operation's document, when applied.</param>
/// <param name="FailedIndex">The operation that was refused, or -1 when the whole request was.</param>
/// <param name="Status">Why.</param>
/// <param name="ActivityId">Names the request to Azure support.</param>
internal readonly record struct BatchResult(bool Succeeded, string? FirstETag, int FailedIndex, HttpStatusCode Status, string? ActivityId)
{
    /// <summary>Whether a document was not in the state the operation required.</summary>
    public bool IsConflict => !Succeeded && FailedIndex >= 0 && IsConflictStatus(Status);

    public static bool IsConflictStatus(HttpStatusCode status) =>
        status is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound;

    public static BatchResult Applied(string? firstETag) => new(true, firstETag, -1, HttpStatusCode.OK, null);

    public static BatchResult Refused(int index, HttpStatusCode status, string? activityId) => new(false, null, index, status, activityId);
}
