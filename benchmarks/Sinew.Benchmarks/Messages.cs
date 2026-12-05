using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Sinew;

namespace Sinew.Benchmarks;

// The same query once per library (see also MediatorMessages.cs and DispatchRMessages.cs), so every library runs the
// same handler body and the same pipeline shape. A library registers its behaviors for every message in the assembly,
// so the two-behavior messages carry this marker and the behaviors are constrained to it: the plain message then
// dispatches with no behaviors in the same container.
public interface ITwoBehaviors;

public sealed record GetProduct(string Sku) : Sinew.IQuery<string>;

public sealed class GetProductHandler : Sinew.IQueryHandler<GetProduct, string>
{
    public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
}

[Use(typeof(PassThrough<,>), Order = 1)]
[Use(typeof(PassThroughToo<,>), Order = 2)]
public sealed record GetProductWithBehaviors(string Sku) : Sinew.IQuery<string>;

public sealed class GetProductWithBehaviorsHandler : Sinew.IQueryHandler<GetProductWithBehaviors, string>
{
    public ValueTask<string> HandleAsync(GetProductWithBehaviors query, CancellationToken ct) => new(query.Sku);
}

public sealed class PassThrough<TMessage, TResult> : Sinew.IBehavior<TMessage, TResult>
    where TMessage : Sinew.IMessage
{
    public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) =>
        next.InvokeAsync(message, ct);
}

public sealed class PassThroughToo<TMessage, TResult> : Sinew.IBehavior<TMessage, TResult>
    where TMessage : Sinew.IMessage
{
    public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) =>
        next.InvokeAsync(message, ct);
}

public sealed record MediatrGetProduct(string Sku) : IRequest<string>;

public sealed class MediatrGetProductHandler : IRequestHandler<MediatrGetProduct, string>
{
    public Task<string> Handle(MediatrGetProduct request, CancellationToken cancellationToken) => Task.FromResult(request.Sku);
}

public sealed record MediatrGetProductWithBehaviors(string Sku) : IRequest<string>, ITwoBehaviors;

public sealed class MediatrGetProductWithBehaviorsHandler : IRequestHandler<MediatrGetProductWithBehaviors, string>
{
    public Task<string> Handle(MediatrGetProductWithBehaviors request, CancellationToken cancellationToken) => Task.FromResult(request.Sku);
}

public sealed class MediatrPassThrough<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull, ITwoBehaviors
{
    public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken) => next(cancellationToken);
}

public sealed class MediatrPassThroughToo<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull, ITwoBehaviors
{
    public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken) => next(cancellationToken);
}
