using System;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Sinew;

namespace Sinew.Benchmarks;

/// <summary>
/// Dispatch of one query inside one DI scope, which is what a request does. The direct call is the baseline, so the
/// ratio shows what dispatch adds; MediatR 12.5.0, the last Apache-2.0 release, is listed for comparison.
/// Run: dotnet run -c Release --project benchmarks/Sinew.Benchmarks -- --filter "*"
/// </summary>
[MemoryDiagnoser]
public class DispatchBenchmarks
{
    private ServiceProvider _provider = null!;
    private AsyncServiceScope _scope;
    private Sinew.IDispatcher _sinew = null!;
    private IMediator _mediatr = null!;

    // Messages are created once, outside the measured calls: building one is the caller's cost, not dispatch overhead,
    // and the JIT can skip the allocation in the direct call but not in the dispatchers.
    private readonly GetProduct _query = new("SKU-1");
    private readonly GetProductWithBehaviors _queryWithBehaviors = new("SKU-1");
    private readonly MediatrGetProduct _request = new("SKU-1");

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
            .BuildServiceProvider(validateScopes: true);
        _scope = _provider.CreateAsyncScope();
        _scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("benchmark"));
        _sinew = _scope.ServiceProvider.GetRequiredService<Sinew.IDispatcher>();
        _mediatr = _scope.ServiceProvider.GetRequiredService<IMediator>();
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

    [Benchmark(Description = "MediatR 12.5.0: request, two behaviors")]
    public Task<string> MediatrSendWithBehaviors() => _mediatr.Send(_request, CancellationToken.None);
}
