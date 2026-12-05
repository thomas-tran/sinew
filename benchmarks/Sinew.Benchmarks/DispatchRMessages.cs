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

public sealed class DispatchRGetProductWithBehaviors(string sku) : IRequest<DispatchRGetProductWithBehaviors, ValueTask<string>>
{
    public string Sku { get; } = sku;
}

public sealed class DispatchRGetProductWithBehaviorsHandler : IRequestHandler<DispatchRGetProductWithBehaviors, ValueTask<string>>
{
    public ValueTask<string> Handle(DispatchRGetProductWithBehaviors request, CancellationToken cancellationToken) => new(request.Sku);
}

// DispatchR constructs open generic behaviors with MakeGenericType and does not check constraints, so a behavior that
// applies to one message only has to be closed over it.
public sealed class DispatchRPassThrough : IPipelineBehavior<DispatchRGetProductWithBehaviors, ValueTask<string>>
{
    public required IRequestHandler<DispatchRGetProductWithBehaviors, ValueTask<string>> NextPipeline { get; set; }

    public ValueTask<string> Handle(DispatchRGetProductWithBehaviors request, CancellationToken cancellationToken) =>
        NextPipeline.Handle(request, cancellationToken);
}

public sealed class DispatchRPassThroughToo : IPipelineBehavior<DispatchRGetProductWithBehaviors, ValueTask<string>>
{
    public required IRequestHandler<DispatchRGetProductWithBehaviors, ValueTask<string>> NextPipeline { get; set; }

    public ValueTask<string> Handle(DispatchRGetProductWithBehaviors request, CancellationToken cancellationToken) =>
        NextPipeline.Handle(request, cancellationToken);
}
