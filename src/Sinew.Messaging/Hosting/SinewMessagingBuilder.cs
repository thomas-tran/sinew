using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Messaging;

/// <summary>
/// Configures messaging: the store, the transport and the contracts that may cross the process boundary. Passed to
/// <see cref="MessagingServiceCollectionExtensions.AddSinewMessaging"/>. Store and transport packages add their
/// <c>Use...</c> methods as extensions on this type.
/// </summary>
public sealed class SinewMessagingBuilder
{
    private readonly ContractRegistryBuilder _contracts = new();
    private readonly List<Action<RelayOptions>> _relay = [];
    private readonly List<SubscriptionRegistration> _subscriptions = [];
    private MessagingHostOptions? _host;
    private RetentionOptions? _retention;
    private readonly List<RecurringDefinition> _recurring = [];
    private readonly List<Action<IdempotencyOptions>> _idempotency = [];
    private readonly List<Action<RecurringOptions>> _recurringOptions = [];
    private int _shards = 1;
    private IWireProfile? _defaultProfile;
    private readonly Dictionary<string, IWireProfile> _routeProfiles = new(StringComparer.Ordinal);
    private readonly HashSet<string> _directDestinations = new(StringComparer.Ordinal);
    private readonly HashSet<string> _orderedDestinations = new(StringComparer.Ordinal);
    private readonly List<Action<TraceContextOptions>> _traceContext = [];
    private TraceContextOptions? _builtTraceContext;
    private ClaimCheckOptions? _claimCheck;
    private int _maxPayloadBytes = new MessageSerializerOptions().MaxPayloadBytes;

    internal SinewMessagingBuilder(IServiceCollection services)
    {
        Services = services;
    }

    /// <summary>The service collection. Store and transport packages register their services here.</summary>
    public IServiceCollection Services { get; }

    /// <summary>
    /// The number of outbox shards, for the stager and the relay together so they cannot disagree. Rows with one ordering key share a
    /// shard. Changing it while rows are pending moves keys to other shards: drain the outbox first. Default 1.
    /// </summary>
    public int Shards
    {
        get => _shards;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _shards = value;
        }
    }

    /// <summary>
    /// The largest payload this service accepts, in bytes, whether it travelled in the message or through a claim-check store. A larger
    /// one is refused as <see cref="RejectReason.Oversize"/> before it is fetched or decoded. Each delivery holds its payload in memory,
    /// so allow for this many bytes times the deliveries in flight. At least 1. Default 1 MiB.
    /// </summary>
    public int MaxPayloadBytes
    {
        get => _maxPayloadBytes;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxPayloadBytes = value;
        }
    }

    /// <summary>The service name in the envelope <c>source</c>. Defaults to the entry assembly name.</summary>
    public string? ServiceName { get; set; }

    /// <summary>Keeps the outbox in memory. For tests and local development: nothing survives the process.</summary>
    /// <returns>This builder.</returns>
    public SinewMessagingBuilder UseInMemoryStore()
    {
        Services.AddSingleton(static sp => new InMemoryMessageStore(sp.GetRequiredService<TimeProvider>()));
        Services.AddSingleton<IMessageStore>(static sp => sp.GetRequiredService<InMemoryMessageStore>());
        return this;
    }

    /// <summary>
    /// Allows a message type to be sent and received. The wire name and version come from the type's <see cref="MessageAttribute"/>,
    /// so the contract is declared once, next to the type.
    /// </summary>
    /// <typeparam name="T">The message type. It needs <see cref="MessageAttribute"/>.</typeparam>
    /// <param name="typeInfo">Generated JSON metadata for <typeparamref name="T"/>, from a <c>JsonSerializerContext</c>.</param>
    /// <param name="destination">The logical transport destination messages of this type are sent to.</param>
    /// <param name="orderingKey">Selects the ordering key, or <see langword="null"/> for unordered messages.</param>
    /// <param name="encrypt">
    /// Encrypts the payload when sent and refuses an unencrypted message when received. Needs <see cref="UseKeyProvider"/>. A type marked
    /// with <see cref="EncryptedAttribute"/> is encrypted even when this is <see langword="false"/>.
    /// </param>
    /// <param name="inboundOnly">The service only receives this contract, so its wire name may be written by another system (any case). See <see cref="ContractRegistryBuilder"/>.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">The type has no <see cref="MessageAttribute"/>, or the wire name and version or the type is already registered.</exception>
    public SinewMessagingBuilder AddContract<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T>(JsonTypeInfo<T> typeInfo, string destination, Func<T, string?>? orderingKey = null, bool encrypt = false, bool inboundOnly = false)
        where T : notnull
    {
        // The type is statically known here, so reading its attribute needs no trimming annotation and runs once at startup.
        var attribute = typeof(T).GetCustomAttribute<MessageAttribute>(inherit: false)
            ?? throw new InvalidOperationException(
                $"{typeof(T).FullName} has no [Message] attribute, so it has no wire name. Add [Message(\"service.message-name\", Version = 1)] to the type.");
        _contracts.Add(attribute.Name, attribute.Version, typeInfo, destination, orderingKey, encrypt, inboundOnly);
        return this;
    }

    /// <summary>
    /// Registers the saga timeout contract (<see cref="SagaContracts.TimeoutWireName"/>), the message a saga schedules to itself when its timeout is due. Needed when any saga declares a
    /// timeout. The destination must be one the saga's consumer reads, because the timeout is delivered to that consumer.
    /// </summary>
    /// <param name="destination">The logical transport destination the timeout messages are sent to.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">The timeout contract was already registered.</exception>
    public SinewMessagingBuilder AddSagaTimeouts(string destination)
    {
        _contracts.AddSagaTimeouts(destination);
        return this;
    }

    /// <summary>
    /// Sets where payload encryption keys come from. Required when any contract is added with <c>encrypt: true</c> or its type is
    /// marked with <see cref="EncryptedAttribute"/>, and lets a service that only receives read encrypted messages of contracts it did not mark encrypted.
    /// </summary>
    /// <param name="provider">The key provider. It is a singleton and is called on every encrypted send and receive, so it should cache.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">A key provider was already set.</exception>
    public SinewMessagingBuilder UseKeyProvider(IMessageKeyProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (Services.Any(d => d.ServiceType == typeof(IMessageKeyProvider)))
        {
            throw new InvalidOperationException("A key provider was already set. A service has one source of message keys.");
        }

        Services.AddSingleton(provider);
        return this;
    }

    /// <summary>
    /// Sends a payload that is too large for the broker through a store: the message carries a reference, and the receiver fetches the
    /// payload before it reads the message. The relay stores the payload when it sends, so a transaction that rolls back stores nothing.
    /// Every service that reads such a message needs the same store. Raise <see cref="MaxPayloadBytes"/> in the receivers to accept
    /// more than 1 MiB. Payloads of contracts that are not encrypted are stored in clear.
    /// </summary>
    /// <param name="store">Creates the store. It is a singleton and is called concurrently.</param>
    /// <param name="configure">Sets which payloads are stored.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">A claim-check store was already set.</exception>
    public SinewMessagingBuilder UseClaimCheck(Func<IServiceProvider, IClaimCheckStore> store, Action<ClaimCheckOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (_claimCheck is not null)
        {
            throw new InvalidOperationException("A claim-check store was already set. A service has one.");
        }

        var options = new ClaimCheckOptions();
        configure?.Invoke(options);
        options.Validate();
        _claimCheck = options;
        Services.AddSingleton(store);
        return this;
    }

    internal ClaimCheckOptions? BuildClaimCheckOptions(IEnumerable<string> knownDestinations)
    {
        if (_claimCheck is not null)
        {
            RequireKnown(_claimCheck.Excluded, knownDestinations, $"{nameof(ClaimCheckOptions)}.{nameof(ClaimCheckOptions.Exclude)}");
        }

        return _claimCheck;
    }

    /// <summary>
    /// Registers a message to be sent on a schedule. The schedule is stored in the message store when <see cref="RecurringScheduler.SyncAsync"/>
    /// runs, and each occurrence is staged once however many instances run a scheduler. The same message instance is sent every time, so
    /// it should carry only what is constant. The type must also be registered with <see cref="AddContract{T}"/>.
    /// </summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="name">The schedule name, unique in the service. Renaming it creates a new schedule.</param>
    /// <param name="schedule">When it is due.</param>
    /// <param name="message">The message sent at each due time.</param>
    /// <param name="missed">What to do with due times missed while no scheduler ran.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">The name is already registered.</exception>
    public SinewMessagingBuilder Recurring<T>(string name, RecurringSchedule schedule, T message, Missed missed = Missed.RunOnce)
        where T : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(message);
        if (_recurring.Exists(d => d.Name == name))
        {
            throw new InvalidOperationException($"A recurring schedule named '{name}' is already registered. Names are unique in a service: choose another.");
        }

        _recurring.Add(new RecurringDefinition(
            name,
            schedule,
            missed,
            serializer => serializer.RequireStageable(message),
            async (stager, transaction, options, ct) => await stager.StageAsync(transaction, message, options, ct).ConfigureAwait(false)));
        return this;
    }

    /// <summary>Changes the recurring scheduler settings. Calls accumulate and run in order.</summary>
    /// <param name="configure">Changes the options.</param>
    /// <returns>This builder.</returns>
    public SinewMessagingBuilder ConfigureRecurring(Action<RecurringOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _recurringOptions.Add(configure);
        return this;
    }

    /// <summary>Changes the idempotency settings (receipt window, concurrent wait). Calls accumulate and run in order.</summary>
    /// <param name="configure">Changes the options.</param>
    /// <returns>This builder.</returns>
    public SinewMessagingBuilder ConfigureIdempotency(Action<IdempotencyOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _idempotency.Add(configure);
        return this;
    }

    internal IdempotencyOptions BuildIdempotencyOptions()
    {
        var options = new IdempotencyOptions();
        foreach (var configure in _idempotency)
        {
            configure(options);
        }

        options.Validate();
        return options;
    }

    internal IReadOnlyList<RecurringDefinition> BuildRecurring() => _recurring.ToArray();

    internal RecurringOptions BuildRecurringOptions()
    {
        var options = new RecurringOptions();
        foreach (var configure in _recurringOptions)
        {
            configure(options);
        }

        options.Validate();
        return options;
    }

    /// <summary>Changes the relay settings other than the shard count. Calls accumulate and run in order.</summary>
    /// <param name="configure">Changes the options.</param>
    /// <returns>This builder.</returns>
    public SinewMessagingBuilder ConfigureRelay(Action<RelayOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _relay.Add(configure);
        return this;
    }

    /// <summary>
    /// Receives the messages sent to a destination and delivers each one to the handlers of this service. A message whose type has an
    /// <c>IEventHandler&lt;T&gt;</c> is handled by it, in one store transaction with the inbox record. Needs <see cref="UseHost"/>.
    /// </summary>
    /// <param name="destination">The logical destination, as given to <see cref="AddContract{T}"/>.</param>
    /// <param name="consumer">The consumer name. The inbox keeps one record per message and consumer name, so every subscription of a service needs its own, and the name must not change while messages are in flight.</param>
    /// <param name="configure">Changes the subscription settings.</param>
    /// <returns>This builder.</returns>
    public SinewMessagingBuilder Subscribe(string destination, string consumer, Action<SubscriptionOptions>? configure = null) =>
        AddSubscription(destination, consumer, configure, batch: null);

    /// <summary>
    /// Receives the messages of one contract sent to a destination in batches and hands each batch to its <see cref="IBatchHandler{T}"/>,
    /// the one you register or else the one a generated module registers. A batch closes when it holds <see cref="BatchOptions.MaxSize"/> messages or
    /// <see cref="BatchOptions.MaxWait"/> after its first message arrived. It holds one tenant's messages. The inbox records, the
    /// handler's writes and the messages it stages commit in one transaction per batch; settlement is per message. Other contracts on the
    /// destination are rejected as having no handler. Needs <see cref="UseHost"/>.
    /// </summary>
    /// <typeparam name="T">The message type. It must be registered with <see cref="AddContract{T}"/> for this destination.</typeparam>
    /// <param name="destination">The logical destination, as given to <see cref="AddContract{T}"/>.</param>
    /// <param name="consumer">The consumer name. The inbox keeps one record per message and consumer name, so every subscription of a service needs its own.</param>
    /// <param name="configureBatch">Changes the batch settings.</param>
    /// <param name="configure">Changes the subscription settings. <see cref="SubscriptionOptions.MaxInFlight"/> does not apply: the receiver holds <see cref="BatchOptions.MaxSize"/> times <see cref="BatchOptions.MaxConcurrentBatches"/> messages.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A batch setting is out of range.</exception>
    /// <exception cref="InvalidOperationException">A subscription setting does not apply to a batch subscription, or the consumer name is already used.</exception>
    public SinewMessagingBuilder SubscribeBatch<T>(string destination, string consumer, Action<BatchOptions>? configureBatch = null, Action<SubscriptionOptions>? configure = null)
        where T : notnull
    {
        var batch = new BatchOptions();
        configureBatch?.Invoke(batch);
        batch.Validate();
        return AddSubscription(destination, consumer, configure, new BatchSubscription<T>(batch));
    }

    /// <summary>
    /// Receives the messages sent to a destination and hands them to one or more sagas. The host starts, supervises and drains the
    /// receiver like that of <see cref="Subscribe"/>. Other contracts on the destination are rejected as having no handler. Sagas that
    /// read one queue belong in one subscription, because a consumer rejects the timeout of a saga it does not have. Needs <see cref="UseHost"/>.
    /// </summary>
    /// <param name="destination">The logical destination, as given to <see cref="AddContract{T}"/> and, when a saga has a timeout, to <see cref="AddSagaTimeouts"/>.</param>
    /// <param name="consumer">The consumer name. The inbox keeps one record per message and consumer name, so every subscription of a service needs its own.</param>
    /// <param name="sagas">Adds the sagas. At least one.</param>
    /// <param name="configure">Changes the subscription settings.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">No saga was added, the subscription has no message store, or the consumer name is already used.</exception>
    public SinewMessagingBuilder SubscribeSagas(string destination, string consumer, Action<SagaSubscriptionBuilder> sagas, Action<SubscriptionOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(sagas);
        var builder = new SagaSubscriptionBuilder();
        sagas(builder);
        return AddSubscription(destination, consumer, configure, batch: null, builder.Build(consumer));
    }

    private SinewMessagingBuilder AddSubscription(string destination, string consumer, Action<SubscriptionOptions>? configure, BatchSubscription? batch, SagaSubscription? sagas = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        if (_subscriptions.Any(s => string.Equals(s.Consumer, consumer, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                $"Consumer name '{consumer}' is used by two subscriptions. The inbox records a message once per consumer name, so two subscriptions with one name would drop each other's messages as duplicates. Give each subscription its own name.");
        }

        var options = new SubscriptionOptions();
        configure?.Invoke(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxInFlight, 1, nameof(configure));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxDeliveryAttempts, 1, nameof(configure));
        ArgumentNullException.ThrowIfNull(options.Dedupe, nameof(configure));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.HookLeaseRenewInterval, TimeSpan.Zero, nameof(configure));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.RetryBaseDelay, TimeSpan.Zero, nameof(options.RetryBaseDelay));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.RetryMaxDelay, TimeSpan.Zero, nameof(options.RetryMaxDelay));
        options.CircuitBreaker?.Validate(nameof(configure));
        if (!options.UseMessageStore
            && !ReferenceEquals(options.Dedupe, DedupeStrategies.Inbox)
            && !ReferenceEquals(options.Dedupe, DedupeStrategies.HandlerIsIdempotent))
        {
            throw new InvalidOperationException(
                $"Subscription '{consumer}' has no message store (UseMessageStore is false), so its Dedupe strategy cannot write a record. Leave Dedupe at its default or use DedupeStrategies.HandlerIsIdempotent, and make the handler idempotent.");
        }

        if (sagas is not null && !options.UseMessageStore)
        {
            throw new InvalidOperationException(
                $"Saga subscription '{consumer}' has no message store (UseMessageStore is false), but a saga keeps its state there. Use a message store.");
        }

        if (options.QuarantineRejected && !options.UseMessageStore)
        {
            throw new InvalidOperationException(
                $"Subscription '{consumer}' has no message store (UseMessageStore is false), so it cannot write quarantine records. Turn QuarantineRejected off or use a message store.");
        }

        if (options.OrderedByKey && batch is not null)
        {
            throw new InvalidOperationException(
                $"Subscription '{consumer}' is both a batch subscription and OrderedByKey. A batch handles messages together, so it cannot keep one key to one message at a time. Use one or the other.");
        }

        if (options.OrderedByKey && ReferenceEquals(options.FailurePolicy, FailurePolicies.BrokerManaged))
        {
            throw new InvalidOperationException(
                $"Subscription '{consumer}' is OrderedByKey with FailurePolicies.BrokerManaged. The broker would redeliver a failed message later and let the next message of its key overtake it. Use the default retry policy, which retries in process and keeps the key.");
        }

        if (batch is not null && options.MaxInFlight != 1)
        {
            throw new InvalidOperationException(
                $"Subscription '{consumer}' collects batches and sets MaxInFlight to {options.MaxInFlight}, but a batch subscription holds BatchOptions.MaxSize times MaxConcurrentBatches messages at once and ignores MaxInFlight. Remove it and size the batch instead.");
        }

        _subscriptions.Add(new SubscriptionRegistration(destination, consumer, options, batch, sagas));
        return this;
    }

    /// <summary>
    /// Runs the relay, a receiver for every subscription and the maintenance loop as hosted services, so they start and stop with the
    /// host. Without it nothing runs them.
    /// </summary>
    /// <param name="configure">Chooses which parts run in this process and how a stop behaves.</param>
    /// <returns>This builder.</returns>
    public SinewMessagingBuilder UseHost(Action<MessagingHostOptions>? configure = null)
    {
        _host ??= new MessagingHostOptions();
        configure?.Invoke(_host);
        return this;
    }

    /// <summary>
    /// Deletes rows the store keeps only for a while, in the maintenance loop of the host: outbox rows already sent, inbox records
    /// past the dedupe window, resolved quarantine records and expired idempotency receipts. Off unless called, and then only the
    /// kinds set in <paramref name="configure"/> (expired receipts, which changes no behaviour, are on by default). Needs
    /// <see cref="UseHost"/> and a store that implements <see cref="IRetentionStore"/>. See <see cref="RetentionOptions"/> for what each
    /// setting risks, in particular the inbox window.
    /// </summary>
    /// <param name="configure">Sets which kinds are deleted, how old they must be, and the batch size and interval.</param>
    /// <returns>This builder.</returns>
    public SinewMessagingBuilder UseRetention(Action<RetentionOptions>? configure = null)
    {
        _retention ??= new RetentionOptions();
        configure?.Invoke(_retention);
        return this;
    }

    internal RetentionOptions? BuildRetentionOptions()
    {
        _retention?.Validate();
        return _retention;
    }

    internal ContractRegistry BuildContracts() => _contracts.Build();

    internal MessagingHostOptions? BuildHostOptions()
    {
        if (_host is { } host)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(host.ShutdownTimeout, TimeSpan.Zero, nameof(MessagingHostOptions.ShutdownTimeout));
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(host.MaintenanceInterval, TimeSpan.Zero, nameof(MessagingHostOptions.MaintenanceInterval));
            ArgumentOutOfRangeException.ThrowIfLessThan(host.BacklogSampleInterval, TimeSpan.Zero, nameof(MessagingHostOptions.BacklogSampleInterval));
            ArgumentOutOfRangeException.ThrowIfLessThan(host.ClockProbeInterval, TimeSpan.Zero, nameof(MessagingHostOptions.ClockProbeInterval));
            if (host.MaxClockSkew is { } maxSkew)
            {
                ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxSkew, TimeSpan.Zero, nameof(MessagingHostOptions.MaxClockSkew));
            }

            ArgumentOutOfRangeException.ThrowIfLessThan(host.SagaPurgeBatchSize, 1, nameof(MessagingHostOptions.SagaPurgeBatchSize));
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(host.ReceiverRestartMinDelay, TimeSpan.Zero, nameof(MessagingHostOptions.ReceiverRestartMinDelay));
            ArgumentOutOfRangeException.ThrowIfLessThan(host.ReceiverRestartMaxDelay, host.ReceiverRestartMinDelay, nameof(MessagingHostOptions.ReceiverRestartMaxDelay));
            ArgumentOutOfRangeException.ThrowIfLessThan(host.ReceiverHealthyAfter, TimeSpan.Zero, nameof(MessagingHostOptions.ReceiverHealthyAfter));
        }

        return _host;
    }

    /// <summary>
    /// Sets how envelopes map to the transport for every route that has no profile of its own: when sent by the relay, when checked at
    /// staging, and when read by a consumer. Without it the profile is CloudEvents.
    /// </summary>
    /// <param name="profile">The profile.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">A default profile was already set.</exception>
    public SinewMessagingBuilder UseWireProfile(IWireProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (_defaultProfile is not null)
        {
            throw new InvalidOperationException($"A default wire profile ('{_defaultProfile.Name}') was already set. A service has one default; give other routes their own with UseWireProfile(destination, profile).");
        }

        _defaultProfile = profile;
        return this;
    }

    /// <summary>
    /// Sets how envelopes map to the transport for one route: the messages sent to the destination and the subscriptions that read it.
    /// </summary>
    /// <param name="destination">The logical destination, as given to <see cref="AddContract{T}"/>.</param>
    /// <param name="profile">The profile.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">The destination already has a profile.</exception>
    public SinewMessagingBuilder UseWireProfile(string destination, IWireProfile profile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ArgumentNullException.ThrowIfNull(profile);
        if (!_routeProfiles.TryAdd(destination, profile))
        {
            throw new InvalidOperationException($"Destination '{destination}' already has the wire profile '{_routeProfiles[destination].Name}'. A route has one profile.");
        }

        return this;
    }

    /// <summary>
    /// Makes <c>PublishAsync</c> send the events of a destination straight to the transport and return when the broker accepts them,
    /// instead of staging them in the outbox. There is no atomicity with a database write and a failed send is thrown from
    /// <c>PublishAsync</c>; see <see cref="IDirectPublisher"/>. The events of other destinations still use the outbox.
    /// </summary>
    /// <param name="destination">The logical destination, as given to <see cref="AddContract{T}"/>.</param>
    /// <returns>This builder.</returns>
    public SinewMessagingBuilder PublishDirect(string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        _directDestinations.Add(destination);
        return this;
    }

    /// <summary>
    /// Tells the transport that messages sent to a destination keep their order per ordering key. Call it in every service that sends to
    /// a destination that a subscription reads with <see cref="SubscriptionOptions.OrderedByKey"/>. RabbitMQ then creates the queue with a
    /// single active consumer, and Service Bus refuses a destination that is not mapped to an entity with sessions. A process that runs
    /// the ordered subscription itself does not need it. The relay refuses to start when the transport cannot order.
    /// </summary>
    /// <param name="destination">The logical destination, as given to <see cref="AddContract{T}"/>.</param>
    /// <returns>This builder.</returns>
    public SinewMessagingBuilder KeepOrder(string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        _orderedDestinations.Add(destination);
        return this;
    }

    /// <summary>
    /// Changes the names of the broker properties that carry the trace context, for every route and wire profile. Calls accumulate and
    /// run in order. See <see cref="TraceContextOptions"/>.
    /// </summary>
    /// <param name="configure">Changes the options.</param>
    /// <returns>This builder.</returns>
    public SinewMessagingBuilder ConfigureTraceContext(Action<TraceContextOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _traceContext.Add(configure);
        return this;
    }

    internal bool BuildPropagateBaggage() => BuildTraceContext().PropagateBaggage;

    // The callbacks run once, so one that counts or logs sees a single registration and every reader sees the same result.
    private TraceContextOptions BuildTraceContext()
    {
        if (_builtTraceContext is null)
        {
            var options = new TraceContextOptions();
            foreach (var configure in _traceContext)
            {
                configure(options);
            }

            _builtTraceContext = options;
        }

        return _builtTraceContext;
    }

    internal IReadOnlySet<string> BuildDirectDestinations(IEnumerable<string> knownDestinations)
    {
        RequireKnown(_directDestinations, knownDestinations, nameof(PublishDirect));
        return _directDestinations;
    }

    // A process that receives has already checked that the transport can order these subscriptions, so an ordered sender is safe there.
    // One that does not receive keeps the senders it had before KeepOrder existed.
    internal IReadOnlySet<string> BuildOrderedDestinations(IEnumerable<string> knownDestinations)
    {
        RequireKnown(_orderedDestinations, knownDestinations, nameof(KeepOrder));
        return _host is { RunReceivers: true }
            ? _orderedDestinations.Concat(_subscriptions.Where(s => s.Options.OrderedByKey).Select(s => s.Destination)).ToHashSet(StringComparer.Ordinal)
            : _orderedDestinations;
    }

    // Only for KeepOrder. The receiver checks an ordered subscription itself, and its message names the subscription.
    internal ITransport RequireOrdering(ITransport transport)
    {
        if (_orderedDestinations.Count > 0 && transport.Capabilities.Ordering == OrderingModel.None)
        {
            throw new InvalidOperationException(
                $"KeepOrder was called for destination '{_orderedDestinations.Order(StringComparer.Ordinal).First()}', but transport '{transport.Name}' cannot order messages (it declares OrderingModel.None). Use a transport that orders, such as Service Bus with sessions, or remove the call.");
        }

        return transport;
    }

    private static void RequireKnown(IReadOnlySet<string> configured, IEnumerable<string> knownDestinations, string method)
    {
        var known = new HashSet<string>(knownDestinations, StringComparer.Ordinal);
        if (configured.FirstOrDefault(destination => !known.Contains(destination)) is { } unknown)
        {
            throw new InvalidOperationException(
                $"{method} was called for destination '{unknown}', but no registered contract uses it. Check the spelling, or register the contract first.");
        }
    }

    internal WireProfiles BuildWireProfiles(IEnumerable<string> knownDestinations)
    {
        var known = new HashSet<string>(knownDestinations, StringComparer.Ordinal);
        foreach (var destination in _routeProfiles.Keys)
        {
            if (!known.Contains(destination))
            {
                throw new InvalidOperationException(
                    $"A wire profile is set for destination '{destination}', but no registered contract uses it. Check the spelling, or register the contract first.");
            }
        }

        var traceContext = BuildTraceContext();
        traceContext.Validate();
        if (traceContext.IsDefault)
        {
            return new WireProfiles(_defaultProfile, _routeProfiles);
        }

        // Wrapping every profile, including the default one, makes the property name a service-wide choice that a route's profile cannot undo.
        var wrapped = _routeProfiles.ToDictionary(p => p.Key, p => (IWireProfile)new TraceContextProfile(p.Value, traceContext), StringComparer.Ordinal);
        return new WireProfiles(new TraceContextProfile(_defaultProfile ?? CloudEventsWireProfile.Instance, traceContext), wrapped);
    }

    internal IReadOnlyList<SubscriptionRegistration> Subscriptions => _subscriptions;

    internal RelayOptions BuildRelayOptions()
    {
        var options = new RelayOptions { Shards = _shards };
        foreach (var configure in _relay)
        {
            configure(options);
        }

        if (options.Shards != _shards)
        {
            throw new InvalidOperationException(
                $"RelayOptions.Shards is {options.Shards} but the builder Shards is {_shards}. The stager and the relay must use one count: set Shards on the builder.");
        }

        options.Validate();
        return options;
    }
}
