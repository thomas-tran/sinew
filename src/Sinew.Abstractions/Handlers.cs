using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew;

/// <summary>Handles a command that returns nothing. There must be exactly one handler per command type.</summary>
/// <typeparam name="TCommand">The command type.</typeparam>
public interface ICommandHandler<in TCommand>
    where TCommand : ICommand
{
    /// <summary>Handles <paramref name="command"/>.</summary>
    /// <param name="command">The command to handle.</param>
    /// <param name="ct">Cancellation from the caller.</param>
    ValueTask HandleAsync(TCommand command, CancellationToken ct);
}

/// <summary>Handles a command that returns a result. There must be exactly one handler per command type.</summary>
/// <typeparam name="TCommand">The command type.</typeparam>
/// <typeparam name="TResult">The result type; must match the command's declared result.</typeparam>
public interface ICommandHandler<in TCommand, TResult>
    where TCommand : ICommand<TResult>
{
    /// <summary>Handles <paramref name="command"/>.</summary>
    /// <param name="command">The command to handle.</param>
    /// <param name="ct">Cancellation from the caller.</param>
    ValueTask<TResult> HandleAsync(TCommand command, CancellationToken ct);
}

/// <summary>Handles a query. There must be exactly one handler per query type.</summary>
/// <typeparam name="TQuery">The query type.</typeparam>
/// <typeparam name="TResult">The result type; must match the query's declared result.</typeparam>
public interface IQueryHandler<in TQuery, TResult>
    where TQuery : IQuery<TResult>
{
    /// <summary>Handles <paramref name="query"/>.</summary>
    /// <param name="query">The query to handle.</param>
    /// <param name="ct">Cancellation from the caller.</param>
    ValueTask<TResult> HandleAsync(TQuery query, CancellationToken ct);
}

/// <summary>Handles a stream query. There must be exactly one handler per stream query type.</summary>
/// <typeparam name="TQuery">The stream query type.</typeparam>
/// <typeparam name="TItem">The item type; must match the query's declared item.</typeparam>
public interface IStreamQueryHandler<in TQuery, TItem>
    where TQuery : IStreamQuery<TItem>
{
    /// <summary>Produces the items for <paramref name="query"/>. Mark <paramref name="ct"/> with <c>[EnumeratorCancellation]</c> in an iterator.</summary>
    /// <param name="query">The query to handle.</param>
    /// <param name="ct">Cancellation from the caller.</param>
    IAsyncEnumerable<TItem> HandleAsync(TQuery query, CancellationToken ct);
}

/// <summary>Handles an event. Any number of handlers may handle one event type.</summary>
/// <typeparam name="TEvent">The event type. A handler of a base type or interface also receives the derived events that the project of the handler can see: its own events and the public events of the Sinew assemblies it references.</typeparam>
public interface IEventHandler<in TEvent>
    where TEvent : IEvent
{
    /// <summary>Handles <paramref name="evt"/>.</summary>
    /// <param name="evt">The event to handle.</param>
    /// <param name="ct">Cancellation from the publisher.</param>
    ValueTask HandleAsync(TEvent evt, CancellationToken ct);
}
