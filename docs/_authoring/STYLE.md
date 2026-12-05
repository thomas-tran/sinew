# Documentation style guide (for authors)

This folder is excluded from the published site. Every page author must follow it.

## Sources of truth

1. `../../Sinew-Architecture.md` (the architecture document, content v0.3). Every behaviour you describe must agree with it. If you need something it does not cover, design it consistently and list it under "Assumptions added" in your report.
2. `API.md` in this folder: the canonical public API. Use these names and signatures exactly. Do not invent alternative names for the same thing. If you need a new API member, add it in the same style and list it in your report.

## Site format

- VitePress Markdown. One H1 per page (the page title). Use H2/H3 below it.
- Code fences with language: `csharp`, `json`, `sql`, `bash`, `powershell`, `xml`, `yaml`, `bicep`, `hcl`, `text`.
- Callouts: VitePress containers `::: tip`, `::: info`, `::: warning`, `::: danger`, `::: details`. Use sparingly.
- Links: relative links without `.md` extension, e.g. `[outbox](/guide/durability/)` or `[partitioning](/guide/messaging/partitioning)`. Only link to pages listed in `PAGES.md`.
- Diagrams: link to the existing archify diagrams with a relative path from the site root: `/diagrams/07-partitioned-sequential-processing.html` (they will be copied into `docs/public/diagrams`). Mermaid is allowed for small sequence or state diagrams (fenced `mermaid`).
- Tables for options, limits and comparisons. Keep them narrow (≤ 5 columns).

## Voice

- Write for a .NET developer who knows ASP.NET Core and EF Core but not this framework. Plain, direct, second person ("you").
- Lead with what it is and when to use it, then a minimal working example, then options, then edge cases, failure behaviour and testing.
- Every guide page uses the running **e-commerce** scenario: Catalog, Cart, Orders, Inventory, Payments, Shipping, Storefront, Loyalty, Search. Reuse the messages in API.md (`PlaceOrder`, `OrderPlaced`, `ReserveStock`, `AuthorizePayment`, `CheckoutSaga`, `PriceChanged`, ...).
- No marketing language ("powerful", "seamless", "robust", "blazing", "effortless"). No filler ("It's important to note that"). No emoji. Avoid em-dash overuse; prefer commas, colons or full stops.
- Be honest about limits. Every feature page that touches messaging has a "Failure behaviour" or "Limits" section.
- Status: Sinew is a proposed design. Do not claim measured performance. Write targets as targets ("design target: ≤ 50 ns added").

## Guide page template (adapt; omit sections that do not apply)

```
# <Feature>

<1–3 sentence summary: what it does and when to use it.>

## Quick start
<smallest complete example, e-commerce flavoured>

## How it works
<short explanation, link to the design page for internals>

## Options / Configuration
<table of options with defaults>

## <Feature-specific sections>

## Failure behaviour   (or Limits)

## Testing
<how to test it with Sinew.Testing>

## Related
<3–6 links>
```

## Design page template (technical design detail)

```
# <Component> design

## Responsibilities
## Non-goals
## Context (where it sits; link to component diagram)
## Data structures / contracts      (C# interfaces, DDL, JSON schema)
## Algorithms                        (numbered steps or pseudocode; state machines)
## Concurrency and failure analysis  (table: failure | detection | recovery | invariant kept)
## Performance considerations        (allocations, batching, complexity, targets)
## Configuration                     (keys and defaults)
## Observability                     (metrics, traces, logs emitted)
## Testing                           (unit, conformance, simulation)
## Open questions
```

Design pages are for framework contributors and reviewing architects: precise, complete, with invariants stated explicitly ("Invariant: a message ID is never sent with two different payloads").

## Quality bar

- Every code sample compiles in principle against API.md (consistent types, `using` omitted is fine, `CancellationToken ct` passed through).
- Every option has a default.
- Every limit has a number or says "unbounded" / "transport-dependent" with a link to the transport page.
- Cross-check numbers (limits of brokers and databases) against the architecture document; do not introduce different numbers.
