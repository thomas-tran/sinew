using System.Threading;
using System.Threading.Tasks;
using Mediator;

namespace Sinew.Benchmarks;

// Mediator (martinothamar/Mediator) generates its dispatcher at compile time from these types. Handlers return
// ValueTask and a behavior receives a delegate, so the shape matches Sinew's rather than MediatR's.

public sealed record MediatorGetProduct(string Sku) : IRequest<string>;

public sealed class MediatorGetProductHandler : IRequestHandler<MediatorGetProduct, string>
{
    public ValueTask<string> Handle(MediatorGetProduct request, CancellationToken cancellationToken) => new(request.Sku);
}

public sealed record MediatorGetProductWithBehaviors(string Sku) : IRequest<string>, ITwoBehaviors;

public sealed class MediatorGetProductWithBehaviorsHandler : IRequestHandler<MediatorGetProductWithBehaviors, string>
{
    public ValueTask<string> Handle(MediatorGetProductWithBehaviors request, CancellationToken cancellationToken) => new(request.Sku);
}

public sealed class MediatorPassThrough<TMessage, TResponse> : IPipelineBehavior<TMessage, TResponse>
    where TMessage : global::Mediator.IMessage, ITwoBehaviors
{
    public ValueTask<TResponse> Handle(TMessage message, MessageHandlerDelegate<TMessage, TResponse> next, CancellationToken cancellationToken) =>
        next(message, cancellationToken);
}

public sealed class MediatorPassThroughToo<TMessage, TResponse> : IPipelineBehavior<TMessage, TResponse>
    where TMessage : global::Mediator.IMessage, ITwoBehaviors
{
    public ValueTask<TResponse> Handle(TMessage message, MessageHandlerDelegate<TMessage, TResponse> next, CancellationToken cancellationToken) =>
        next(message, cancellationToken);
}
