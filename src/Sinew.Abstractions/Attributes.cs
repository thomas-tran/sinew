using System;

namespace Sinew;

/// <summary>
/// Declares who may call a message's route. A message without this attribute is internal: callable only
/// in-process, and only with an established caller context.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class AccessAttribute : Attribute
{
    /// <summary>The authorization policy to evaluate, or <see langword="null"/> for none.</summary>
    public string? Policy { get; set; }

    /// <summary>The caller kinds allowed. Defaults to <c>User | Service | Workload</c>.</summary>
    public CallerKinds Callers { get; set; } = CallerKinds.User | CallerKinds.Service | CallerKinds.Workload;
}

/// <summary>How handlers of one event run.</summary>
public enum PublishStrategy
{
    /// <summary>One after another in a deterministic order, in the caller's scope. The first failure stops the loop.</summary>
    Sequential = 0,

    /// <summary>Concurrently, each in a child scope with the caller copied. Every handler runs to completion.</summary>
    Parallel = 1,
}

/// <summary>Chooses how handlers of this event run. The default is <see cref="PublishStrategy.Sequential"/>.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class PublishStrategyAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    /// <param name="strategy">The strategy for this event type.</param>
    public PublishStrategyAttribute(PublishStrategy strategy) => Strategy = strategy;

    /// <summary>The strategy for this event type.</summary>
    public PublishStrategy Strategy { get; }
}

/// <summary>
/// Gives a message a stable wire name and version. The name, not the CLR type, identifies the contract between services, so a
/// type can be renamed or moved without breaking senders and receivers. A message that crosses a process boundary needs one.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class MessageAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    /// <param name="name">The wire name: dot-separated, lower case, starting with the owning service, for example <c>orders.order-placed</c>.</param>
    public MessageAttribute(string name)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
    }

    /// <summary>The wire name.</summary>
    public string Name { get; }

    /// <summary>The contract version, at least 1. Raise it for a change that old receivers cannot read; a compatible change keeps it.</summary>
    public int Version { get; set; } = 1;
}

/// <summary>
/// Marks the property of a message that carries its business key: the identifier people use to follow a flow, such as an order
/// number. Messaging copies the value into the envelope with the key name, and a handler that stages further messages passes it on.
/// At most one property per message type. A <see langword="null"/> or empty value means the message has no key.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class BusinessKeyAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    /// <param name="name">What the value identifies, for example <c>OrderNumber</c>. Defaults to the property name.</param>
    public BusinessKeyAttribute(string? name = null) => Name = name;

    /// <summary>The key name, or <see langword="null"/> to use the property name.</summary>
    public string? Name { get; }
}

/// <summary>
/// Requires the body of this message to be encrypted wherever it leaves the process. A contract of the type is encrypted when sent and
/// refuses an unencrypted message when received, whatever its registration says: <c>encrypt: false</c> does not turn it off. Messaging
/// needs a key provider and fails at registration without one. Envelope headers, such as the tenant and the ordering key, stay readable.
/// </summary>
/// <remarks>A type that derives from a marked type is marked too, because it carries the same properties.</remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = true)]
public sealed class EncryptedAttribute : Attribute
{
}

/// <summary>
/// Marks a property that holds personal data. It is a label and nothing more: Sinew does not redact, mask or encrypt the property. The
/// analyzer reads it and reports SNW0601 when a message that crosses a process boundary carries such a property without
/// <see cref="EncryptedAttribute"/>. Write <c>[property: PersonalData]</c> on a positional record parameter.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class PersonalDataAttribute : Attribute
{
}

/// <summary>How long the container keeps an instance of a handler.</summary>
public enum HandlerLifetime
{
    /// <summary>One instance per dependency injection scope. The default, and the only choice before this attribute existed.</summary>
    Scoped = 0,

    /// <summary>One instance for the life of the container, shared by every dispatch and every thread. The handler must be thread-safe and must not depend on scoped services.</summary>
    Singleton = 1,

    /// <summary>A new instance every time a route resolves the handler.</summary>
    Transient = 2,
}

/// <summary>
/// Chooses the lifetime the generated module registers a handler with. Without it a handler is
/// <see cref="HandlerLifetime.Scoped"/>. Batch handlers of <c>Sinew.Messaging</c> are handlers too. Validators, authorizers, hooks and
/// behaviors are always scoped; the attribute on a class that implements none of the handler contracts is ignored and reported.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class HandlerLifetimeAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    /// <param name="lifetime">The lifetime to register the handler with.</param>
    public HandlerLifetimeAttribute(HandlerLifetime lifetime) => Lifetime = lifetime;

    /// <summary>The lifetime to register the handler with.</summary>
    public HandlerLifetime Lifetime { get; }
}
