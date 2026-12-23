using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Infrastructure;

namespace Sinew.Testing;

/// <summary>
/// Forwards to the real dispatcher and records every message first, including those dispatched by handlers. It forwards the internal
/// interfaces of the real dispatcher too, because <c>AddSinew</c> resolves them from the registered <see cref="IDispatcher"/>.
/// </summary>
internal sealed class RecordingDispatcher(Dispatcher inner, MessageLog log) : IDispatcher, ILocalEventDelivery, IAccessCheck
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

    ValueTask ILocalEventDelivery.DeliverAsync(IEvent evt, CancellationToken ct) =>
        ((ILocalEventDelivery)inner).DeliverAsync(evt, ct);

    ValueTask ILocalEventDelivery.RequireAccessAsync(RouteDescriptor route, CancellationToken ct) =>
        ((ILocalEventDelivery)inner).RequireAccessAsync(route, ct);

    ValueTask<DispatchProblem?> IAccessCheck.CheckAccessAsync(IMessage message, CancellationToken ct) =>
        ((IAccessCheck)inner).CheckAccessAsync(message, ct);
}
