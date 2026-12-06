using System;
using System.Collections.Generic;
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
    private readonly List<RecurringDefinition> _recurring = [];
    private readonly List<Action<IdempotencyOptions>> _idempotency = [];
    private readonly List<Action<RecurringOptions>> _recurringOptions = [];
    private int _shards = 1;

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
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">The type has no <see cref="MessageAttribute"/>, or the wire name and version or the type is already registered.</exception>
    public SinewMessagingBuilder AddContract<T>(JsonTypeInfo<T> typeInfo, string destination, Func<T, string?>? orderingKey = null)
        where T : notnull
    {
        // The type is statically known here, so reading its attribute needs no trimming annotation and runs once at startup.
        var attribute = typeof(T).GetCustomAttribute<MessageAttribute>(inherit: false)
            ?? throw new InvalidOperationException(
                $"{typeof(T).FullName} has no [Message] attribute, so it has no wire name. Add [Message(\"service.message-name\", Version = 1)] to the type.");
        _contracts.Add(attribute.Name, attribute.Version, typeInfo, destination, orderingKey);
        return this;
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
            serializer => serializer.Serialize(message),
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

    internal ContractRegistry BuildContracts() => _contracts.Build();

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

        return options;
    }
}
