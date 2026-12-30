using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using Sinew.Messaging;

namespace Sinew.Transport.RabbitMq;

/// <summary>
/// A transport over RabbitMQ (AMQP 0-9-1). A destination is a durable queue, or a fan-out exchange with one queue per consumer; messages are
/// persistent and published with confirms, so a send that returns is on the queue. Retries wait in TTL queues, rejected messages are kept in a
/// <c>.dead</c> queue with their reason, and an ordered queue allows one active consumer. <see cref="Capabilities"/> declares what the broker does
/// not do for Sinew (no per-key ordering across consumers, no native scheduling, no lease renewal), and configuration that asks for more is refused
/// when the sender or receiver is created, never degraded silently. An ordered subscription declares its queue with a single
/// active consumer and one message in flight. A sender accepts a queue that already exists as it is, and a subscription that disagrees with
/// the queue on the broker is refused, so start an ordered subscription before the first send, or create the queue with it beforehand.
/// </summary>
/// <remarks>
/// <para>
/// The connection recovers by itself after a network failure; a message that was in flight on the lost connection is redelivered by the broker, and a
/// settlement attempted on the lost channel is counted in <c>sinew.consumer.lease.lost</c> and logged, not thrown. A queue the broker deletes or a
/// consumer it cancels is reported to the host as a fault so the receiver is replaced.
/// </para>
/// <para>
/// A settlement's <see cref="SettlementDecision.Description"/> and <see cref="SettlementDecision.Properties"/> are kept as headers of the message in
/// the dead-letter queue when <see cref="RabbitMqOptions.DeadLetterQueue"/> is on, and dropped otherwise.
/// </para>
/// </remarks>
public sealed class RabbitMqTransport : ITransport, ITransportTopology
{
    // How long the client may spend recovering a connection before a caller replaces it. A connection the broker closed for a reason that
    // recovery does not handle never comes back, and without this limit every caller would fail until the process restarted.
    private static readonly TimeSpan RecoveryPatience = TimeSpan.FromMinutes(1);

    private readonly RabbitMqOptions _options;
    private readonly IConnectionFactory _factory;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly RabbitMqTelemetry _telemetry;
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly HashSet<string> _declared = [];
    private readonly TimeSpan[] _retrySteps;
    private IConnection? _connection;
    private long _lostAt;

    /// <summary>Creates the transport. Internal: the registration method is the supported path, and a public constructor would freeze RabbitMQ client types in a 1.0 signature.</summary>
    /// <param name="name">The configured transport name.</param>
    /// <param name="factory">Opens the connection. Automatic recovery should be on, which is the client's default.</param>
    /// <param name="options">Settings; defaults when <see langword="null"/>.</param>
    /// <param name="time">The clock for waits. Defaults to the system clock.</param>
    /// <param name="meterFactory">Creates the <c>Sinew</c> meter. Optional.</param>
    /// <param name="logger">Receives warnings about settlements that failed and faults. Optional.</param>
    /// <exception cref="ArgumentException">An option is out of range or inconsistent.</exception>
    internal RabbitMqTransport(
        string name,
        IConnectionFactory factory,
        RabbitMqOptions? options = null,
        TimeProvider? time = null,
        IMeterFactory? meterFactory = null,
        ILogger<RabbitMqTransport>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(factory);
        _options = options ?? new RabbitMqOptions();
        _retrySteps = Validate(_options);
        Name = name;
        _factory = factory;
        _time = time ?? TimeProvider.System;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _telemetry = new RabbitMqTelemetry(meterFactory);
        Capabilities = new TransportCapabilities(
            SettlementModel.PerMessage, OrderingModel.SingleActiveConsumer, NativeDeduplication: false, DeduplicationWindow: null,
            NativeDelayedDelivery: false, MaxDelay: null, NativeDeadLetter: _options.DeadLetterQueue, LeaseRenewal: false,
            MaxMessageBytes: _options.MaxMessageBytes, BrokerSideFiltering: false, PerKeyOrderingAcrossConsumers: false);
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public TransportCapabilities Capabilities { get; }

    internal RabbitMqOptions Options => _options;

    internal TimeProvider Time => _time;

    internal ILogger Logger => _logger;

    internal RabbitMqTelemetry Telemetry => _telemetry;

    internal IReadOnlyList<TimeSpan> RetrySteps => _retrySteps;

    /// <inheritdoc />
    public async ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(route);
        ct.ThrowIfCancellationRequested();
        if (route.TopicTemplate is not null)
        {
            throw new NotSupportedException(
                $"Route '{route.Route}' uses the topic template '{route.TopicTemplate}'. The RabbitMQ transport has no topic templates: a destination is a queue, or a fan-out exchange mapped with {nameof(RabbitMqOptions.Exchange)}.");
        }

        var destination = Resolve(route.Destination);
        if (destination.Kind == RabbitMqEntityKind.Exchange)
        {
            await EnsureExchangeAsync(destination.EntityName, ct).ConfigureAwait(false);
            return new RabbitMqSender(this, destination.EntityName, string.Empty, mandatory: _options.BoundQueueRequired.Contains(destination.Destination), _options.MaxMessageBytes);
        }

        await EnsureSenderQueueAsync(destination.EntityName, route.Ordered, ct).ConfigureAwait(false);
        return new RabbitMqSender(this, string.Empty, destination.EntityName, mandatory: true, _options.MaxMessageBytes);
    }

    /// <inheritdoc />
    public async ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(sink);
        ct.ThrowIfCancellationRequested();
        ValidateSubscription(subscription);

        var destination = Resolve(subscription.Source);
        var queue = ConsumedQueue(destination, subscription.Subscription);
        if (destination.Kind == RabbitMqEntityKind.Exchange)
        {
            await EnsureExchangeAsync(destination.EntityName, ct).ConfigureAwait(false);
            await EnsureQueueAsync(queue, subscription.Ordered, ct).ConfigureAwait(false);
            await BindAsync(queue, destination.EntityName, ct).ConfigureAwait(false);
        }
        else
        {
            await EnsureQueueAsync(queue, subscription.Ordered, ct).ConfigureAwait(false);
        }

        if (_options.DeadLetterQueue)
        {
            await EnsureQueueAsync(DeadQueue(queue), ordered: false, ct).ConfigureAwait(false);
        }

        await EnsureRetryQueuesAsync(queue, subscription.Ordered, ct).ConfigureAwait(false);
        var effectiveInFlight = subscription.Ordered ? 1 : subscription.MaxInFlight;
        return new RabbitMqReceiver(this, queue, subscription.Ordered, effectiveInFlight, sink);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _connectionGate.Dispose();
        if (_connection is { } connection)
        {
            _connection = null;
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    IReadOnlyList<EntityAccess> ITransportTopology.DescribeSender(SenderDescriptor route)
    {
        var destination = Resolve(route.Destination);
        return [new(EntityRight.Send, destination.Kind == RabbitMqEntityKind.Exchange ? "exchange" : "queue", destination.EntityName)];
    }

    /// <inheritdoc />
    IReadOnlyList<EntityAccess> ITransportTopology.DescribeReceiver(SubscriptionDescriptor subscription)
    {
        var queue = ConsumedQueue(Resolve(subscription.Source), subscription.Subscription);
        List<EntityAccess> access = [new(EntityRight.Receive, "queue", queue)];
        if (_options.DeadLetterQueue)
        {
            access.Add(new EntityAccess(EntityRight.Send, "queue", DeadQueue(queue)));
        }

        // An ordered receiver holds a retry instead of sending it to a retry queue.
        if (!subscription.Ordered)
        {
            access.AddRange(_retrySteps.Select(step => new EntityAccess(EntityRight.Send, "queue", RetryQueue(queue, step))));
        }

        return access;
    }

    private string ConsumedQueue(RabbitMqDestination destination, string consumer) =>
        destination.Kind == RabbitMqEntityKind.Queue
            ? destination.EntityName
            : _options.SubscriptionMappings.FirstOrDefault(m => m.Destination == destination.Destination && m.Consumer == consumer)?.QueueName
                ?? $"{destination.EntityName}.{consumer}";

    internal static string DeadQueue(string queue) => queue + ".dead";

    internal static string RetryQueue(string queue, TimeSpan step) =>
        queue + ".retry." + ((long)step.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);

    /// <summary>The retry queue for a delay: the first step that is not shorter than it, or the last step when the delay is longer than all of them.</summary>
    internal TimeSpan StepFor(TimeSpan delay)
    {
        foreach (var step in _retrySteps)
        {
            if (step >= delay)
            {
                return step;
            }
        }

        return _retrySteps[^1];
    }

    internal async ValueTask<IChannel> CreateChannelAsync(CreateChannelOptions? options, CancellationToken ct)
    {
        var connection = await GetConnectionAsync(ct).ConfigureAwait(false);
        return await connection.CreateChannelAsync(options, ct).ConfigureAwait(false);
    }

    internal ValueTask EnsureRetryQueueAsync(string queue, TimeSpan step, CancellationToken ct) =>
        EnsureQueueCoreAsync(RetryQueue(queue, step), "queue:" + RetryQueue(queue, step), channel => channel.QueueDeclareAsync(
            RetryQueue(queue, step), durable: true, exclusive: false, autoDelete: false, arguments: RetryArguments(queue, step), cancellationToken: ct), ct);

    internal async ValueTask<long> GetBacklogCountAsync(string queue, CancellationToken ct) =>
        await WithChannelAsync(async channel => (await channel.QueueDeclarePassiveAsync(queue, ct).ConfigureAwait(false)).MessageCount, ct).ConfigureAwait(false);

    // A declaration the broker refuses closes its channel, so each one gets a short-lived channel of its own.
    private async ValueTask<T> WithChannelAsync<T>(Func<IChannel, Task<T>> action, CancellationToken ct)
    {
        var channel = await CreateChannelAsync(null, ct).ConfigureAwait(false);
        try
        {
            return await action(channel).ConfigureAwait(false);
        }
        finally
        {
            await channel.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask<IConnection> GetConnectionAsync(CancellationToken ct)
    {
        if (_connection is { IsOpen: true } open)
        {
            return open;
        }

        await _connectionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_connection is { IsOpen: true } current)
            {
                return current;
            }

            // A connection that is not open is usually recovering, with the consumers and channels of every receiver on it. Replacing it would end them,
            // so the caller fails and tries again, and the connection is replaced only when it was closed on purpose or has not come back for a long time.
            if (_connection is { } lost && !IsGone(lost))
            {
                throw new InvalidOperationException("The RabbitMQ connection is down and is being recovered by the client. Try again when it is back.");
            }

            var created = await _factory.CreateConnectionAsync("sinew", ct).ConfigureAwait(false);
            Track(created);
            var previous = _connection;
            _connection = created;
            if (previous is not null)
            {
                await DisposeQuietlyAsync(previous).ConfigureAwait(false);
            }

            return created;
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    private void Track(IConnection connection)
    {
        connection.ConnectionShutdownAsync += (_, args) =>
        {
            if (args.Initiator != ShutdownInitiator.Application)
            {
                Volatile.Write(ref _lostAt, _time.GetTimestamp());
            }

            return Task.CompletedTask;
        };
        connection.RecoverySucceededAsync += (_, _) =>
        {
            Volatile.Write(ref _lostAt, 0);
            return Task.CompletedTask;
        };
        Volatile.Write(ref _lostAt, 0);
    }

    private bool IsGone(IConnection connection)
    {
        if (connection.CloseReason?.Initiator == ShutdownInitiator.Application)
        {
            return true;
        }

        var lostAt = Volatile.Read(ref _lostAt);
        if (lostAt == 0)
        {
            Volatile.Write(ref _lostAt, _time.GetTimestamp());
            return false;
        }

        return _time.GetElapsedTime(lostAt) >= RecoveryPatience;
    }

    private static async ValueTask DisposeQuietlyAsync(IConnection connection)
    {
        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The connection being replaced is already unusable; nothing is gained by failing the caller that replaced it.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private RabbitMqDestination Resolve(string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var mapped = _options.Destinations.FirstOrDefault(d => string.Equals(d.Destination, destination, StringComparison.Ordinal))
            ?? new RabbitMqDestination(destination, RabbitMqEntityKind.Queue, destination);
        if (mapped.EntityName.StartsWith("amq.", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Destination '{destination}' maps to '{mapped.EntityName}'. Names that start with 'amq.' are reserved by RabbitMQ; map the destination to another name.", nameof(destination));
        }

        return mapped;
    }

    private static void ValidateSubscription(SubscriptionDescriptor subscription)
    {
        if (subscription.Mode != ConsumerMode.Competing)
        {
            throw new NotSupportedException(
                $"Subscription '{subscription.Subscription}' asks for {subscription.Mode}. The RabbitMQ transport supports only {nameof(ConsumerMode.Competing)}: consumers of one queue compete, " +
                $"and fan-out is a fan-out exchange with a queue per consumer ({nameof(RabbitMqOptions.Exchange)}).");
        }

        if (subscription.TopicPatterns.Count > 0)
        {
            throw new NotSupportedException(
                $"Subscription '{subscription.Subscription}' asks for topic patterns. The RabbitMQ transport does no broker-side filtering. Leave the patterns empty and filter in the consumer.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(subscription.MaxInFlight, 1, nameof(subscription));
    }

    // A sender only needs the queue to exist. Nothing on the route says whether the subscription that reads it is ordered, so a queue that is
    // already there is taken as it is, whatever its arguments, instead of being declared again with a guess that the broker may refuse.
    private async ValueTask EnsureSenderQueueAsync(string queue, bool ordered, CancellationToken ct)
    {
        if (_options.Topology == RabbitMqTopologyMode.CreateMissing && await QueueExistsAsync(queue, ct).ConfigureAwait(false))
        {
            return;
        }

        await EnsureQueueAsync(queue, ordered, ct).ConfigureAwait(false);
    }

    private async ValueTask<bool> QueueExistsAsync(string queue, CancellationToken ct)
    {
        try
        {
            await WithChannelAsync(async channel => await channel.QueueDeclarePassiveAsync(queue, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            return true;
        }
        catch (RabbitMQ.Client.Exceptions.OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == 404)
        {
            return false;
        }
    }

    private ValueTask EnsureQueueAsync(string queue, bool ordered, CancellationToken ct) =>
        EnsureQueueCoreAsync(queue, ordered ? "queue:" + queue + ":ordered" : "queue:" + queue, channel => channel.QueueDeclareAsync(
            queue, durable: true, exclusive: false, autoDelete: false, arguments: MainArguments(ordered), cancellationToken: ct), ct);

    private async ValueTask EnsureQueueCoreAsync(string queue, string key, Func<IChannel, Task<QueueDeclareOk>> declare, CancellationToken ct)
    {
        if (_options.Topology == RabbitMqTopologyMode.ExistingUnchecked || !MarkDeclared(key))
        {
            return;
        }

        try
        {
            await WithChannelAsync(
                async channel =>
                {
                    if (_options.Topology == RabbitMqTopologyMode.Existing)
                    {
                        await ExpectExistsAsync(() => channel.QueueDeclarePassiveAsync(queue, ct), "queue", queue).ConfigureAwait(false);
                    }
                    else
                    {
                        await declare(channel).ConfigureAwait(false);
                        RabbitMqLog.Declared(_logger, "queue", queue);
                    }

                    return 0;
                },
                ct).ConfigureAwait(false);
        }
        catch (RabbitMQ.Client.Exceptions.OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == 406)
        {
            Forget(key);
            throw new InvalidOperationException(
                $"The RabbitMQ queue '{queue}' exists with other arguments than this transport declares ({ex.ShutdownReason?.ReplyText}). A route and its subscription must agree on ordering, " +
                $"and a queue declared by something else needs {nameof(RabbitMqTopologyMode)}.{nameof(RabbitMqTopologyMode.Existing)}.", ex);
        }
        catch
        {
            Forget(key);
            throw;
        }
    }

    private async ValueTask EnsureExchangeAsync(string exchange, CancellationToken ct)
    {
        if (_options.Topology == RabbitMqTopologyMode.ExistingUnchecked || !MarkDeclared("exchange:" + exchange))
        {
            return;
        }

        try
        {
            await WithChannelAsync(
                async channel =>
                {
                    if (_options.Topology == RabbitMqTopologyMode.Existing)
                    {
                        await ExpectExistsAsync(async () => { await channel.ExchangeDeclarePassiveAsync(exchange, ct).ConfigureAwait(false); return 0; }, "exchange", exchange).ConfigureAwait(false);
                    }
                    else
                    {
                        await channel.ExchangeDeclareAsync(exchange, ExchangeType.Fanout, durable: true, autoDelete: false, cancellationToken: ct).ConfigureAwait(false);
                        RabbitMqLog.Declared(_logger, "exchange", exchange);
                    }

                    return 0;
                },
                ct).ConfigureAwait(false);
        }
        catch
        {
            Forget("exchange:" + exchange);
            throw;
        }
    }

    private async ValueTask BindAsync(string queue, string exchange, CancellationToken ct)
    {
        if (_options.Topology != RabbitMqTopologyMode.CreateMissing)
        {
            return;
        }

        await WithChannelAsync(
            async channel =>
            {
                await channel.QueueBindAsync(queue, exchange, string.Empty, cancellationToken: ct).ConfigureAwait(false);
                return 0;
            },
            ct).ConfigureAwait(false);
    }

    private async ValueTask EnsureRetryQueuesAsync(string queue, bool ordered, CancellationToken ct)
    {
        // An ordered queue is retried in the consumer, because a message that left the queue would be overtaken by the ones after it.
        if (ordered)
        {
            return;
        }

        // Declared up front, so that a topology made by this mode is complete for the existing-topology mode, which only checks.
        foreach (var step in _retrySteps)
        {
            await EnsureRetryQueueAsync(queue, step, ct).ConfigureAwait(false);
        }
    }

    private async Task ExpectExistsAsync<T>(Func<Task<T>> check, string kind, string name)
    {
        try
        {
            await check().ConfigureAwait(false);
        }
        catch (RabbitMQ.Client.Exceptions.OperationInterruptedException ex) when (ex.ShutdownReason?.ReplyCode == 404)
        {
            throw new InvalidOperationException(
                $"The RabbitMQ {kind} '{name}' does not exist and the topology mode is {_options.Topology}, which declares nothing. Create it, or use {nameof(RabbitMqTopologyMode.CreateMissing)}.", ex);
        }
    }

    private bool MarkDeclared(string key)
    {
        lock (_declared)
        {
            return _declared.Add(key);
        }
    }

    private void Forget(string key)
    {
        lock (_declared)
        {
            _declared.Remove(key);
        }
    }

    private Dictionary<string, object?> MainArguments(bool ordered)
    {
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (_options.QueueType == RabbitMqQueueType.Quorum)
        {
            arguments["x-queue-type"] = "quorum";
            // The broker's default would drop a message after 20 failed deliveries. Sinew's failure policy decides when to stop.
            arguments["x-delivery-limit"] = -1;
        }

        if (ordered)
        {
            arguments["x-single-active-consumer"] = true;
        }

        return arguments;
    }

    private Dictionary<string, object?> RetryArguments(string queue, TimeSpan step)
    {
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["x-message-ttl"] = (long)step.TotalMilliseconds,
            ["x-dead-letter-exchange"] = string.Empty,
            ["x-dead-letter-routing-key"] = queue,
        };
        if (_options.QueueType == RabbitMqQueueType.Quorum)
        {
            arguments["x-queue-type"] = "quorum";
            arguments["x-dead-letter-strategy"] = "at-least-once";
            arguments["x-overflow"] = "reject-publish";
        }

        return arguments;
    }

    private static TimeSpan[] Validate(RabbitMqOptions options)
    {
        if (options.MaxMessageBytes < 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxMessageBytes, $"{nameof(RabbitMqOptions.MaxMessageBytes)} must be at least 1024.");
        }

        if (options.HandlerFailureDelay < TimeSpan.Zero || options.MaxHeldRetry <= TimeSpan.Zero)
        {
            throw new ArgumentException(
                $"{nameof(RabbitMqOptions.HandlerFailureDelay)} must not be negative and {nameof(RabbitMqOptions.MaxHeldRetry)} must be positive.", nameof(options));
        }

        var notAnExchange = options.BoundQueueRequired.FirstOrDefault(required => !options.Destinations.Any(d => d.Destination == required && d.Kind == RabbitMqEntityKind.Exchange));
        if (notAnExchange is not null)
        {
            throw new ArgumentException(
                $"{nameof(RabbitMqOptions.RequireBoundQueue)} names destination '{notAnExchange}', which is not mapped to an exchange. Map it with {nameof(RabbitMqOptions.Exchange)}, " +
                "or remove the call: a send to a queue already fails when the queue is missing.", nameof(options));
        }

        if (options.RetryDelays.Count == 0)
        {
            throw new ArgumentException($"{nameof(RabbitMqOptions.RetryDelays)} needs at least one step: a retry waits in a queue with that message TTL.", nameof(options));
        }

        var steps = options.RetryDelays.ToArray();
        for (var i = 0; i < steps.Length; i++)
        {
            if (steps[i] < TimeSpan.FromMilliseconds(1) || steps[i].TotalMilliseconds > int.MaxValue || steps[i].Ticks % TimeSpan.TicksPerMillisecond != 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options), steps[i], $"{nameof(RabbitMqOptions.RetryDelays)} holds a whole number of milliseconds from 1 up to {int.MaxValue}.");
            }

            if (i > 0 && steps[i] <= steps[i - 1])
            {
                throw new ArgumentException($"{nameof(RabbitMqOptions.RetryDelays)} must be in increasing order, with no step repeated.", nameof(options));
            }
        }

        return steps;
    }
}
