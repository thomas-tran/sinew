using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Azure.Core.Amqp;
using Azure.Messaging.EventHubs;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Sinew.Transport.AzureEventHubs.Tests.Fakes;

namespace Sinew.Transport.AzureEventHubs.Tests;

/// <summary>A transport over event hubs in memory, with a clock the test moves. The hub is <c>orders</c> and the consumer group <c>billing</c>.</summary>
internal sealed class EventHubsHarness : IAsyncDisposable
{
    public const string Hub = "orders";
    public const string Group = "billing";

    private readonly List<IReceiver> _receivers = [];

    public EventHubsHarness(Action<AzureEventHubsOptions>? configure = null, int partitions = 1, bool containerExists = true, bool withContainer = true)
    {
        Namespace = new FakeNamespace(Time);
        Namespace.AddHub(Hub, partitions, Group);
        Container = withContainer ? new FakeContainer(containerExists) : null;
        Options = new AzureEventHubsOptions();
        configure?.Invoke(Options);
        Connector = new FakeConnector(Namespace, Options, Container);
        Transport = new AzureEventHubsTransport("hubs", Connector, Options, Time, Meters, Log);
    }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));

    public FakeNamespace Namespace { get; }

    public FakeContainer? Container { get; }

    public FakeConnector Connector { get; }

    public AzureEventHubsOptions Options { get; }

    public AzureEventHubsTransport Transport { get; }

    public ScopedMeterFactory Meters { get; } = new();

    public RecordingLogger Log { get; } = new();

    public FakeSource Source => Connector.Sources[^1];

    public long? Checkpoint(string partition = "0") => Namespace.Checkpoint(Hub, Group, partition);

    public async Task<ITransportSender> SenderAsync(string destination = Hub, bool ordered = false) =>
        await Transport.CreateSenderAsync(new SenderDescriptor { Route = destination, Destination = destination, Ordered = ordered }, CancellationToken.None);

    public async Task SendAsync(params OutgoingEnvelope[] batch) => await (await SenderAsync()).SendBatchAsync(batch, CancellationToken.None);

    /// <summary>Sends one plain message per ID, all with the ordering key <paramref name="key"/>.</summary>
    public Task SendIdsAsync(string? key, params string[] ids) => SendAsync(ids.Select(id => Envelope(id, orderingKey: key)).ToArray());

    /// <summary>Puts an event in the hub that this library did not send.</summary>
    public void AppendRaw(EventData data) => Namespace.Append(Hub, "raw", [data]);

    public static EventData ValueBody(string messageId)
    {
        var message = new AmqpAnnotatedMessage(AmqpMessageBody.FromValue("not bytes"));
        message.Properties.MessageId = new AmqpMessageId(messageId);
        return new EventData(message);
    }

    public async Task<Listener> ListenAsync(
        Func<IncomingEnvelope, CancellationToken, ValueTask<SettlementDecision>>? decide = null, int maxInFlight = 1, bool ordered = false)
    {
        var listener = new Listener(decide);
        var receiver = await Transport.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = Group, Source = Hub, MaxInFlight = maxInFlight, Ordered = ordered }, listener, CancellationToken.None);
        _receivers.Add(receiver);
        listener.Receiver = receiver;
        await receiver.StartAsync(CancellationToken.None);
        return listener;
    }

    /// <summary>Moves the clock in steps until the condition holds. Each step gives the code under test real time to react.</summary>
    public async Task AdvanceUntilAsync(TimeSpan step, Func<bool> condition)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            Time.Advance(step);
            await UntilAsync(condition, TimeSpan.FromMilliseconds(50));
            guard.Token.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Waits in real time for a condition that needs no clock movement.</summary>
    public static async Task UntilAsync(Func<bool> condition)
    {
        Assert.True(await UntilAsync(condition, TimeSpan.FromSeconds(30)), "The condition did not hold within 30 seconds.");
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

    public static OutgoingEnvelope Envelope(
        string id, byte[]? payload = null, DateTimeOffset? deliverAt = null, string? orderingKey = null, string? tenant = null, string? subject = null,
        string? correlationId = null, IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        var header = new EnvelopeHeader
        {
            Id = id,
            Source = "/services/orders",
            Contract = new ContractKey("orders.order-placed", 1),
            Time = new DateTimeOffset(2026, 12, 5, 10, 15, 30, TimeSpan.Zero),
            ContentType = "application/json",
            OrderingKey = orderingKey,
            Tenant = tenant,
        };
        var headers = new Dictionary<string, string>(CloudEventsHeaders.Write(header));
        foreach (var (name, value) in extraHeaders ?? new Dictionary<string, string>())
        {
            headers[name] = value;
        }

        return new OutgoingEnvelope(
            id, header.Contract.Name, header.Source, tenant, orderingKey, null, deliverAt, null, header.ContentType, headers, payload ?? [1, 2, 3], subject, correlationId);
    }

    private static async Task<bool> UntilAsync(Func<bool> condition, TimeSpan limit)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (!condition())
        {
            if (TimeProvider.System.GetElapsedTime(started) > limit)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(2));
        }

        return true;
    }
}

/// <summary>Records deliveries and settles through a script. Waiting reads end after 30 seconds so a failure ends the test.</summary>
internal sealed class Listener(Func<IncomingEnvelope, CancellationToken, ValueTask<SettlementDecision>>? decide) : IMessageSink
{
    private readonly Channel<IncomingEnvelope> _channel = Channel.CreateUnbounded<IncomingEnvelope>();
    private readonly ConcurrentQueue<IncomingEnvelope> _all = new();
    private int _active;
    private int _peak;

    public IReceiver Receiver { get; set; } = null!;

    public int Active => Volatile.Read(ref _active);

    public int PeakConcurrency => Volatile.Read(ref _peak);

    public string?[] Ids => _all.Select(e => e.NativeMessageId).ToArray();

    public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
    {
        InterlockedMax(ref _peak, Interlocked.Increment(ref _active));
        try
        {
            _all.Enqueue(envelope);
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

    public async Task<string?[]> NextIdsAsync(int count)
    {
        var ids = new List<string?>();
        for (var i = 0; i < count; i++)
        {
            ids.Add((await NextAsync()).NativeMessageId);
        }

        return ids.ToArray();
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }
}

internal sealed class RecordingLogger : ILogger<AzureEventHubsTransport>
{
    private readonly ConcurrentQueue<(int Id, LogLevel Level, string Text)> _entries = new();

    public (int Id, LogLevel Level, string Text)[] Entries => _entries.ToArray();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        _entries.Enqueue((eventId.Id, logLevel, formatter(state, exception)));
}

/// <summary>A meter factory whose meters are scoped to it, so a probe sees only this test's measurements.</summary>
internal sealed class ScopedMeterFactory : IMeterFactory
{
    private readonly ConcurrentQueue<Meter> _meters = new();

    public Meter Create(MeterOptions options)
    {
        var meter = new Meter(options.Name, options.Version, options.Tags, scope: this);
        _meters.Enqueue(meter);
        return meter;
    }

    public CounterProbe Probe(string instrumentName) => new(this, instrumentName);

    public void Dispose()
    {
        foreach (var meter in _meters)
        {
            meter.Dispose();
        }
    }

    internal sealed class CounterProbe : IDisposable
    {
        private readonly MeterListener _listener = new();
        private long _total;

        public CounterProbe(ScopedMeterFactory factory, string instrumentName)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, factory) && instrument.Name == instrumentName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _total, value));
            _listener.Start();
        }

        public long Total => Interlocked.Read(ref _total);

        public void Dispose() => _listener.Dispose();
    }
}
