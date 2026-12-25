using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Sinew.Transport.AzureServiceBus.Tests.Fakes;

namespace Sinew.Transport.AzureServiceBus.Tests;

/// <summary>A transport over the fake namespace plus helpers to send and listen. Disposes what it started.</summary>
internal sealed class ServiceBusHarness : IAsyncDisposable
{
    private readonly List<IReceiver> _receivers = [];

    public ServiceBusHarness(Action<AzureServiceBusOptions>? configure = null, FakeTimeProvider? time = null, ScopedMeterFactory? meters = null, ILogger<AzureServiceBusTransport>? logger = null)
    {
        Time = time;
        Broker = new FakeBroker(time ?? TimeProvider.System);
        Client = new FakeServiceBusClient(Broker);
        Administration = new FakeAdministrationClient(Broker);
        Meters = meters ?? new ScopedMeterFactory();
        Options = new AzureServiceBusOptions
        {
            // Short waits so cases finish in milliseconds; the broker is in memory.
            ReceiveWait = TimeSpan.FromMilliseconds(20),
            SessionIdleTimeout = TimeSpan.FromMilliseconds(50),
            MinFailureBackoff = TimeSpan.FromMilliseconds(10),
            MaxFailureBackoff = TimeSpan.FromMilliseconds(40),
        };
        configure?.Invoke(Options);
        Transport = new AzureServiceBusTransport("bus", Client, Administration, Options, time, Meters, logger);
    }

    public FakeTimeProvider? Time { get; }

    public FakeBroker Broker { get; }

    public FakeServiceBusClient Client { get; }

    public FakeAdministrationClient Administration { get; }

    public ScopedMeterFactory Meters { get; }

    public AzureServiceBusOptions Options { get; }

    public AzureServiceBusTransport Transport { get; }

    public async Task<ITransportSender> SenderAsync(string destination, bool ordered = false) =>
        await Transport.CreateSenderAsync(new SenderDescriptor { Route = destination, Destination = destination, Ordered = ordered }, CancellationToken.None);

    public async Task SendAsync(string destination, params OutgoingEnvelope[] batch) =>
        await (await SenderAsync(destination)).SendBatchAsync(batch, CancellationToken.None);

    public async Task<Listener> ListenAsync(
        string source, Func<IncomingEnvelope, CancellationToken, ValueTask<SettlementDecision>>? decide = null, int maxInFlight = 1,
        string consumer = "test", bool ordered = false)
    {
        var listener = new Listener(decide);
        var receiver = await Transport.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = consumer, Source = source, MaxInFlight = maxInFlight, Ordered = ordered }, listener, CancellationToken.None);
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

        await Transport.DisposeAsync();
        Meters.Dispose();
    }

    public static string NewId() => Guid.CreateVersion7().ToString("D");

    public static OutgoingEnvelope Envelope(
        string id, byte[]? payload = null, DateTimeOffset? deliverAt = null, string? orderingKey = null, string? subject = null, string? correlationId = null)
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
            id, header.Contract.Name, header.Source, null, orderingKey, null, deliverAt, null, header.ContentType,
            CloudEventsHeaders.Write(header), payload ?? [1, 2, 3], subject, correlationId);
    }

    public static string IdOf(IncomingEnvelope envelope) =>
        CloudEventsHeaders.TryRead(envelope.Headers, out var header, out _) ? header.Id : string.Empty;

    /// <summary>Records deliveries and settles through a script. Waiting reads use a 30 second guard so a failure ends the test.</summary>
    internal sealed class Listener(Func<IncomingEnvelope, CancellationToken, ValueTask<SettlementDecision>>? decide) : IMessageSink
    {
        private readonly Channel<IncomingEnvelope> _channel = Channel.CreateUnbounded<IncomingEnvelope>();
        private readonly List<IncomingEnvelope> _all = [];
        private int _active;
        private int _peak;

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

        /// <summary>The most handlers that ran at the same time.</summary>
        public int PeakConcurrency => Volatile.Read(ref _peak);

        public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            var active = Interlocked.Increment(ref _active);
            int peak;
            while ((peak = Volatile.Read(ref _peak)) < active && Interlocked.CompareExchange(ref _peak, active, peak) != peak)
            {
            }

            try
            {
                lock (_all)
                {
                    _all.Add(envelope);
                }

                _channel.Writer.TryWrite(envelope);
                return decide is null ? SettlementDecision.Complete : await decide(envelope, ct);
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public async Task<IncomingEnvelope> NextAsync()
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            return await _channel.Reader.ReadAsync(guard.Token);
        }

        public async Task<List<IncomingEnvelope>> NextAsync(int count)
        {
            var list = new List<IncomingEnvelope>();
            for (var i = 0; i < count; i++)
            {
                list.Add(await NextAsync());
            }

            return list;
        }

        /// <summary>True when a delivery arrives within <paramref name="window"/> of real time.</summary>
        public async Task<bool> ReceivesWithinAsync(TimeSpan window)
        {
            using var guard = new CancellationTokenSource(window);
            try
            {
                await _channel.Reader.WaitToReadAsync(guard.Token);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        public string[] Ids => Deliveries.Select(IdOf).ToArray();
    }
}

/// <summary>A meter factory whose meters are scoped to it, so a listener sees only this test's measurements.</summary>
internal sealed class ScopedMeterFactory : IMeterFactory
{
    private readonly List<Meter> _meters = [];

    public Meter Create(MeterOptions options)
    {
        var meter = new Meter(options.Name, options.Version, options.Tags, scope: this);
        lock (_meters)
        {
            _meters.Add(meter);
        }

        return meter;
    }

    /// <summary>Counts the measurements of one counter made by meters of this factory.</summary>
    public CounterProbe Probe(string instrumentName) => new(this, instrumentName);

    public void Dispose()
    {
        lock (_meters)
        {
            foreach (var meter in _meters)
            {
                meter.Dispose();
            }
        }
    }

    internal sealed class CounterProbe : IDisposable
    {
        private readonly MeterListener _listener = new();
        private long _total;

        public CounterProbe(ScopedMeterFactory factory, string instrumentName)
        {
            _listener.InstrumentPublished = (instrument, l) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, factory) && instrument.Name == instrumentName)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _total, value));
            _listener.Start();
        }

        public long Total => Interlocked.Read(ref _total);

        public void Dispose() => _listener.Dispose();
    }
}
