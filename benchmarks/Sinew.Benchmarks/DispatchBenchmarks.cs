using System;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using DispatchR.Extensions;
using Sinew;
using DispatchRMediator = DispatchR.IMediator;
using MediatorMediator = Mediator.IMediator;

namespace Sinew.Benchmarks;

/// <summary>
/// Dispatch of one query inside one DI scope, which is what a request does. The direct call is the baseline, so the
/// ratio shows what dispatch adds. The other libraries are listed for comparison: MediatR 12.5.0 (the last Apache-2.0
/// release), Mediator 3.0.2 (source generated) and DispatchR 2.3.1. Each runs the same query with no behaviors and with
/// two pass-through behaviors, resolved from the same scope. See benchmarks/baselines/README.md for how to run it.
/// Run: dotnet run -c Release --project benchmarks/Sinew.Benchmarks -- --filter "*DispatchBenchmarks*" --memory
/// </summary>
[MemoryDiagnoser]
public class DispatchBenchmarks
{
    private ServiceProvider _provider = null!;
    private AsyncServiceScope _scope;
    private Sinew.IDispatcher _sinew = null!;
    private IMediator _mediatr = null!;
    private MediatorMediator _mediator = null!;
    private DispatchRMediator _dispatchR = null!;

    // Messages are created once, outside the measured calls: building one is the caller's cost, not dispatch overhead,
    // and the JIT can skip the allocation in the direct call but not in the dispatchers.
    private readonly GetProduct _query = new("SKU-1");
    private readonly GetProductWithBehaviors _queryWithBehaviors = new("SKU-1");
    private readonly MediatrGetProduct _mediatrQuery = new("SKU-1");
    private readonly MediatrGetProductWithBehaviors _mediatrQueryWithBehaviors = new("SKU-1");
    private readonly MediatorGetProduct _mediatorQuery = new("SKU-1");
    private readonly MediatorGetProductWithBehaviors _mediatorQueryWithBehaviors = new("SKU-1");
    private readonly DispatchRGetProduct _dispatchRQuery = new("SKU-1");
    private readonly DispatchRGetProductWithBehaviors _dispatchRQueryWithBehaviors = new("SKU-1");

    [GlobalSetup]
    public void Setup()
    {
        _provider = new ServiceCollection()
            .AddSinew()
            .AddBenchmarksModule()
            .AddMediatR(c =>
            {
                c.RegisterServicesFromAssemblyContaining<DispatchBenchmarks>();
                c.AddOpenBehavior(typeof(MediatrPassThrough<,>));
                c.AddOpenBehavior(typeof(MediatrPassThroughToo<,>));
            })
            .AddMediator(o =>
            {
                // Scoped, like the other libraries here, so one scope resolves handlers and behaviors the way a request
                // does. Mediator's default is Singleton and its documentation recommends it; that would be faster.
                o.ServiceLifetime = ServiceLifetime.Scoped;
                o.PipelineBehaviors = [typeof(MediatorPassThrough<,>), typeof(MediatorPassThroughToo<,>)];
            })
            .AddDispatchR(o =>
            {
                o.Assemblies.Add(typeof(DispatchBenchmarks).Assembly);
                o.PipelineOrder = [typeof(DispatchRPassThrough), typeof(DispatchRPassThroughToo)];
            })
            .BuildServiceProvider(validateScopes: true);
        _scope = _provider.CreateAsyncScope();
        _scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("benchmark"));
        _sinew = _scope.ServiceProvider.GetRequiredService<Sinew.IDispatcher>();
        _mediatr = _scope.ServiceProvider.GetRequiredService<IMediator>();
        _mediator = _scope.ServiceProvider.GetRequiredService<MediatorMediator>();
        _dispatchR = _scope.ServiceProvider.GetRequiredService<DispatchRMediator>();
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }

    [Benchmark(Baseline = true, Description = "Direct: DI-resolved handler call")]
    public ValueTask<string> DirectCall() =>
        _scope.ServiceProvider.GetRequiredService<GetProductHandler>().HandleAsync(_query, CancellationToken.None);

    [Benchmark(Description = "Sinew: query, no behaviors")]
    public ValueTask<string> SinewSend() => _sinew.SendAsync(_query, CancellationToken.None);

    [Benchmark(Description = "Sinew: query, two behaviors")]
    public ValueTask<string> SinewSendWithBehaviors() => _sinew.SendAsync(_queryWithBehaviors, CancellationToken.None);

    [Benchmark(Description = "MediatR 12.5.0: request, no behaviors")]
    public Task<string> MediatrSend() => _mediatr.Send(_mediatrQuery, CancellationToken.None);

    [Benchmark(Description = "MediatR 12.5.0: request, two behaviors")]
    public Task<string> MediatrSendWithBehaviors() => _mediatr.Send(_mediatrQueryWithBehaviors, CancellationToken.None);

    [Benchmark(Description = "Mediator 3.0.2: request, no behaviors")]
    public ValueTask<string> MediatorSend() => _mediator.Send(_mediatorQuery, CancellationToken.None);

    [Benchmark(Description = "Mediator 3.0.2: request, two behaviors")]
    public ValueTask<string> MediatorSendWithBehaviors() => _mediator.Send(_mediatorQueryWithBehaviors, CancellationToken.None);

    [Benchmark(Description = "DispatchR 2.3.1: request, no behaviors")]
    public ValueTask<string> DispatchRSend() => _dispatchR.Send(_dispatchRQuery, CancellationToken.None);

    [Benchmark(Description = "DispatchR 2.3.1: request, two behaviors")]
    public ValueTask<string> DispatchRSendWithBehaviors() => _dispatchR.Send(_dispatchRQueryWithBehaviors, CancellationToken.None);
}
