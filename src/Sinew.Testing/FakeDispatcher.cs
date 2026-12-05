using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Testing;

/// <summary>
/// An <see cref="IDispatcher"/> for testing a handler on its own. It records what the handler dispatches and returns
/// the results you set up; nothing runs. A message without a set-up result returns <see langword="default"/>.
/// </summary>
public sealed class FakeDispatcher : IDispatcher
{
    private readonly Dictionary<Type, Func<object, object?>> _results = [];
    private readonly MessageLog _log = new();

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
    public ValueTask PublishAsync<TEvent>(TEvent evt, CancellationToken ct = default)
        where TEvent : IEvent
    {
        _log.RecordPublished(evt);
        return default;
    }

    private TResult Record<TResult>(object message)
    {
        _log.RecordSent(message);
        return _results.TryGetValue(message.GetType(), out var result) ? (TResult)result(message)! : default!;
    }
}
