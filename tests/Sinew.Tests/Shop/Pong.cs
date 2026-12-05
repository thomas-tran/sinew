using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Tests.Shop;

/// <summary>A route with two pass-through behaviors and nothing that allocates, for the allocation gate.</summary>
[Use(typeof(PassThroughA<,>), Order = 1)]
[Use(typeof(PassThroughB<,>), Order = 2)]
public sealed record Pong : IQuery<string>;

public sealed class PongHandler : IQueryHandler<Pong, string>
{
    public ValueTask<string> HandleAsync(Pong query, CancellationToken ct) => new("pong");
}

public sealed class PassThroughA<TMessage, TResult> : IBehavior<TMessage, TResult>
    where TMessage : IMessage
{
    public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) =>
        next.InvokeAsync(message, ct);
}

public sealed class PassThroughB<TMessage, TResult> : IBehavior<TMessage, TResult>
    where TMessage : IMessage
{
    public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) =>
        next.InvokeAsync(message, ct);
}
