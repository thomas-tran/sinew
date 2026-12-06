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
/// <see cref="HandlerLifetime.Scoped"/>. Validators, authorizers, hooks and behaviors are always scoped; the attribute on a
/// class that implements none of the handler contracts is ignored and reported.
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
