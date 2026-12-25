using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization.Metadata;

namespace Sinew.Messaging;

/// <summary>
/// One allowlisted contract: wire name and version, CLR type, codec and default destination. A receiver resolves the wire
/// name against the registry before it parses a payload, so no type is ever loaded from the wire.
/// </summary>
public abstract class ContractEntry
{
    internal ContractEntry(ContractKey key, Type clrType, string destination, string contentType, bool encrypted, bool inboundOnly)
    {
        Key = key;
        InboundOnly = inboundOnly;
        ClrType = clrType;
        Destination = destination;
        ContentType = contentType;
        Encrypted = encrypted;
    }

    /// <summary>The wire name and version.</summary>
    public ContractKey Key { get; }

    /// <summary>The CLR type of the message.</summary>
    public Type ClrType { get; }

    /// <summary>The logical transport destination the message is sent to.</summary>
    public string Destination { get; }

    /// <summary>The codec's media type.</summary>
    public string ContentType { get; }

    /// <summary>
    /// Whether payloads of this contract are encrypted when sent and must be encrypted when received: registered with encryption, or the
    /// type is marked with <see cref="EncryptedAttribute"/>.
    /// </summary>
    public bool Encrypted { get; }

    /// <summary>Whether this service only receives the contract. An inbound-only contract can have a name written by another system, in any case; it cannot be staged.</summary>
    public bool InboundOnly { get; }

    /// <summary>Whether the contract was registered with an ordering key.</summary>
    internal abstract bool HasOrderingKey { get; }

    internal abstract byte[] Encode(object message);

    internal abstract object Decode(ReadOnlyMemory<byte> payload);

    internal abstract string? OrderingKeyOf(object message);

    internal abstract BusinessKey? BusinessKeyOf(object message);
}

internal sealed class ContractEntry<T>(
    ContractKey key,
    IContractCodec<T> codec,
    string destination,
    Func<T, string?>? orderingKey,
    Func<T, BusinessKey?>? businessKey,
    bool encrypt,
    bool inboundOnly) : ContractEntry(key, typeof(T), destination, codec.ContentType, encrypt || IsMarkedEncrypted, inboundOnly)
    where T : notnull
{
    // Read here because every registration path builds an entry, so none can leave a marked type in clear text.
    private static bool IsMarkedEncrypted => typeof(T).IsDefined(typeof(EncryptedAttribute), inherit: true);

    internal override bool HasOrderingKey => orderingKey is not null;

    internal override byte[] Encode(object message)
    {
        var buffer = new ArrayBufferWriter<byte>();
        codec.Encode((T)message, buffer);
        return buffer.WrittenSpan.ToArray();
    }

    internal override object Decode(ReadOnlyMemory<byte> payload) => codec.Decode(new ReadOnlySequence<byte>(payload));

    internal override string? OrderingKeyOf(object message) => orderingKey?.Invoke((T)message);

    internal override BusinessKey? BusinessKeyOf(object message) => businessKey?.Invoke((T)message);
}

/// <summary>The allowlist of message contracts a service sends and receives. Immutable once built.</summary>
public sealed class ContractRegistry
{
    private readonly FrozenDictionary<ContractKey, ContractEntry> _byKey;
    private readonly FrozenDictionary<string, ContractEntry[]> _byName;
    private readonly FrozenDictionary<Type, ContractEntry> _byType;

    internal ContractRegistry(IReadOnlyCollection<ContractEntry> entries)
    {
        FirstEncryptedContract = entries.FirstOrDefault(e => e.Encrypted)?.Key;
        _byKey = entries.ToFrozenDictionary(e => e.Key);
        _byType = entries.ToFrozenDictionary(e => e.ClrType);
        _byName = entries.GroupBy(e => e.Key.Name, StringComparer.Ordinal).ToFrozenDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
    }

    /// <summary>Every registered contract. The consumer host walks it once at start to attach a handler to each contract of a subscription.</summary>
    internal IEnumerable<ContractEntry> Entries => _byKey.Values;

    /// <summary>A contract that needs a key provider, for the startup check; <see langword="null"/> when no contract is encrypted.</summary>
    internal ContractKey? FirstEncryptedContract { get; }

    /// <summary>Finds the contract registered for a CLR type.</summary>
    /// <param name="type">The message type.</param>
    /// <param name="entry">The contract.</param>
    /// <returns><see langword="true"/> when the type is registered.</returns>
    public bool TryGetByType(Type type, [NotNullWhen(true)] out ContractEntry? entry)
    {
        ArgumentNullException.ThrowIfNull(type);
        return _byType.TryGetValue(type, out entry);
    }

    /// <summary>
    /// Resolves a wire contract. A version of zero (a producer that sent no <c>dataschema</c>) resolves only when exactly one
    /// version of the name is registered.
    /// </summary>
    /// <param name="key">The wire name and version from the envelope.</param>
    /// <param name="entry">The contract.</param>
    /// <returns><see langword="true"/> when the contract is allowlisted.</returns>
    public bool TryResolve(ContractKey key, [NotNullWhen(true)] out ContractEntry? entry)
    {
        if (key.Version != 0)
        {
            return _byKey.TryGetValue(key, out entry);
        }

        if (_byName.TryGetValue(key.Name, out var versions) && versions.Length == 1)
        {
            entry = versions[0];
            return true;
        }

        entry = null;
        return false;
    }
}

/// <summary>Collects contracts, then builds the immutable <see cref="ContractRegistry"/>.</summary>
public sealed partial class ContractRegistryBuilder
{
    private readonly List<ContractEntry> _entries = [];

    /// <summary>Registers a contract that uses the default JSON codec over generated metadata.</summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="wireName">The stable wire name, for example <c>orders.order-placed</c>.</param>
    /// <param name="version">The contract version, at least 1.</param>
    /// <param name="typeInfo">Generated JSON metadata for <typeparamref name="T"/>.</param>
    /// <param name="destination">The logical transport destination messages of this type are sent to.</param>
    /// <param name="orderingKey">Selects the ordering key, or <see langword="null"/> for unordered messages.</param>
    /// <param name="encrypt">
    /// Encrypts the payload when sent and refuses an unencrypted message when received. Needs a key provider; see <see cref="IMessageKeyProvider"/>.
    /// A type marked with <see cref="EncryptedAttribute"/> is encrypted even when this is <see langword="false"/>.
    /// </param>
    /// <param name="inboundOnly">The service only receives this contract, so its name may be written by another system. See <see cref="Add{T}(string, int, IContractCodec{T}, string, Func{T, string}, bool, bool)"/>.</param>
    /// <returns>The same builder.</returns>
    public ContractRegistryBuilder Add<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T>(string wireName, int version, JsonTypeInfo<T> typeInfo, string destination, Func<T, string?>? orderingKey = null, bool encrypt = false, bool inboundOnly = false)
        where T : notnull =>
        Add(wireName, version, new JsonContractCodec<T>(typeInfo), destination, orderingKey, encrypt, inboundOnly);

    /// <summary>Registers a contract with a custom codec.</summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="wireName">The stable wire name.</param>
    /// <param name="version">The contract version, at least 1.</param>
    /// <param name="codec">The payload codec.</param>
    /// <param name="destination">The logical transport destination messages of this type are sent to.</param>
    /// <param name="orderingKey">Selects the ordering key, or <see langword="null"/> for unordered messages.</param>
    /// <param name="encrypt">
    /// Encrypts the payload when sent and refuses an unencrypted message when received. Needs a key provider; see <see cref="IMessageKeyProvider"/>.
    /// A type marked with <see cref="EncryptedAttribute"/> is encrypted even when this is <see langword="false"/>.
    /// </param>
    /// <param name="inboundOnly">
    /// The service only receives this contract. A contract the service sends must have a lower-case name (letters, digits, '.', '-' and '_'
    /// between letters or digits), because this service owns the name. An inbound-only name belongs to another system and may use any case
    /// and characters, but it cannot be staged: sending it would put a name on the wire that this service does not own.
    /// </param>
    /// <returns>The same builder.</returns>
    /// <exception cref="InvalidOperationException">The name does not follow the rule, the key and the type are already registered, or the type has two <see cref="BusinessKeyAttribute"/> properties.</exception>
    public ContractRegistryBuilder Add<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T>(string wireName, int version, IContractCodec<T> codec, string destination, Func<T, string?>? orderingKey = null, bool encrypt = false, bool inboundOnly = false)
        where T : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(wireName);
        CheckWireName(wireName, inboundOnly);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);

        var key = new ContractKey(wireName, version);
        if (_entries.Any(e => e.Key == key))
        {
            throw new InvalidOperationException(
                $"Contract '{key}' is already registered. A wire name and version identify one contract; give the second one a new version.");
        }

        if (_entries.Any(e => e.ClrType == typeof(T)))
        {
            throw new InvalidOperationException(
                $"{typeof(T).FullName} is already registered under another wire name. A CLR type has one contract; register a separate type per wire name.");
        }

        _entries.Add(new ContractEntry<T>(key, codec, destination, orderingKey, BusinessKeys.Discover<T>(), encrypt, inboundOnly));
        return this;
    }

    [GeneratedRegex(@"^[a-z0-9]+([._-][a-z0-9]+)*\z")]
    private static partial Regex OutboundName();

    private static void CheckWireName(string wireName, bool inboundOnly)
    {
        foreach (var c in wireName)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                throw new InvalidOperationException("A wire name cannot contain whitespace or control characters.");
            }
        }

        if (!inboundOnly && !OutboundName().IsMatch(wireName))
        {
            throw new InvalidOperationException(
                $"Wire name '{wireName}' is not allowed for a contract this service sends: use lower case letters and digits separated by '.', '-' or '_', for example 'orders.order-placed'. A contract that only arrives from another system may keep its own name: register it with inboundOnly: true.");
        }
    }

    /// <summary>Builds the registry.</summary>
    /// <returns>An immutable registry.</returns>
    public ContractRegistry Build() => new(_entries.ToArray());
}
