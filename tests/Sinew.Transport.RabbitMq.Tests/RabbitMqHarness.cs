using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Sinew.Messaging;

namespace Sinew.Transport.RabbitMq.Tests;

/// <summary>A transport on the broker plus helpers to send and listen. Disposes what it started.</summary>
internal sealed class RabbitMqHarness : IAsyncDisposable
{
    private readonly List<IReceiver> _receivers = [];
    private readonly List<ITransportSender> _senders = [];

    public RabbitMqHarness(RabbitMqFixture broker, Action<RabbitMqOptions>? configure = null, Uri? uri = null, bool fastRecovery = false)
    {
        Broker = broker;
        Transport = new RabbitMqTransport("rabbitmq", new RabbitMQ.Client.ConnectionFactory { Uri = uri ?? broker.Uri, NetworkRecoveryInterval = fastRecovery ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(5) }, RabbitMqFixture.FastOptions(configure));
    }

    public RabbitMqFixture Broker { get; }

    public RabbitMqTransport Transport { get; }

    public async Task<ITransportSender> SenderAsync(string destination, bool ordered = false)
    {
        var sender = await Transport.CreateSenderAsync(new SenderDescriptor { Route = destination, Destination = destination, Ordered = ordered }, CancellationToken.None);
        _senders.Add(sender);
        return sender;
    }

    public async Task SendAsync(string destination, params OutgoingEnvelope[] batch) =>
        await (await SenderAsync(destination)).SendBatchAsync(batch, CancellationToken.None);

    public async Task<Listener> ListenAsync(
        string source, Func<IncomingEnvelope, CancellationToken, ValueTask<SettlementDecision>>? decide = null, int maxInFlight = 1, bool ordered = false, string subscription = "test")
    {
        var listener = new Listener(decide);
        var receiver = await Transport.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = subscription, Source = source, MaxInFlight = maxInFlight, Ordered = ordered }, listener, CancellationToken.None);
        _receivers.Add(receiver);
        listener.Receiver = receiver;
        await receiver.StartAsync(CancellationToken.None);
        return listener;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var receiver in _receivers)
        {
            await receiver.DisposeAsync();
        }

        foreach (var sender in _senders)
        {
            if (sender is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }
        }

        await Transport.DisposeAsync();
    }

    public static string NewId() => Guid.CreateVersion7().ToString("D");

    public static OutgoingEnvelope Envelope(string id, byte[]? payload = null, string? orderingKey = null)
    {
        var header = new EnvelopeHeader
        {
            Id = id,
            Source = "/services/orders",
            Contract = new ContractKey("orders.order-placed", 1),
            Time = new DateTimeOffset(2026, 12, 5, 10, 15, 30, TimeSpan.Zero),
            ContentType = "application/octet-stream",
            OrderingKey = orderingKey,
        };
        return new OutgoingEnvelope(
            id, header.Contract.Name, header.Source, null, orderingKey, null, null, null, header.ContentType,
            CloudEventsHeaders.Write(header), payload ?? [1, 2, 3]);
    }

    public static string IdOf(IncomingEnvelope envelope) =>
        CloudEventsHeaders.TryRead(envelope.Headers, out var header, out _) ? header.Id : string.Empty;

    /// <summary>Records deliveries and settles through a script. Waiting reads use a 30 second guard so a failure ends the test.</summary>
    internal sealed class Listener(Func<IncomingEnvelope, CancellationToken, ValueTask<SettlementDecision>>? decide) : IMessageSink
    {
        private readonly Channel<IncomingEnvelope> _channel = Channel.CreateUnbounded<IncomingEnvelope>();
        private readonly List<IncomingEnvelope> _all = [];

        public IReceiver Receiver { get; set; } = null!;

        public IncomingEnvelope[] Deliveries
        {
            get
            {
                lock (_all)
                {
                    return _all.ToArray();
                }
            }
        }

        public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            lock (_all)
            {
                _all.Add(envelope);
            }

            _channel.Writer.TryWrite(envelope);
            return decide is null ? SettlementDecision.Complete : await decide(envelope, ct);
        }

        public async Task<IncomingEnvelope> NextAsync()
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            return await _channel.Reader.ReadAsync(guard.Token);
        }

        public async Task<bool> NothingWithinAsync(TimeSpan wait)
        {
            using var guard = new CancellationTokenSource(wait);
            try
            {
                await _channel.Reader.WaitToReadAsync(guard.Token);
                return false;
            }
            catch (OperationCanceledException)
            {
                return true;
            }
        }
    }
}
