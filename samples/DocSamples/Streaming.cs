using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Sinew;

namespace DocSamples.Streaming;

public sealed record Product(string Sku, string Name, decimal Price);

public sealed class Catalogue
{
    private readonly Product[] _products =
    [
        new("KETTLE-01", "Quick Boil kettle", 49.00m),
        new("KETTLE-02", "Glass kettle", 59.00m),
        new("LAMP-01", "Desk lamp", 29.99m),
    ];

    public bool Exists(string sku) => _products.Any(p => p.Sku == sku);

    public IReadOnlyList<Product> Search(string term, int top) =>
        [.. _products.Where(p => p.Name.Contains(term, StringComparison.OrdinalIgnoreCase)).Take(top)];
}

// #region quick-start
public sealed record SearchProducts(string Term) : IStreamQuery<Product>;

public sealed class SearchProductsHandler(Catalogue catalogue) : IStreamQueryHandler<SearchProducts, Product>
{
    public async IAsyncEnumerable<Product> HandleAsync(SearchProducts query, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var product in catalogue.Search(query.Term, top: 100))
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();   // stands in for a database or search-index read
            yield return product;
        }
    }
}
// #endregion quick-start

public static class SearchPage
{
    // #region quick-start-caller
    public static async Task<List<string>> ListNamesAsync(IDispatcher dispatcher, string term, CancellationToken ct)
    {
        var names = new List<string>();
        await foreach (var product in dispatcher.StreamAsync(new SearchProducts(term), ct))
        {
            names.Add(product.Name);
        }

        return names;
    }
    // #endregion quick-start-caller
}

// #region export
public sealed record OrderExportRow(Guid OrderId, string CustomerId, decimal Total);

/// <summary>Reads orders a page at a time, ordered by ID. A real store would query a database.</summary>
public interface IOrderStore
{
    ValueTask<IReadOnlyList<OrderExportRow>> PageAsync(Guid? after, int take, CancellationToken ct);
}

public sealed record ExportOrders(string CustomerPrefix) : IStreamQuery<OrderExportRow>;

public sealed class ExportOrdersHandler(IOrderStore orders) : IStreamQueryHandler<ExportOrders, OrderExportRow>
{
    private const int PageSize = 500;

    public async IAsyncEnumerable<OrderExportRow> HandleAsync(ExportOrders query, [EnumeratorCancellation] CancellationToken ct)
    {
        Guid? after = null;
        while (true)
        {
            var page = await orders.PageAsync(after, PageSize, ct);   // one short read per page

            foreach (var row in page.Where(r => r.CustomerId.StartsWith(query.CustomerPrefix, StringComparison.Ordinal)))
            {
                yield return row;
            }

            if (page.Count < PageSize)
            {
                yield break;
            }

            after = page[^1].OrderId;
        }
    }
}
// #endregion export

// #region live-feed
public sealed record StockLevel(string Sku, int Available);

public sealed class StockFeed
{
    private readonly ConcurrentDictionary<string, Channel<StockLevel>> _channels = new(StringComparer.Ordinal);

    // Bounded, and the oldest level is dropped when the reader is slow: only the latest value matters
    private Channel<StockLevel> For(string sku) =>
        _channels.GetOrAdd(sku, _ => Channel.CreateBounded<StockLevel>(
            new BoundedChannelOptions(16) { FullMode = BoundedChannelFullMode.DropOldest }));

    public void Publish(StockLevel level) => For(level.Sku).Writer.TryWrite(level);

    public void Complete(string sku) => For(sku).Writer.TryComplete();

    public IAsyncEnumerable<StockLevel> SubscribeAsync(string sku, CancellationToken ct) => For(sku).Reader.ReadAllAsync(ct);
}

public sealed record WatchStock(string Sku) : IStreamQuery<StockLevel>;

public sealed class WatchStockHandler(StockFeed feed) : IStreamQueryHandler<WatchStock, StockLevel>
{
    public async IAsyncEnumerable<StockLevel> HandleAsync(WatchStock query, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var level in feed.SubscribeAsync(query.Sku, ct))
        {
            yield return level;
        }
    }
}
// #endregion live-feed

// #region hooks
public sealed class StreamLog
{
    private readonly ConcurrentQueue<string> _entries = new();

    public IReadOnlyCollection<string> Entries => _entries;

    public void Add(string entry) => _entries.Enqueue(entry);
}

// Runs once, before the first item. NotFound ends the stream before it starts
public sealed class SkuMustExist(Catalogue catalogue) : IBeforeHandler<WatchStock>
{
    public ValueTask<HookResult> BeforeAsync(WatchStock query, CancellationToken ct) =>
        new(catalogue.Exists(query.Sku) ? HookResult.Continue : HookResult.NotFound($"Product {query.Sku}"));
}

public sealed class WatchStockValidator : IValidator<WatchStock>
{
    public ValueTask<ValidationResult> ValidateAsync(WatchStock message, CancellationToken ct) =>
        new(string.IsNullOrWhiteSpace(message.Sku)
            ? ValidationResult.Invalid(nameof(WatchStock.Sku), "Sku is required.")
            : ValidationResult.Valid);
}

// Runs when the stream completes, fails or is abandoned by the caller
public sealed class LogWatchEnded(StreamLog log) : IFinallyHandler<WatchStock>
{
    public ValueTask FinallyAsync(WatchStock query, Exception? exception, CancellationToken ct)
    {
        log.Add($"watch-ended:{query.Sku}:{exception?.GetType().Name ?? "none"}");
        return default;
    }
}
// #endregion hooks

// #region stream-behavior
public sealed class StreamStats
{
    private readonly ConcurrentQueue<(string Query, TimeSpan TimeToFirstItem, int Items)> _entries = new();

    public IReadOnlyCollection<(string Query, TimeSpan TimeToFirstItem, int Items)> Entries => _entries;

    public void Add(string query, TimeSpan timeToFirstItem, int items) => _entries.Enqueue((query, timeToFirstItem, items));
}

// Record the time to the first item and the item count of a stream
public sealed class StreamTiming<TQuery, TItem>(TimeProvider clock, StreamStats stats) : IStreamBehavior<TQuery, TItem>
    where TQuery : IStreamQuery<TItem>
{
    public async IAsyncEnumerable<TItem> HandleAsync(
        TQuery query,
        Func<TQuery, CancellationToken, IAsyncEnumerable<TItem>> next,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var started = clock.GetTimestamp();
        var firstItem = TimeSpan.Zero;
        var count = 0;
        try
        {
            await foreach (var item in next(query, ct).WithCancellation(ct))
            {
                if (count++ == 0)
                {
                    firstItem = clock.GetElapsedTime(started);
                }

                yield return item;
            }
        }
        finally
        {
            stats.Add(typeof(TQuery).Name, firstItem, count);
        }
    }
}

[Use(typeof(StreamTiming<,>))]
public sealed record ListRecentOrders(int Count) : IStreamQuery<OrderExportRow>;

public sealed class ListRecentOrdersHandler(IOrderStore orders) : IStreamQueryHandler<ListRecentOrders, OrderExportRow>
{
    public async IAsyncEnumerable<OrderExportRow> HandleAsync(ListRecentOrders query, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var row in await orders.PageAsync(after: null, query.Count, ct))
        {
            yield return row;
        }
    }
}
// #endregion stream-behavior

// #region assistant
/// <summary>The model behind the assistant. In production this is an <c>IChatClient</c> from Microsoft.Extensions.AI.</summary>
public interface IAssistantModel
{
    IAsyncEnumerable<string> StreamAnswerAsync(string prompt, CancellationToken ct);
}

public interface IBudgetedPrompt : IMessage
{
    int MaxOutputTokens { get; }
}

[Access(Policy = "Storefront.Assistant", Callers = CallerKinds.User)]
[Use(typeof(TokenBudget<,>))]   // woven only into stream routes whose query implements IBudgetedPrompt
public sealed record AskShoppingAssistant(string Question) : IStreamQuery<string>, IBudgetedPrompt
{
    public int MaxOutputTokens => 800;
}

public sealed class AskShoppingAssistantHandler(IAssistantModel model, Catalogue catalogue)
    : IStreamQueryHandler<AskShoppingAssistant, string>
{
    public async IAsyncEnumerable<string> HandleAsync(AskShoppingAssistant query, [EnumeratorCancellation] CancellationToken ct)
    {
        var products = catalogue.Search("kettle", top: 5);
        var prompt = "Recommend only products from this list:\n"
            + string.Join('\n', products.Select(p => $"{p.Sku}: {p.Name}, {p.Price:F2}"))
            + "\nQuestion: " + query.Question;

        await foreach (var text in model.StreamAnswerAsync(prompt, ct).WithCancellation(ct))
        {
            if (!string.IsNullOrEmpty(text))
            {
                yield return text;
            }
        }
    }
}

// Counts items as tokens and stops the stream at the budget
public sealed class TokenBudget<TQuery, TItem> : IStreamBehavior<TQuery, TItem>
    where TQuery : IStreamQuery<TItem>, IBudgetedPrompt
{
    public async IAsyncEnumerable<TItem> HandleAsync(
        TQuery query,
        Func<TQuery, CancellationToken, IAsyncEnumerable<TItem>> next,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var used = 0;
        await foreach (var item in next(query, ct).WithCancellation(ct))
        {
            yield return item;
            if (++used >= query.MaxOutputTokens)
            {
                yield break;   // disposes the inner enumerator, which ends the handler and its model call
            }
        }
    }
}
// #endregion assistant

public sealed class AllowStorefrontPolicies : IAccessPolicyEvaluator
{
    public ValueTask<AccessDecision> EvaluateAsync(string policy, ICallerContext caller, CancellationToken ct) =>
        new(policy == "Storefront.Assistant" ? AccessDecision.Allow : AccessDecision.Deny("policy-not-granted"));
}
