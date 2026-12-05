using System;

namespace Sinew;

/// <summary>Marker for every message that Sinew can dispatch.</summary>
public interface IMessage
{
}

/// <summary>A command that produces no result. Handled by exactly one <see cref="ICommandHandler{TCommand}"/>.</summary>
public interface ICommand : IMessage
{
}

/// <summary>A command that produces a result. Handled by exactly one <see cref="ICommandHandler{TCommand, TResult}"/>.</summary>
/// <typeparam name="TResult">The result the handler returns.</typeparam>
public interface ICommand<TResult> : IMessage
{
}

/// <summary>A read-only request that produces a result. Handled by exactly one <see cref="IQueryHandler{TQuery, TResult}"/>.</summary>
/// <typeparam name="TResult">The result the handler returns.</typeparam>
public interface IQuery<TResult> : IMessage
{
}

/// <summary>A query whose result arrives as a sequence of items over time. It has exactly one <see cref="IStreamQueryHandler{TQuery, TItem}"/>.</summary>
/// <typeparam name="TItem">The item type.</typeparam>
public interface IStreamQuery<TItem> : IMessage
{
}

/// <summary>An event published to zero or more in-process handlers.</summary>
public interface IEvent : IMessage
{
}

/// <summary>The result type of a command that returns nothing. Dispatch results use it so every route has one shape.</summary>
public readonly struct Unit : IEquatable<Unit>
{
    /// <inheritdoc />
    public bool Equals(Unit other) => true;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Unit;

    /// <inheritdoc />
    public override int GetHashCode() => 0;

    /// <summary>Returns <c>()</c>.</summary>
    public override string ToString() => "()";

    /// <summary>All <see cref="Unit"/> values are equal.</summary>
    public static bool operator ==(Unit left, Unit right) => true;

    /// <summary>All <see cref="Unit"/> values are equal.</summary>
    public static bool operator !=(Unit left, Unit right) => false;
}
