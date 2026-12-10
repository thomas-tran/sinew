using System;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client;

namespace Sinew.Transport.RabbitMq;

/// <summary>
/// One channel with publisher confirms. A publish returns when the broker has taken responsibility for the message, so a
/// returned call means the message is on the queue. Publishes are serialised: the outbox relies on messages of one batch being
/// accepted in order. A channel the broker closed is replaced at the next publish.
/// </summary>
internal sealed class RabbitMqPublisher(RabbitMqTransport transport) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IChannel? _channel;

    public async ValueTask PublishAsync(string exchange, string routingKey, bool mandatory, BasicProperties properties, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_channel is not { IsOpen: true })
            {
                if (_channel is not null)
                {
                    await _channel.DisposeAsync().ConfigureAwait(false);
                }

                _channel = await transport.CreateChannelAsync(
                    new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct).ConfigureAwait(false);
            }

            await _channel.BasicPublishAsync(exchange, routingKey, mandatory, properties, body, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_channel is not null)
            {
                await _channel.DisposeAsync().ConfigureAwait(false);
                _channel = null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
