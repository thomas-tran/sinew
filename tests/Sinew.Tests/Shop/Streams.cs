using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Tests.Shop;

/// <summary>A stream of stock counts, one per step, so tests can watch laziness, early exit and failure.</summary>
public sealed record WatchStock(string Sku, int Steps) : IStreamQuery<int>;

public sealed class WatchStockHandler(CallLog log) : IStreamQueryHandler<WatchStock, int>
{
    public async IAsyncEnumerable<int> HandleAsync(WatchStock query, [EnumeratorCancellation] CancellationToken ct)
    {
        log.Add("handler:start");
        try
        {
            for (var step = 1; step <= query.Steps; step++)
            {
                ct.ThrowIfCancellationRequested();
                if (query.Sku == "explode" && step == 2)
                {
                    throw new InvalidOperationException("feed broke");
                }

                await Task.Yield();
                yield return step;
            }
        }
        finally
        {
            log.Add("handler:end");
        }
    }
}

public sealed class WatchStockGuard(CallLog log) : IBeforeHandler<WatchStock>
{
    public ValueTask<HookResult> BeforeAsync(WatchStock message, CancellationToken ct)
    {
        log.Add("before");
        return new(message.Sku == "missing" ? HookResult.NotFound("No such SKU.") : HookResult.Continue);
    }
}

public sealed class WatchStockCleanup(CallLog log) : IFinallyHandler<WatchStock>
{
    public ValueTask FinallyAsync(WatchStock message, Exception? exception, CancellationToken ct)
    {
        log.Add("finally:" + (exception?.GetType().Name ?? "none"));
        return default;
    }
}

/// <summary>Rejects an empty SKU before any item is produced.</summary>
public sealed class WatchStockValidator : IValidator<WatchStock>
{
    public ValueTask<ValidationResult> ValidateAsync(WatchStock message, CancellationToken ct) =>
        new(string.IsNullOrEmpty(message.Sku) ? ValidationResult.Invalid("Sku", "Sku is required.") : ValidationResult.Valid);
}

/// <summary>Applied to the stock stream only, to show a stream behavior wrapping the handler's sequence.</summary>
[Use(typeof(DoubleItems<,>))]
public sealed record WatchStockDoubled(int Steps) : IStreamQuery<int>;

public sealed class WatchStockDoubledHandler : IStreamQueryHandler<WatchStockDoubled, int>
{
    public async IAsyncEnumerable<int> HandleAsync(WatchStockDoubled query, [EnumeratorCancellation] CancellationToken ct)
    {
        for (var step = 1; step <= query.Steps; step++)
        {
            await Task.Yield();
            yield return step;
        }
    }
}

public sealed class DoubleItems<TQuery, TItem>(CallLog log) : IStreamBehavior<TQuery, TItem>
    where TQuery : IStreamQuery<TItem>
{
    public async IAsyncEnumerable<TItem> HandleAsync(
        TQuery query,
        Func<TQuery, CancellationToken, IAsyncEnumerable<TItem>> next,
        [EnumeratorCancellation] CancellationToken ct)
    {
        log.Add("behavior:start");
        await foreach (var item in next(query, ct).WithCancellation(ct))
        {
            yield return item;
            yield return item;
        }

        log.Add("behavior:end");
    }
}

/// <summary>A protected stream, to show that access applies once before the first item.</summary>
[Access(Policy = "Stock.Watch", Callers = CallerKinds.User)]
public sealed record WatchRestrictedStock(int Steps) : IStreamQuery<int>;

public sealed class WatchRestrictedStockHandler : IStreamQueryHandler<WatchRestrictedStock, int>
{
    public async IAsyncEnumerable<int> HandleAsync(WatchRestrictedStock query, [EnumeratorCancellation] CancellationToken ct)
    {
        for (var step = 1; step <= query.Steps; step++)
        {
            await Task.Yield();
            yield return step;
        }
    }
}
