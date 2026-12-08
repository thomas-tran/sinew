using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Tests.Shop;

// Telemetry listeners see every dispatch in the process, so TelemetryTests use routes that no other test dispatches.
// Sharing a route with another test would let that test's activity satisfy or break an assertion.

public sealed record MeasureStockLevel(string Sku) : IQuery<int>;

public sealed class MeasureStockLevelHandler : IQueryHandler<MeasureStockLevel, int>
{
    public ValueTask<int> HandleAsync(MeasureStockLevel query, CancellationToken ct) => new(1);
}

public sealed record ExplodeOnPurpose : ICommand;

public sealed class ExplodeOnPurposeHandler : ICommandHandler<ExplodeOnPurpose>
{
    public ValueTask HandleAsync(ExplodeOnPurpose command, CancellationToken ct) =>
        throw new InvalidOperationException("boom");
}

/// <summary>A stream used only by the telemetry tests, so parallel tests never add measurements to its route.</summary>
public sealed record MeasureStockFeed(string Sku) : IStreamQuery<int>;

public sealed class MeasureStockFeedHandler : IStreamQueryHandler<MeasureStockFeed, int>
{
    public async System.Collections.Generic.IAsyncEnumerable<int> HandleAsync(
        MeasureStockFeed query,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        yield return 1;
        yield return 2;
    }
}
