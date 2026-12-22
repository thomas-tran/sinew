---
title: Idempotency receipts
description: Use IdempotentExecutor or the Idempotency-Key header so a repeated keyed request returns the stored result and does not run the work again.
type: guide
area: durability
verified: 5457b84
---

# Idempotency receipts

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: the in-memory store, PostgreSQL 17.6 in Docker and SQL Server on LocalDB. Receipts are opt-in: nothing is idempotent until you call the executor or add `.WithIdempotency()` to a route. Not verified: Native AOT of the HTTP route, the cost of a keyed request (no benchmark), clock skew between instances. Not built: `[Idempotent]`. Decision record: [ADR M5](/adr/M5-scheduling-and-idempotency).
:::

A receipt records that a keyed operation ran and what it returned. A repeat with the same key and the same request gets the stored result and does not run the work again. This page covers the two entry points: `IdempotentExecutor` for handlers, and the `Idempotency-Key` header on a mapped HTTP command. The other layers (consumer inbox, producer IDs, downstream keys, sagas, replay) are in [idempotency, end to end](/guide/durability/idempotency).

## Prerequisites

- `AddSinewMessaging` with a store that implements `IReceiptTransaction` (the in-memory, PostgreSQL and EF Core stores do).
- For HTTP: `Sinew.AspNetCore` and a route made with `MapCommand`.

## Steps

1. Choose a scope and take the key from the client (one key per attempt, reused on every retry).
2. Call `IdempotentExecutor` in a handler, or add `.WithIdempotency()` to the route.
3. Choose a window longer than the longest retry a client can make.

## In a handler

`IdempotentExecutor` is registered by `AddSinewMessaging`. You give it a scope (what the key is unique within, such as the command name), the caller's key, the request and the work. The sample handler opens its own database transaction, joins the store to it, and lets the executor join the same transaction, so the receipt, the order row, the staged event and the scheduled reminder commit together or not at all.

<<< @/../samples/OutboxShop/Scheduling.cs#place-order-once-handler{csharp}

What the executor returns, as `IdempotencyStatus`:

| Status | Meaning |
|---|---|
| `Executed` | First time. The work ran and its result was stored |
| `Replayed` | The key committed before with the same request. The stored result is returned and the work did not run |
| `RequestMismatch` | The key was used before for a different request. Nothing ran |
| `InProgress` | Another request with the key did not finish within `ConcurrentWait`. Nothing ran |
| `Declined` | The work returned no result and was rolled back (low-level form only) |

The receipt key is the caller's tenant, your scope and the key, as text. A key is not a message ID and does not have to be a GUID.

### Owned and joined transactions

| | No transaction current | A transaction current (`StoreTransactionAccessor.Use`) |
|---|---|---|
| Transaction | The executor opens one, makes it current for the work and commits it | The executor joins it. The owner commits |
| Work throws | Rolled back, so the key is free and a retry runs | The owner must roll back. A receipt that was claimed and never completed would otherwise commit |
| Duplicate while the first runs | Waits up to `ConcurrentWait`, then `InProgress` | Waits with no time limit, because cancelling a statement can abort the owner's whole transaction in PostgreSQL. On SQL Server the wait ends with an error after 30 seconds |
| `Declined` | Rolls back, the key stays free | Throws `InvalidOperationException`: the executor cannot roll back what it does not own. Throw from the work instead |

### How requests and results are stored

The store keeps bytes it never interprets. The low-level `ExecuteAsync(scope, key, requestHash, work, window, ct)` takes the request hash and returns the result bytes: you choose the format. The typed form `ExecuteAsync<TRequest, TResult>(..., requestInfo, resultInfo)` hashes the request with SHA-256 over its source-generated JSON, and stores the result as JSON. Hashing the typed request, not the wire bytes, means whitespace and property order in a retry do not count as a different request.

A result that cannot be deserialized after a type change fails at replay. A result stored with one version of the type and read by another is the caller's compatibility problem, as with any stored JSON.

### Crash and retry

Each row has an automated test, on the in-memory store, and on PostgreSQL where marked.

| Failure | Outcome |
|---|---|
| The work throws | Nothing is stored. A retry with the key runs the work |
| The commit fails after the work ran | The work, its staged events and the receipt roll back together. A retry runs the work (PostgreSQL covers a failing work; the commit failure is injected in memory) |
| The commit succeeded but the caller never saw the result | The retry finds the receipt and returns the stored result |
| Two requests with one key at once | The second waits for the first to end. After a commit it replays; after a rollback it runs the work. The work ran once in 50 rounds of 8 concurrent callers, and in 20 rounds of 6 callers across two processes (PostgreSQL) |
| A duplicate outwaits `ConcurrentWait` | `InProgress`; the first request is unaffected |
| A process restarts between the first request and the retry | The receipt is in the store; the retry replays it (PostgreSQL) |

## On an HTTP route

<<< @/../samples/DocSamples/HttpIdempotency.cs#idempotent-route{csharp}

`WithIdempotency` is on the builder `MapCommand` returns. `requireKey` answers 400 when the header is missing; `window` overrides the receipt lifetime for the route. A route without it ignores the `Idempotency-Key` header. There is no `[Idempotent]` attribute.

| Request | Response |
|---|---|
| No key, key not required | Runs normally. No receipt |
| No key, key required | 400 with the field `Idempotency-Key` |
| Header sent twice, or a key over 255 characters, or one with spaces, control or non-ASCII characters | 400 |
| First request with the key | Runs the handler. The response is the stored response |
| Same key, same request, after the first committed | The stored status, content type and body, with `Idempotent-Replayed: true`. The handler does not run |
| Same key, different request | 409 ProblemDetails. The handler does not run |
| Same key while the first is still running | Waits up to `ConcurrentWait` for the first, then replays it; after that, 409 with `Retry-After: 1` |
| The first request failed (validation, denied, 500) | Not stored. The key is free and the retry runs the handler |
| Anonymous request | 401 as usual. It never reaches a receipt |

Only a success is stored: 200 with the JSON body, or 204. Headers are not stored, so a replay carries the status, the content type and the body: `200` with `application/json; charset=utf-8` for a command with a result, `204` with no body for one without.

**Scope.** A receipt belongs to one route, one caller (kind and user or service) and one tenant. Another caller sending the same key gets an execution of its own and can never read the stored response. A replay does not run validation, behaviors or the handler again, but it runs the route's access steps first (the caller, the caller kinds, the policy and any resource authorizer), so a caller who lost access after the first request gets the denial, not the stored response. ASP.NET Core authorization on the endpoint (`RequireAuthorization`) runs as well, before the endpoint.

**Request comparison.** The bound message is serialized again and hashed, so formatting, property order and casing in a retry make no difference. Route values and query values are part of the message.

The key comes from the client: one key per attempt, reused on every retry of that attempt.

### Atomicity on an HTTP route

On the HTTP binding the executor owns the transaction, so only what Sinew stages (events published or scheduled by the handler) joins the receipt. A handler that writes to its own database is not atomic with the receipt. If it crashes between its own commit and the receipt commit, the retry runs the handler again. Make that handler idempotent on its own, or follow the sample above: open the transaction, join the store, and call the executor from the handler.

A route that asks for idempotency with no `AddSinewMessaging()` answers 500, and logs the cause (event 101).

## Window, expiry and cleanup

<<< @/../samples/DocSamples/HttpIdempotency.cs#idempotency-options{csharp}

| Setting | Default | Meaning |
|---|---|---|
| `IdempotencyOptions.DefaultWindow` | 24 hours | How long a receipt lives after its claim, on the store's clock |
| `IdempotencyOptions.ConcurrentWait` | 10 seconds | How long a duplicate waits for the first request in an owned transaction |
| `window` on `ExecuteAsync` or `WithIdempotency` | The default | Per call or per route |

An expired receipt is ignored at claim time and replaced, so a key can run again after its window even if nothing deleted the row. Deleting expired rows only bounds storage. The retention loop does it when you call `UseRetention` on the messaging builder (see [retention](/guide/messaging/retention)): expired receipts are the one kind it deletes without an age setting. Without `UseRetention`, call `PurgeExpiredAsync(maxRecords)` yourself or the table grows.

Choose a window longer than the longest retry a client can make. A shopper app that retries for an hour needs more than an hour. The cost of a long window is storage: one row with the result per keyed request.

## Expected result

The first call returns `Executed` (HTTP 200) and the second returns `Replayed` with the same result and the header `Idempotent-Replayed: true`. The work ran once.

## Troubleshooting

- 400 on every request: the route requires a key and the client sent none, or an invalid one (over 255 characters, spaces, control or non-ASCII characters).
- 409 on a retry: the retry changed the request, or the first request is still running past `ConcurrentWait`.
- The database reports that the table `receipt` does not exist: the schema is older than the package. Run `EnsureAsync` or the script again.
- 500 on a keyed route: `AddSinewMessaging()` is missing; the cause is logged as event 101.

## Metrics

`sinew.idempotency.requests`, tag `outcome`: `executed`, `replayed`, `mismatch`, `in-progress`, `declined`. See the [metrics reference](/reference/metrics).

## Limits and non-goals

- Opt-in per route or call. No attribute, no unit-of-work stage and no configuration section (`Sinew:Idempotency:*`).
- The OpenAPI document shows the `Idempotency-Key` header of the route ([HTTP endpoints](/guide/http#openapi)), but not the `Idempotent-Replayed` response header.
- Receipts are deleted by range, by the retention loop or `PurgeExpiredAsync`, not dropped by time partition.
- The result of a handler is stored as bytes; there is no versioning of the stored type.
- The store must implement `IReceiptTransaction`. The in-memory, PostgreSQL and EF Core stores do. On SQL Server a tenant is limited to 128 characters, a scope to 450 and a key to 256.
- Clock skew between instances shifts expiry by the skew, because the expiry time is computed by the instance that claimed the receipt. Keep hosts on NTP.

## Security considerations

- **Stored results are not encrypted.** `IdempotentExecutor` stores the bytes your work function returns, as returned. It does not use the message key provider, and it does this even when the message that caused the work was encrypted. Anyone who can read the receipt table can read the results. Encrypt inside the work function, or return no personal data (return an ID and look the data up). An opt-in result protector may be added after 1.0; it does not exist now.
- **Keys can appear in exception messages.** Exceptions from the executor include the correlation and receipt keys. If a key is a business identifier, check what your logging does with exception text.
- **A receipt expires with its window.** After the window (24 hours by default), the same key runs the work again.

## Next steps

See the layers around receipts in [idempotency, end to end](/guide/durability/idempotency).

## Related

- [Idempotency, end to end](/guide/durability/idempotency)
- [HTTP bindings](/guide/http#idempotency-keys)
- [Scheduling](/guide/messaging/scheduling)
- [ADR M5](/adr/M5-scheduling-and-idempotency)
