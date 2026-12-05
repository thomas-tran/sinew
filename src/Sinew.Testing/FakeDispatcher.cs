using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Testing;

/// <summary>
/// An <see cref="IDispatcher"/> for testing a handler on its own. It records what the handler dispatches and returns
/// the results you set up; nothing runs. By default a message without a set-up result returns <see langword="default"/>;
/// call <see cref="Strict"/> to make that an error.
/// </summary>
public sealed class FakeDispatcher : IDispatcher
{
    private readonly Dictionary<Type, Func<object, object?>> _results = [];
    private readonly MessageLog _log = new();
    private bool _strict;

    /// <summary>The commands and queries dispatched so far.</summary>
    public IReadOnlyList<object> Sent => _log.Sent;

    /// <summary>The events published so far.</summary>
    public IReadOnlyList<object> Published => _log.Published;

    /// <summary>Sets the result returned for messages of type <typeparamref name="TMessage"/>.</summary>
    /// <typeparam name="TMessage">The command or query type.</typeparam>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="result">Computes the result from the message.</param>
    /// <returns>This dispatcher, for chaining.</returns>
    public FakeDispatcher Returns<TMessage, TResult>(Func<TMessage, TResult> result)
        where TMessage : IMessage
    {
        ArgumentNullException.ThrowIfNull(result);
        _results[typeof(TMessage)] = message => result((TMessage)message);
        return this;
    }

    /// <summary>Sets the items returned for stream queries of type <typeparamref name="TQuery"/>.</summary>
    /// <typeparam name="TQuery">The stream query type.</typeparam>
    /// <typeparam name="TItem">The item type.</typeparam>
    /// <param name="items">Computes the items from the query.</param>
    /// <returns>This dispatcher, for chaining.</returns>
    public FakeDispatcher ReturnsStream<TQuery, TItem>(Func<TQuery, IEnumerable<TItem>> items)
        where TQuery : IStreamQuery<TItem>
    {
        ArgumentNullException.ThrowIfNull(items);
        _results[typeof(TQuery)] = query => items((TQuery)query);
        return this;
    }

    /// <summary>
    /// Makes a command or query that returns a result, and has none set up, throw instead of returning <see langword="default"/>.
    /// A missing set-up then fails the test where it is dispatched, not later as a null. A command without a result is unaffected.
    /// </summary>
    /// <returns>This dispatcher, for chaining.</returns>
    public FakeDispatcher Strict()
    {
        _strict = true;
        return this;
    }

    /// <inheritdoc />
    public ValueTask<TResult> SendAsync<TResult>(ICommand<TResult> command, CancellationToken ct = default) => new(Record<TResult>(command));

    /// <inheritdoc />
    public ValueTask SendAsync(ICommand command, CancellationToken ct = default)
    {
        Record<Unit>(command);
        return default;
    }

    /// <inheritdoc />
    public ValueTask<TResult> SendAsync<TResult>(IQuery<TResult> query, CancellationToken ct = default) => new(Record<TResult>(query));

    /// <inheritdoc />
    public ValueTask<DispatchResult<TResult>> TrySendAsync<TResult>(ICommand<TResult> command, CancellationToken ct = default) =>
        new(new DispatchResult<TResult>(Record<TResult>(command)));

    /// <inheritdoc />
    public ValueTask<DispatchResult<Unit>> TrySendAsync(ICommand command, CancellationToken ct = default) =>
        new(new DispatchResult<Unit>(Record<Unit>(command)));

    /// <inheritdoc />
    public ValueTask<DispatchResult<TResult>> TrySendAsync<TResult>(IQuery<TResult> query, CancellationToken ct = default) =>
        new(new DispatchResult<TResult>(Record<TResult>(query)));

    /// <inheritdoc />
    /// <remarks>Records the query when the call is made, not when the caller enumerates, so a test that never enumerates still sees it.</remarks>
    public IAsyncEnumerable<TItem> StreamAsync<TItem>(IStreamQuery<TItem> query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        _log.RecordSent(query);
        if (_results.TryGetValue(query.GetType(), out var items))
        {
            return ((IEnumerable<TItem>)items(query)!).ToAsyncEnumerable();
        }

        if (_strict)
        {
            throw new InvalidOperationException(
                $"No items are set up for {query.GetType().Name}. Call ReturnsStream<{query.GetType().Name}, {typeof(TItem).Name}>(...) before it is dispatched.");
        }

        return Array.Empty<TItem>().ToAsyncEnumerable();
    }

    /// <inheritdoc />
    public ValueTask PublishAsync<TEvent>(TEvent evt, CancellationToken ct = default)
        where TEvent : IEvent
    {
        _log.RecordPublished(evt);
        return default;
    }

    private TResult Record<TResult>(object message)
    {
        _log.RecordSent(message);
        if (_results.TryGetValue(message.GetType(), out var result))
        {
            return (TResult)result(message)!;
        }

        if (_strict && typeof(TResult) != typeof(Unit))
        {
            throw new InvalidOperationException(
                $"No result is set up for {message.GetType().Name}. Call Returns<{message.GetType().Name}, {typeof(TResult).Name}>(...) before it is dispatched.");
        }

        return default!;
    }
}
