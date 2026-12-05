# Streaming

A stream query returns its result as a sequence of items that arrive over time, as an `IAsyncEnumerable<TItem>`. Use it when the caller benefits from seeing the first items before the last one exists: AI answers token by token, large exports row by row, or a live feed of stock levels during a flash sale. Streams run in-process and can be exposed over HTTP as Server-Sent Events with one line.

## Quick start

```csharp
public sealed record AskShoppingAssistant(string Question) : IStreamQuery<string>;

public sealed class AskShoppingAssistantHandler(IChatClient chat)
    : IStreamQueryHandler<AskShoppingAssistant, string>
{
    public async IAsyncEnumerable<string> HandleAsync(
        AskShoppingAssistant query, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var update in chat.GetStreamingResponseAsync(query.Question, cancellationToken: ct))
            yield return update.Text;
    }
}
```

```csharp
// In-process
await foreach (var token in dispatcher.StreamAsync(new AskShoppingAssistant("Which kettle boils fastest?"), ct))
    Console.Write(token);

// Over HTTP, as Server-Sent Events
app.MapStream<AskShoppingAssistant>("/assistant");
```

## How it works

`dispatcher.StreamAsync` returns an `IAsyncEnumerable<TItem>` immediately. Nothing runs until the caller starts enumerating. On the first `MoveNextAsync`:

1. The fixed pipeline stages run once: telemetry, admission, access, rate limit, validation, resource authorization, and any before hooks.
2. Stream behaviors wrap the handler's sequence, outermost first.
3. The handler's iterator starts and produces items one at a time.

Each item flows back through the stream behaviors to the caller. The stream ends when the handler's iterator completes, the caller stops enumerating, or the token is cancelled.

```mermaid
sequenceDiagram
    participant C as Caller
    participant P as Pipeline stages
    participant B as Stream behavior
    participant H as Handler
    C->>P: first MoveNextAsync
    P->>P: admission, access, validation (once)
    P->>B: HandleAsync(query, next)
    B->>H: next(query, ct)
    loop each item
        H-->>B: yield item
        B-->>C: yield item (maybe transformed)
    end
```

Stream queries have exactly one handler (SNW0002) and must have one (SNW0001). They are never routed to a transport and never transactional: a stream can take minutes, and holding a database transaction open that long is a reliability risk. Read with a short-lived query per page, or from a read replica.

## Writing stream handlers

### Mark the token with `[EnumeratorCancellation]`

`IAsyncEnumerable<T>` gets its cancellation token from two places: the argument to the handler and the token passed to `WithCancellation` by the consumer. `[EnumeratorCancellation]` makes the compiler combine them. Without it, a caller that cancels through `WithCancellation` (as the SSE binding does) does not stop your handler.

### Page through the database

```csharp
[Access(Policy = "Orders.Export")]
public sealed record ExportOrders(DateOnly From, DateOnly To) : IStreamQuery<OrderExportRow>;

public sealed class ExportOrdersHandler(IDbContextFactory<OrdersDb> dbs)
    : IStreamQueryHandler<ExportOrders, OrderExportRow>
{
    public async IAsyncEnumerable<OrderExportRow> HandleAsync(
        ExportOrders query, [EnumeratorCancellation] CancellationToken ct)
    {
        Guid? after = null;
        while (true)
        {
            await using var db = await dbs.CreateDbContextAsync(ct);   // short-lived context per page
            var page = await db.Orders
                .Where(o => o.PlacedOn >= query.From && o.PlacedOn <= query.To)
                .Where(o => after == null || o.Id.CompareTo(after.Value) > 0)
                .OrderBy(o => o.Id)
                .Take(500)
                .Select(o => new OrderExportRow(o.Id, o.CustomerId, o.Total, o.Status))
                .ToListAsync(ct);

            foreach (var row in page)
                yield return row;

            if (page.Count < 500) yield break;
            after = page[^1].Id;
        }
    }
}
```

A context per page releases the connection between pages, so a slow client does not pin a pooled connection for the whole export.

### Live feeds

A handler can stream until cancelled, for example stock levels for a flash-sale SKU fed by a `Channel<T>` that a `StockChanged` consumer writes to:

```csharp
public sealed record WatchStock(string Sku) : IStreamQuery<StockLevel>;

public sealed class WatchStockHandler(IStockFeed feed) : IStreamQueryHandler<WatchStock, StockLevel>
{
    public async IAsyncEnumerable<StockLevel> HandleAsync(WatchStock query, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var level in feed.SubscribeAsync(query.Sku, ct))
            yield return level;
    }
}
```

The feed's subscription channel must be bounded (`Channel.CreateBounded<T>` with `BoundedChannelFullMode.DropOldest` for stock levels, where only the latest value matters).

## Stream behaviors

`IStreamBehavior<TQuery, TItem>` wraps a stream the way `IBehavior<,>` wraps a request. It receives the query and a `next` delegate that returns the inner sequence, and returns its own sequence. It can filter, transform, count or stop items.

```csharp
// Log the time to first item and the item count for every stream
public sealed class StreamTiming<TQuery, TItem>(ILogger<StreamTiming<TQuery, TItem>> log)
    : IStreamBehavior<TQuery, TItem>
{
    public async IAsyncEnumerable<TItem> HandleAsync(
        TQuery query,
        Func<TQuery, CancellationToken, IAsyncEnumerable<TItem>> next,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var count = 0;
        await foreach (var item in next(query, ct).WithCancellation(ct))
        {
            if (count++ == 0)
                log.LogInformation("{Query} first item after {Ms} ms", typeof(TQuery).Name,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            yield return item;
        }
        log.LogInformation("{Query} streamed {Count} items", typeof(TQuery).Name, count);
    }
}
```

Stream behaviors are applied the same ways as other middleware: by generic constraint, `[Use(typeof(...))]`, `[assembly: ApplyBehavior(...)]` or `o.Behaviors.Add(...)`, and ordered by `Order`. Request behaviors (`IBehavior<,>`) are never woven into stream routes, and stream behaviors never into request routes. See [middleware](/guide/handlers/middleware).

Which hooks apply to streams:

| Middleware | Applies to stream queries |
|---|---|
| Validation, `IResourceAuthorizer<T>` | Yes, once before the first item |
| `IBeforeHandler<T>` | Yes, once before the first item; `HookResult.NotFound` and `Invalid` end the stream before it starts |
| `IAfterHandler<,>`, `IAfterCommit<,>` | No (there is no single result and no transaction) |
| `IFinallyHandler<T>` | Yes, when the stream completes, fails or is abandoned |
| Exception handlers and actions | Exception actions yes; exception handlers no (a fallback cannot replace items already sent) |

## Serving streams over HTTP

`MapStream<TQuery>` exposes a stream query as Server-Sent Events, built on ASP.NET Core's `TypedResults.ServerSentEvents`:

```csharp
[Access(Policy = "Storefront.Assistant", Callers = CallerKinds.User)]
public sealed record AskShoppingAssistant(string Question) : IStreamQuery<string>;

app.MapStream<AskShoppingAssistant>("/assistant");
```

The binding reads the query from the JSON request body, runs the pipeline, and writes each item as an SSE `data:` line, serialized with the message codec:

```bash
curl -N -X POST https://shop.example.com/assistant \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"question":"Which kettle boils fastest?"}'
```

```text
data: "The"

data: " Breville"

data: " Quick Boil"

event: end
data: {}
```

Like any bound route, a stream needs `[Access]` (SNW0101). Failures before the first item return a normal ProblemDetails response (401, 403, 400, 404, 503). A failure after the first item cannot change the status code, which is already sent; the binding writes an `event: error` frame with a ProblemDetails body and closes the stream. Browser clients use `EventSource` or `fetch` with a stream reader. See [HTTP bindings](/guide/http).

## Cancellation and back pressure

**Cancellation.** The token passed to the handler is cancelled when:

- the HTTP client disconnects (`HttpContext.RequestAborted`);
- the caller breaks out of `await foreach` or disposes the enumerator;
- the caller's deadline passes;
- `[Timeout]` elapses (the timeout covers the whole stream, not each item);
- the host shuts down.

When the caller breaks out of the loop, the compiler disposes the enumerator, which runs your iterator's `finally` blocks and `await using` disposals. Put cleanup there, not after the loop.

**Back pressure.** `IAsyncEnumerable<T>` is pull-based: the handler's iterator advances only when the caller asks for the next item. With SSE, each item is written and flushed before the next one is requested, so a slow client slows the handler down rather than filling memory. The framework adds no buffer between the handler and the caller.

Two places can still buffer:

- A source you read from (a chat client, a channel) may buffer internally. Bound it.
- A behavior that collects items (for example, to cache the full answer) holds them all in memory. Cap the count or size.

If a client is so slow that holding resources becomes a problem, add a stream behavior that cancels after an idle period or a maximum duration.

## Example: AI token streaming with a budget

The storefront chat streams the assistant's answer and caps cost with a token budget. The budget is a stream behavior applied only to queries that implement a marker interface.

```csharp
public interface IBudgetedPrompt { int MaxOutputTokens { get; } }

[Access(Policy = "Storefront.Assistant", Callers = CallerKinds.User)]
[Admission(Priority.BestEffort), RateLimit("per-user", PermitsPerSecond = 1)]
[Timeout(Seconds = 60)]
public sealed record AskShoppingAssistant(string Question) : IStreamQuery<string>, IBudgetedPrompt
{
    public int MaxOutputTokens => 800;
}

public sealed class AskShoppingAssistantHandler(IChatClient chat, ICatalogSearch catalog)
    : IStreamQueryHandler<AskShoppingAssistant, string>
{
    public async IAsyncEnumerable<string> HandleAsync(
        AskShoppingAssistant query, [EnumeratorCancellation] CancellationToken ct)
    {
        var products = await catalog.SearchAsync(query.Question, top: 5, ct);
        List<ChatMessage> messages =
        [
            new(ChatRole.System, "You are a shopping assistant. Recommend only products from this list:\n" +
                                  string.Join('\n', products.Select(p => $"{p.Sku}: {p.Name}, {p.Price:C}"))),
            new(ChatRole.User, query.Question),
        ];

        await foreach (var update in chat.GetStreamingResponseAsync(messages, cancellationToken: ct))
        {
            if (!string.IsNullOrEmpty(update.Text))
                yield return update.Text;
        }
    }
}

// Woven only into stream routes whose query implements IBudgetedPrompt
public sealed class TokenBudget<TQuery>(ITokenCounter tokens) : IStreamBehavior<TQuery, string>
    where TQuery : IBudgetedPrompt
{
    public async IAsyncEnumerable<string> HandleAsync(
        TQuery query,
        Func<TQuery, CancellationToken, IAsyncEnumerable<string>> next,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var used = 0;
        await foreach (var text in next(query, ct).WithCancellation(ct))
        {
            used += tokens.Count(text);
            yield return text;
            if (used >= query.MaxOutputTokens)
            {
                yield return " [answer truncated]";
                yield break;   // disposes the inner enumerator, which cancels the model call
            }
        }
    }
}
```

Points to notice:

- `[Admission(Priority.BestEffort)]` sheds the assistant first during a flash sale, before checkout is affected.
- The per-user rate limit and the budget together bound model cost per shopper.
- `yield break` in the behavior disposes the handler's enumerator, which cancels the chat client's request. The model stops generating, so you stop paying for tokens nobody reads.
- The handler sees only what it needs: the question and the catalog. Model rate limits and retries belong in `Microsoft.Extensions.AI` middleware on `IChatClient`; see [AI](/guide/ai).

## Limits

- Stream queries are in-process only. To stream between services, expose `MapStream` and call it over HTTP, or publish events.
- Streams are not transactional and cannot use `[Transactional]` or `[Idempotent]`.
- Errors after the first item cannot be turned into a different HTTP status code.
- `[Timeout]` applies to the whole stream. Live feeds that run indefinitely should have no timeout and rely on client disconnects.

## Testing

```csharp
[Fact]
public async Task Assistant_answer_is_capped_by_the_budget()
{
    await using var host = await TestHost.StartAsync(s =>
    {
        s.AddStorefrontModule();
        s.AddSingleton<IChatClient>(new FakeChatClient(tokens: Enumerable.Repeat("word ", 2_000)));
    });

    var items = await host.StreamAsync(new AskShoppingAssistant("Best kettle?"), caller: TestCaller.User(shopperId))
                          .ToListAsync();

    items.Last().Should().Be(" [answer truncated]");
}

[Fact]
public async Task Abandoning_the_stream_cancels_the_handler()
{
    await using var host = await TestHost.StartAsync(s => s.AddStorefrontModule());

    await foreach (var _ in host.StreamAsync(new AskShoppingAssistant("Hi"), caller: TestCaller.User(shopperId)))
        break;   // the handler's token is cancelled and its finally blocks run
}
```

`host.StreamAsync` runs the full pipeline, including access and admission, just as `host.SendAsync` does for requests.

## Related

- [Handlers](/guide/handlers/)
- [Middleware](/guide/handlers/middleware)
- [HTTP bindings](/guide/http)
- [AI](/guide/ai)
- [Admission](/guide/hyperscale/admission)
