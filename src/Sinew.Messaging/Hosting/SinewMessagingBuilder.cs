using System;
using System.Collections.Generic;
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
    /// <param name="encrypt">Encrypts the payload when sent and refuses an unencrypted message when received. Needs <see cref="UseKeyProvider"/>.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">The type has no <see cref="MessageAttribute"/>, or the wire name and version or the type is already registered.</exception>
    public SinewMessagingBuilder AddContract<T>(JsonTypeInfo<T> typeInfo, string destination, Func<T, string?>? orderingKey = null, bool encrypt = false)
        where T : notnull
    {
        // The type is statically known here, so reading its attribute needs no trimming annotation and runs once at startup.
        var attribute = typeof(T).GetCustomAttribute<MessageAttribute>(inherit: false)
            ?? throw new InvalidOperationException(
                $"{typeof(T).FullName} has no [Message] attribute, so it has no wire name. Add [Message(\"service.message-name\", Version = 1)] to the type.");
        _contracts.Add(attribute.Name, attribute.Version, typeInfo, destination, orderingKey, encrypt);
        return this;
    }

    /// <summary>
    /// Sets where payload encryption keys come from. Required when any contract is added with <c>encrypt: true</c>, and lets a
    /// service that only receives read encrypted messages of contracts it did not mark encrypted.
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
