using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Sinew.Messaging;

namespace Sinew.Transport.AzureServiceBus.Tests.Emulator;

/// <summary>
/// The real transport over real SDK clients connected to the emulator, plus raw clients to create entities and to read what the
/// transport left behind (the dead-letter queue, scheduled messages). Created through <see cref="Create"/>, which skips the test when
/// the emulator is not available. Every entity a test creates has a unique name, so tests share one emulator without sharing state.
/// </summary>
internal sealed class EmulatorHarness : IAsyncDisposable
{
    private readonly List<IReceiver> _receivers = [];
    private readonly List<string> _owned = [];

    private EmulatorHarness(ServiceBusEmulatorFixture fixture, Action<AzureServiceBusOptions>? configure, string[] owned)
    {
        _owned.AddRange(owned);
        Raw = new ServiceBusClient(fixture.ConnectionString);
        Admin = new ServiceBusAdministrationClient(fixture.AdministrationConnectionString);
        Options = DefaultOptions();
        configure?.Invoke(Options);
        // The transport owns and disposes the client it is given, so it gets its own; Raw is the test's.
        Transport = new AzureServiceBusTransport("emulator", new ServiceBusClient(fixture.ConnectionString), Admin, Options);
    }

    public ServiceBusClient Raw { get; }

    public ServiceBusAdministrationClient Admin { get; }

    public AzureServiceBusOptions Options { get; }

    public AzureServiceBusTransport Transport { get; }

    /// <summary>Waits and backoffs short enough for a test, and the longest duplicate window the emulator accepts.</summary>
    /// <returns>The options before the test changes them.</returns>
    public static AzureServiceBusOptions DefaultOptions() => new()
    {
        Topology = ServiceBusTopologyMode.CreateMissing,
        DuplicateDetectionWindow = EmulatorTopology.DuplicateWindow,
        ReceiveWait = TimeSpan.FromSeconds(1),
        SessionIdleTimeout = TimeSpan.FromSeconds(2),
        MinFailureBackoff = TimeSpan.FromMilliseconds(100),
        MaxFailureBackoff = TimeSpan.FromSeconds(1),
    };

    /// <summary>Skips the calling test with the reason when the emulator is not available.</summary>
    /// <param name="fixture">The assembly's emulator.</param>
    /// <param name="configure">Changes the options the transport gets.</param>
    /// <param name="owned">Names of queues or topics the test makes the transport create (the options need the names first). They are deleted on dispose.</param>
    /// <returns>A harness; dispose it when the test ends.</returns>
    public static EmulatorHarness Create(ServiceBusEmulatorFixture fixture, Action<AzureServiceBusOptions>? configure = null, params string[] owned)
    {
        fixture.SkipUnlessAvailable();
        return new EmulatorHarness(fixture, configure, owned);
    }

    /// <summary>A unique queue or topic name that is deleted when the harness is disposed. The emulator allows 50 queues and 50 topics, so tests clean up.</summary>
    /// <param name="prefix">A readable prefix.</param>
    /// <returns>The name.</returns>
    public string NewName(string prefix)
    {
        var name = ServiceBusEmulatorFixture.NewName(prefix);
        _owned.Add(name);
        return name;
    }

    public async Task<ITransportSender> SenderAsync(string destination, bool ordered = false) =>
        await Transport.CreateSenderAsync(new SenderDescriptor { Route = destination, Destination = destination, Ordered = ordered }, CancellationToken.None);

    public async Task SendAsync(string destination, params OutgoingEnvelope[] batch) =>
        await (await SenderAsync(destination)).SendBatchAsync(batch, CancellationToken.None);

    public async Task<ServiceBusHarness.Listener> ListenAsync(
        string source, Func<IncomingEnvelope, CancellationToken, ValueTask<SettlementDecision>>? decide = null, int maxInFlight = 1,
        string consumer = "test", bool ordered = false)
    {
        var listener = new ServiceBusHarness.Listener(decide);
        var receiver = await Transport.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = consumer, Source = source, MaxInFlight = maxInFlight, Ordered = ordered }, listener, CancellationToken.None);
        _receivers.Add(receiver);
        listener.Receiver = receiver;
        await receiver.StartAsync(CancellationToken.None);
        return listener;
    }

    /// <summary>Creates a queue through the management API under a unique name and returns the name.</summary>
    public async Task<string> CreateQueueAsync(string prefix, Action<CreateQueueOptions>? configure = null)
    {
        var name = NewName(prefix);
        var options = new CreateQueueOptions(name);
        configure?.Invoke(options);
        await Admin.CreateQueueAsync(options);
        return name;
    }

    /// <summary>Creates a topic and its subscriptions (each with its optional rule) and returns the topic name.</summary>
    public async Task<string> CreateTopicAsync(string prefix, params (string Subscription, RuleFilter? Filter)[] subscriptions)
    {
        var topic = NewName(prefix);
        await Admin.CreateTopicAsync(new CreateTopicOptions(topic) { RequiresDuplicateDetection = true, DuplicateDetectionHistoryTimeWindow = EmulatorTopology.DuplicateWindow });
        foreach (var (subscription, filter) in subscriptions)
        {
            if (filter is null)
            {
                await Admin.CreateSubscriptionAsync(new CreateSubscriptionOptions(topic, subscription));
            }
            else
            {
                await Admin.CreateSubscriptionAsync(new CreateSubscriptionOptions(topic, subscription), new CreateRuleOptions("rule", filter));
            }
        }

        return topic;
    }

    /// <summary>Reads up to <paramref name="max"/> messages from a queue's dead-letter queue, waiting up to <paramref name="wait"/> for the first.</summary>
    public async Task<IReadOnlyList<ServiceBusReceivedMessage>> DeadLettersAsync(string queue, int max = 10, TimeSpan? wait = null)
    {
        await using var receiver = Raw.CreateReceiver(queue, new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter });
        // The emulator can answer a receive on the dead-letter sub-queue with an empty batch well before the wait is up, when the
        // dead-lettering was only just acknowledged (seen once in a full run, never when the test ran alone). Ask again until the
        // deadline instead of treating the first empty answer as "nothing there".
        var deadline = DateTimeOffset.UtcNow + (wait ?? TimeSpan.FromSeconds(10));
        while (true)
        {
            var batch = await receiver.ReceiveMessagesAsync(max, TimeSpan.FromSeconds(2));
            if (batch.Count > 0 || DateTimeOffset.UtcNow >= deadline)
            {
                return batch;
            }
        }
    }

    /// <summary>Reads (and completes) everything a subscription holds until it has been quiet for <paramref name="quiet"/>.</summary>
    public async Task<IReadOnlyList<ServiceBusReceivedMessage>> DrainSubscriptionAsync(string topic, string subscription, TimeSpan? quiet = null)
    {
        await using var receiver = Raw.CreateReceiver(topic, subscription);
        var all = new List<ServiceBusReceivedMessage>();
        while (true)
        {
            var batch = await receiver.ReceiveMessagesAsync(50, quiet ?? TimeSpan.FromSeconds(2));
            if (batch.Count == 0)
            {
                return all;
            }

            foreach (var message in batch)
            {
                await receiver.CompleteMessageAsync(message);
            }

            all.AddRange(batch);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var receiver in _receivers)
        {
            await receiver.DisposeAsync();
        }

        await Transport.DisposeAsync();
        await Raw.DisposeAsync();
        await EmulatorCleanup.DeleteAsync(Admin, _owned);
    }

    /// <summary>The envelope IDs of the received messages, in order.</summary>
    public static string[] Ids(IEnumerable<ServiceBusReceivedMessage> messages) => messages.Select(m => m.MessageId).ToArray();
}
