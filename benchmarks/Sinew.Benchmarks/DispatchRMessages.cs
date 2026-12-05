using System.Threading;
using System.Threading.Tasks;
using DispatchR;
using DispatchR.Abstractions.Send;

namespace Sinew.Benchmarks;

// DispatchR (hasanxdev/DispatchR) builds the behavior chain at registration time: each behavior holds the next step
// in a property that the container sets, and the request type names its own response type.

public sealed class DispatchRGetProduct(string sku) : IRequest<DispatchRGetProduct, ValueTask<string>>
{
    public string Sku { get; } = sku;
}

public sealed class DispatchRGetProductHandler : IRequestHandler<DispatchRGetProduct, ValueTask<string>>
{
    public ValueTask<string> Handle(DispatchRGetProduct request, CancellationToken cancellationToken) => new(request.Sku);
}

public sealed class DispatchRGetProductWithBehaviors(string sku) : IRequest<DispatchRGetProductWithBehaviors, ValueTask<string>>, ITwoBehaviors
{
    public string Sku { get; } = sku;
}

public sealed class DispatchRGetProductWithBehaviorsHandler : IRequestHandler<DispatchRGetProductWithBehaviors, ValueTask<string>>
{
    public ValueTask<string> Handle(DispatchRGetProductWithBehaviors request, CancellationToken cancellationToken) => new(request.Sku);
}

public sealed class DispatchRPassThrough<TRequest, TResponse> : IPipelineBehavior<TRequest, ValueTask<TResponse>>
    where TRequest : class, IRequest<TRequest, ValueTask<TResponse>>, ITwoBehaviors
{
    public required IRequestHandler<TRequest, ValueTask<TResponse>> NextPipeline { get; set; }

    public ValueTask<TResponse> Handle(TRequest request, CancellationToken cancellationToken) =>
        NextPipeline.Handle(request, cancellationToken);
}

public sealed class DispatchRPassThroughToo<TRequest, TResponse> : IPipelineBehavior<TRequest, ValueTask<TResponse>>
    where TRequest : class, IRequest<TRequest, ValueTask<TResponse>>, ITwoBehaviors
{
    public required IRequestHandler<TRequest, ValueTask<TResponse>> NextPipeline { get; set; }

    public ValueTask<TResponse> Handle(TRequest request, CancellationToken cancellationToken) =>
        NextPipeline.Handle(request, cancellationToken);
}
