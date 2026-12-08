---
title: "Use case: E-commerce part 2, order access"
description: Part 2 of the e-commerce series. Keep one shopper from reading another shopper's order with a policy and a resource authorizer, and make a change to who may call a route fail in CI.
type: guide
area: security
verified: develop da6c56d
---

# Part 2: Who can read this order?

::: info Status
Built. Tested on .NET 10 and .NET 11 for the access guard, the HTTP binding and the manifest tool (`tests/Sinew.Tests/AccessTests.cs`, `tests/Sinew.AspNetCore.Tests/EndpointAccessTests.cs`, `tests/Sinew.Tool.Tests`). `samples/AspireShop` is `net10.0` only. The manifest check on this page was run against the Order API assembly for this page: the unchanged build passed, and a build with `CallerKinds.Agent` added exited with code 1. The four HTTP status codes below follow from the code and were not run as a test against AspireShop, which tests only the 401. Not verified: a real identity provider. Not built: agent entry adapters (no built adapter sets the `Agent` caller kind), manifest enforcement at startup, privilege elevation. Decision record: [caller identity and access design](/design/caller-identity-and-access).
:::

Previous: [Part 1: Build a reliable e-commerce order flow](/use-cases/ecommerce/). Next: [Part 3: Stock reservation](/use-cases/ecommerce/part-3-stock-reservation).

## Understand the use case

Alice can sign in to the storefront and read her receipt. Bob can sign in too. If Bob changes the order ID in the URL to Alice's, what stops the request? And when a team later opens an order route to another kind of caller, where does that change appear in the pull request?

Three checks answer this. **Authentication** establishes who made the request. **Route authorization** decides whether that kind of caller, with that policy, may run `GetOrder` at all. **Resource authorization** decides whether the caller may see this particular order. AspireShop uses all three. The ASP.NET Core adapter takes the caller from the authenticated request, Sinew checks the declared caller kind and the named policy, and the application checks ownership before the handler reads the order. See [access policy and caller identity](/guide/security/access).

| Request | Response | Decided by |
|---|---|---|
| No authenticated identity | `401 Unauthorized` | The HTTP binding |
| Signed-in shopper without the `orders.read` scope | `403 Forbidden` | The `Orders.Read` policy |
| Signed-in shopper with the scope, requesting someone else's order | `404 Not Found` | The resource authorizer |
| Signed-in shopper with the scope, requesting their own order | `200 OK` | All three checks pass |

The third answer is the same as for an order that does not exist, so a shopper cannot learn which order IDs exist. The order ID from the URL stays a request parameter. The trusted identity comes only from the entry adapter.

## What you will build

| Piece | Role |
|---|---|
| `GetOrder` with `[Access]` | Names the policy and the caller kinds that may run the query |
| `Orders.Read` policy | An ASP.NET Core policy that requires the `orders.read` scope |
| `OwnOrdersOnly` | A resource authorizer that narrows the scope to the caller's own orders |
| Route manifest and `sinew manifest check` | Shows a change to the allowed caller kinds as a diff and fails CI |

## Prerequisites

- [Part 1](/use-cases/ecommerce/) and the AspireShop run from it. The .NET 10 SDK, Docker, `curl` and `jq`.
- Read [access policy and caller identity](/guide/security/access) for the order of the checks.

## Build it

1. Declare the query and its access rule. `Callers = CallerKinds.User` means only a user caller passes the kind check.

   <<< @/../samples/AspireShop/AspireShop.OrderApi/Orders.cs#get-order-query{csharp}

2. Register the policy, Sinew and the ASP.NET Core adapter. `AddOrderApiModule()` is generated from the handlers, validators and authorizers of the project, so the authorizer needs no registration.

   <<< @/../samples/AspireShop/AspireShop.OrderApi/OrderApiApp.cs#order-api-services{csharp}

3. Write the resource authorizer. It runs after the policy and validation. `NotFound` maps to a 404 and `Deny` to a 403.

   <<< @/../samples/AspireShop/AspireShop.OrderApi/Orders.cs#own-orders-only{csharp}

   In a multi-tenant store, scope this lookup to the caller's verified tenant as well ([multi-tenancy](/guide/multi-tenancy)).

4. Map the query. The route is `GET /orders/{orderId}`, and the line is part of the routes shown in [part 1](/use-cases/ecommerce/).

   <<< @/../samples/AspireShop/AspireShop.OrderApi/OrderApiApp.cs#order-api-routes{csharp}

5. Write the baseline manifest and commit it. A **route manifest** is a JSON snapshot read from the compiled assembly. It lists each route's access level, policy, caller kinds, whether a resource authorizer exists and the pipeline stages. The tool reads the assembly with `System.Reflection.Metadata`, so it never starts the application or opens a database. From the repository root:

   ```sh
   ORDER_PROJECT=samples/AspireShop/AspireShop.OrderApi/AspireShop.OrderApi.csproj
   ORDER_DLL=samples/AspireShop/AspireShop.OrderApi/bin/Release/net10.0/AspireShop.OrderApi.dll

   dotnet build "$ORDER_PROJECT" -c Release
   dotnet run --project src/Sinew.Tool -c Release -- \
     manifest "$ORDER_DLL" --out sinew-order-routes.json
   ```

   Expected result: a line that starts `Wrote 3 routes to`. The three routes are `PlaceOrder`, `GetOrder` and the `OrderStatusChanged` event handler.

6. Add the gate to CI. Run `sinew manifest check` against the built assembly with the committed baseline and `--fail-on widening`. Full CI setup, including CODEOWNERS on the file, is in [manifest and CI gate](/guide/security/manifest).

7. See the gate fail. In a disposable checkout, change the `Callers` property of the `GetOrder` attribute from `CallerKinds.User` to `CallerKinds.User | CallerKinds.Agent`, rebuild, and run the check against the baseline from step 5.

   ```sh
   dotnet build "$ORDER_PROJECT" -c Release
   dotnet run --project src/Sinew.Tool -c Release -- \
     manifest check "$ORDER_DLL" --baseline sinew-order-routes.json --fail-on widening
   ```

   Expected result, with exit code `1`:

   ```text
   Manifest check: 3 routes in the baseline, 3 now.

   WIDENING (1) - more callers or weaker checks, needs a security review
     AspireShop.OrderApi.GetOrder
       A2 callers: [User] -> [Agent, User], added Agent

   Violations: 1. If the change is intended, have it reviewed, then update the baseline:
     sinew manifest <target> --out sinew-order-routes.json
   ```

   Discard the change afterwards. The check on the unchanged assembly exits `0` with `The manifest matches the baseline (3 routes).`

## Design decisions and alternatives

| Decision | Chosen | Alternative | Why |
|---|---|---|---|
| Who may call the route | `[Access]` on the message, with the caller kinds written down | A scope check inside each handler | The rule sits next to the message and shows up in the manifest. |
| Which order a caller may see | A resource authorizer returning `NotFound` | A check inside the handler, or returning 403 | The check runs for every caller of the route, and a 404 does not reveal that the order exists. |
| Reviewing access | A manifest baseline and `--fail-on widening` in CI | Review by reading the diff | The manifest turns "who can call what" into one line in the pull request. |
| Internal routes | Leave messages without `[Access]` for in-process code | Annotate everything | An internal route still needs a caller context but accepts any kind. Do not bind one to an entry point you do not control. |

## See it in action

Start AspireShop (see [part 1](/use-cases/ecommerce/)) and assign the order API address to `ORDERS`. The identity headers are for the local sample only.

```sh
ORDER_ID=$(curl --fail-with-body -sS "$ORDERS/orders" \
  -H 'Content-Type: application/json' \
  -H 'X-Demo-Claims: sub=alice;scope=orders.write' \
  -H 'Idempotency-Key: series-part2-alice' \
  -d '{"sku":"SKU-1","quantity":1,"customerEmail":"alice@example.com","shippingAddress":"1 Main Street"}' \
  | jq -er '.orderId')

for caller in 'sub=alice;scope=orders.read' 'sub=bob;scope=orders.read' 'sub=bob'; do
  curl -sS -o /dev/null -w '%{http_code}\n' "$ORDERS/orders/$ORDER_ID" \
    -H "X-Demo-Claims: $caller"
done
curl -sS -o /dev/null -w '%{http_code}\n' "$ORDERS/orders/$ORDER_ID"
```

Expect `200`, `404`, `403` and `401`, in that order.

The repository has focused tests for the pieces: the [dispatcher access tests](https://github.com/thomas-tran/sinew/blob/develop/tests/Sinew.Tests/AccessTests.cs), the [HTTP access tests](https://github.com/thomas-tran/sinew/blob/develop/tests/Sinew.AspNetCore.Tests/EndpointAccessTests.cs) and the [manifest diff tests](https://github.com/thomas-tran/sinew/blob/develop/tests/Sinew.Tool.Tests/ManifestDiffTests.cs). AspireShop's own test checks the 401 for an anonymous request.

## Limits and what is not built

- The manifest records route metadata and whether an authorizer exists. It does not record what the policy or the authorizer does. Keep tests for the ownership rule and for the policy logic behind each policy name.
- The standard ASP.NET Core adapter produces `User` and `Service` callers. No built adapter produces an `Agent` caller, so the widening in step 7 shows what the check reports, not a working agent entry. See [AI agents and MCP tools](/guide/ai).
- A baseline check against the working tree catches a change only if the baseline is committed. To compare with the target branch, pass that branch's file as `--baseline`.
- Not verified: a real identity provider. The sample's header sign-in is a stand-in.

## Next steps

- [Part 3: Stock reservation](/use-cases/ecommerce/part-3-stock-reservation): two authorised shoppers place orders for the last unit.
- [Manifest and CI gate](/guide/security/manifest) and [access policy](/guide/security/access) for the full rules.
- Back to [Part 1](/use-cases/ecommerce/).
