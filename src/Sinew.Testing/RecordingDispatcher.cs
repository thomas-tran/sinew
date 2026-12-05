using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Testing;

/// <summary>Forwards to the real dispatcher and records every message first, including those dispatched by handlers.</summary>
internal sealed class RecordingDispatcher(IDispatcher inner, MessageLog log) : IDispatcher
{
    public ValueTask<TResult> SendAsync<TResult>(ICommand<TResult> command, CancellationToken ct = default)
    {
        log.RecordSent(command);
        return inner.SendAsync(command, ct);
    }

    public ValueTask SendAsync(ICommand command, CancellationToken ct = default)
    {
        log.RecordSent(command);
        return inner.SendAsync(command, ct);
    }

    public ValueTask<TResult> SendAsync<TResult>(IQuery<TResult> query, CancellationToken ct = default)
    {
        log.RecordSent(query);
        return inner.SendAsync(query, ct);
    }

    public ValueTask<DispatchResult<TResult>> TrySendAsync<TResult>(ICommand<TResult> command, CancellationToken ct = default)
    {
        log.RecordSent(command);
        return inner.TrySendAsync(command, ct);
    }

    public ValueTask<DispatchResult<Unit>> TrySendAsync(ICommand command, CancellationToken ct = default)
    {
        log.RecordSent(command);
        return inner.TrySendAsync(command, ct);
    }

    public ValueTask<DispatchResult<TResult>> TrySendAsync<TResult>(IQuery<TResult> query, CancellationToken ct = default)
    {
        log.RecordSent(query);
        return inner.TrySendAsync(query, ct);
    }

    public IAsyncEnumerable<TItem> StreamAsync<TItem>(IStreamQuery<TItem> query, CancellationToken ct = default)
    {
        log.RecordSent(query);
        return inner.StreamAsync(query, ct);
    }

    public ValueTask PublishAsync<TEvent>(TEvent evt, CancellationToken ct = default)
        where TEvent : IEvent
    {
        log.RecordPublished(evt);
        return inner.PublishAsync(evt, ct);
    }
}
