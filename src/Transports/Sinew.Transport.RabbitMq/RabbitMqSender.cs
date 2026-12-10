using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Messaging;

namespace Sinew.Transport.RabbitMq;

/// <summary>
/// Publishes one message at a time and waits for the broker's confirmation of each. A failure at index <c>i</c> leaves the earlier
/// messages sent and is reported as <see cref="SendBatchException"/> with every index from <c>i</c>, which is the prefix rule the relay relies on.
/// Sequential confirmed publishes cost one round trip each; throughput is not measured.
/// </summary>
internal sealed class RabbitMqSender(RabbitMqTransport transport, string exchange, string routingKey, bool mandatory, int maxMessageBytes) : ITransportSender, IAsyncDisposable
{
    private readonly RabbitMqPublisher _publisher = new(transport);

    public async ValueTask SendBatchAsync(ReadOnlyMemory<OutgoingEnvelope> batch, CancellationToken ct)
    {
        for (var i = 0; i < batch.Length; i++)
        {
            try
            {
                await SendOneAsync(batch.Span[i], ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // Any failure of one message becomes a SendBatchException that names it and the messages after it.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                throw new SendBatchException(Enumerable.Range(i, batch.Length - i).ToArray(), ex);
            }
        }
    }

    public ValueTask DisposeAsync() => _publisher.DisposeAsync();

    private async Task SendOneAsync(OutgoingEnvelope envelope, CancellationToken ct)
    {
        var size = RabbitMqMessageMapping.EstimatedSize(envelope);
        if (size > maxMessageBytes)
        {
            throw new ArgumentException(
                $"Message {envelope.MessageId} needs about {size.ToString(CultureInfo.InvariantCulture)} bytes ({envelope.Payload.Length.ToString(CultureInfo.InvariantCulture)}-byte payload plus headers). " +
                $"The transport sends at most {maxMessageBytes.ToString(CultureInfo.InvariantCulture)} ({nameof(RabbitMqOptions.MaxMessageBytes)}), and RabbitMQ closes the connection of a publisher that sends more than its max_message_size. " +
                "Send a smaller payload, or use claim check for large payloads (planned, not yet available).");
        }

        await _publisher.PublishAsync(exchange, routingKey, mandatory, RabbitMqMessageMapping.ToProperties(envelope), envelope.Payload, ct).ConfigureAwait(false);
    }
}
