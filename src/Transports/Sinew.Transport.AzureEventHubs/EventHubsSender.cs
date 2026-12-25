using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using Sinew.Messaging;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>
/// Sends envelopes in the order of the call. Neighbours with one partition key share an SDK batch, which knows the service's size limit;
/// batches are sent one after the other, so a failure leaves a prefix sent and is reported as <see cref="SendBatchException"/> with every
/// index from the first message of the failed batch: the rule the relay relies on. A batch that failed with a timeout may still have been
/// accepted, which the consumer's inbox absorbs.
/// </summary>
internal sealed class EventHubsSender(EventHubProducerClient producer, TimeProvider time) : ITransportSender
{
    // The service refuses a longer partition key.
    private const int MaxPartitionKeyLength = 128;

    public async ValueTask SendBatchAsync(ReadOnlyMemory<OutgoingEnvelope> batch, CancellationToken ct)
    {
        EventDataBatch? open = null;
        string? openKey = null;
        var firstOfOpen = 0;
        try
        {
            for (var i = 0; i < batch.Length; i++)
            {
                var envelope = batch.Span[i];
                EventData data;
                try
                {
                    data = ToEvent(envelope);
                }
                catch (ArgumentException ex)
                {
                    await FlushAsync(open, firstOfOpen, batch.Length, ct).ConfigureAwait(false);
                    throw new SendBatchException(From(i, batch.Length), ex);
                }

                var key = PartitionKeyFor(envelope);
                if (open is not null && key == openKey && open.TryAdd(data))
                {
                    continue;
                }

                await FlushAsync(open, firstOfOpen, batch.Length, ct).ConfigureAwait(false);
                open?.Dispose();
                open = null;
                open = await OpenAsync(key, i, batch.Length, ct).ConfigureAwait(false);
                openKey = key;
                firstOfOpen = i;
                if (!open.TryAdd(data))
                {
                    throw TooLarge(envelope, i, batch.Length);
                }
            }

            await FlushAsync(open, firstOfOpen, batch.Length, ct).ConfigureAwait(false);
        }
        finally
        {
            open?.Dispose();
        }
    }

    private Task FlushAsync(EventDataBatch? open, int first, int total, CancellationToken ct) =>
        open is null ? Task.CompletedTask : ReportingFailuresAsync(async () => { await producer.SendAsync(open, ct).ConfigureAwait(false); return true; }, first, total, ct);

    private Task<EventDataBatch> OpenAsync(string? key, int first, int total, CancellationToken ct) =>
        ReportingFailuresAsync(() => producer.CreateBatchAsync(new CreateBatchOptions { PartitionKey = key }, ct).AsTask(), first, total, ct);

    private static async Task<T> ReportingFailuresAsync<T>(Func<Task<T>> call, int first, int total, CancellationToken ct)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Any failure of one batch becomes a SendBatchException that names its first message and every message after it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            throw new SendBatchException(From(first, total), ex);
        }
    }

    private EventData ToEvent(OutgoingEnvelope envelope)
    {
        if (envelope.DeliverAt is { } deliverAt && deliverAt > time.GetUtcNow())
        {
            throw new ArgumentException(
                $"Message {envelope.MessageId} is to be delivered at {deliverAt.ToString("O", CultureInfo.InvariantCulture)}, but Event Hubs cannot delay an event. Send it when it is due.");
        }

        var data = new EventData(envelope.Payload)
        {
            MessageId = envelope.MessageId,
            ContentType = envelope.ContentType,
            CorrelationId = envelope.CorrelationId,
        };
        if (envelope.Subject is not null)
        {
            data.GetRawAmqpMessage().Properties.Subject = envelope.Subject;
        }

        foreach (var (name, value) in envelope.Headers)
        {
            if (name.StartsWith(EventMapping.ReservedPrefix, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Message {envelope.MessageId} has a header named '{name}'. Names that start with '{EventMapping.ReservedPrefix}' are reserved for the transport; rename the header.");
            }

            data.Properties[name] = value;
        }

        return data;
    }

    // Without an ordering key the service spreads events over the partitions.
    private static string? PartitionKeyFor(OutgoingEnvelope envelope)
    {
        if (string.IsNullOrEmpty(envelope.OrderingKey))
        {
            return null;
        }

        var key = string.IsNullOrEmpty(envelope.Tenant) ? envelope.OrderingKey : envelope.Tenant + "/" + envelope.OrderingKey;
        return key.Length <= MaxPartitionKeyLength ? key : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    private static SendBatchException TooLarge(OutgoingEnvelope envelope, int index, int total) => new(
        From(index, total),
        new ArgumentException(
            $"Message {envelope.MessageId} does not fit in an event ({envelope.Payload.Length.ToString(CultureInfo.InvariantCulture)}-byte payload plus headers). " +
            "The service counts headers and properties too and limits an event to 1 MB, or 256 KB on the Basic tier. Send a smaller payload, or use a claim check for large payloads."));

    private static int[] From(int first, int total) => Enumerable.Range(first, total - first).ToArray();
}
