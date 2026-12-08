# Documentation standard (for authors)

This folder is excluded from the published site. Every page author follows it. The goal is documentation at the level a paying customer expects from a commercial framework: complete, accurate, consistent, and explained from first principles. A reader should be able to learn a concept, decide whether it fits, use it, operate it and fix it, without reading source code or asking the authors.

This standard replaces the earlier design-phase guide. Where the old text said the architecture document or `API.md` is the source of truth, the code is the source of truth now.

## Sources of truth

1. **The code** under `src/`, its `PublicAPI.Unshipped.txt` and `PublicAPI.Shipped.txt` files, and the tests. If a page disagrees with the code, the page is wrong.
2. **The accepted ADRs** in `docs/adr` for why a behaviour is what it is.
3. **`docs/engineering/stages.md`** for what is built, verified and not verified.
4. `Sinew-Architecture.md` and `API.md` are history. Use them only for background. Do not copy a signature from them; copy it from the code.

Verify every behaviour, option name, default, limit and metric name against the code before writing it. If you cannot verify a statement, remove it or mark it "not verified" on the page.

## Page types

Every page is exactly one of these. Do not mix them.

| Type | Reader's question | Must contain |
|---|---|---|
| **Concept** | What is this and why does it exist? | Definition, context, the problem it solves, how it works, a diagram with an explanation, when to use it and when not to, related concepts |
| **Guide (how-to)** | How do I do X? | Prerequisites, numbered steps, a complete working example, expected result, troubleshooting, next steps |
| **Reference** | What exactly does this option, type or metric do? | Tables with name, type, default, valid range, effect; nothing else |
| **Tutorial** | Teach me by building something | A single end-to-end path with checkpoints, each with expected output |
| **Operations** | How do I run and fix it? | Signals to watch (metrics, health checks, logs), alert suggestions, runbook steps per failure, capacity and limits |
| **Design / ADR** | Why is it built this way? | Context, constraints, options, decision, consequences, invariants |

## Required structure of a concept page

```
# <Name>

Status banner (see below)

One paragraph: what it is and when you need it.

## Definition
Precise, one to three sentences. Define every term the first time it appears; link to the glossary.

## Context
Where it sits in a system, what it depends on, what depends on it. Name the problem it solves and what happens without it.

## Concepts
The ideas a reader must hold in their head, one H3 each, in the order they are needed.

## How it works
Step by step. Numbered when order matters. State the guarantee at each step (what is atomic, what is at least once).
Then the diagram(s), each followed by "Reading the diagram" (see Diagrams).

## Using it
The smallest complete example, then the common variations.

## Configuration
Table: option, default, range, effect. Link to the reference page.

## Behaviour under failure
Table: failure, what the framework does, guarantee, what you see, what you do.

## Security considerations
Who can do what, what is stored or logged, what to protect.

## Limits and non-goals
Numbers where they exist. What it does not do. What was not verified (copy from stages.md).

## Operations
Metrics, health checks and logs, with names.

## Compare and choose
When to pick this over the alternatives in Sinew (and over doing it by hand).

## Related
Links to the guide, reference, ADR and sample.
```

Omit a section only if it truly does not apply, and never leave it empty.

## Status banner

Every page starts with a banner directly under the H1, using a VitePress container:

```
::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: a fake client / the emulator / a real service. Not verified: <list>. Decision record: [ADR Mxx](/adr/Mxx-...).
:::
```

Use the exact status words from `stages.md`. Never write "planned" or "proposed" for a feature that exists. A feature that does not exist is not documented as a feature; it appears only on the roadmap page.

## Voice

- Write for a .NET developer who knows ASP.NET Core and EF Core but not this framework. Plain, direct, second person.
- Define before you use. Explain why, not only how. Give a reason for every default that is not obvious.
- Short sentences. One idea per sentence. Active voice.
- No marketing language ("powerful", "seamless", "robust", "blazing", "effortless", "enterprise-grade"). No filler. No emoji. Avoid em dashes; use commas, colons or full stops.
- Be honest about limits and about what was not verified. State guarantees precisely: "at least once", "effectively once for work in the handler's own transaction", "never at most once".
- Do not state performance numbers unless they are recorded in the benchmarks pages with the machine named.
- Use the running e-commerce scenario (Orders, Inventory, Payments, Shipping) for examples. Keep names consistent with the Aspire sample and the compiled samples.
- Use one name per concept across the whole site. The glossary decides the name.

## Diagrams

Diagrams are part of the explanation, not decoration. Every concept page that describes a flow, a structure or a lifecycle has at least one diagram, embedded in the page, not only linked.

### Which diagram for which question

| Diagram | Use it to show | Explain it with |
|---|---|---|
| **High-level architecture / context** | The system, its parts and the outside world | A table of components with role, owner and data it holds; the trust boundaries; what is out of scope |
| **Block / component** | The structure of one part: components and dependencies | Each block's responsibility in one line; which arrows are calls and which are messages |
| **Sequence** | One scenario over time between actors | A numbered legend matching the numbers on the diagram; for each step: who, what, what is committed, what can fail here |
| **Data flow** | How data moves and is transformed | Source, transformation, sink; where data is stored; where it is encrypted |
| **State / lifecycle** | The states an object passes through | A table of states (meaning, entered when, left when) and transitions (trigger, guard, effect) |
| **Failure-path** | What happens when a step fails | One row per failure with detection and recovery |
| **Deployment / topology** | Where processes, queues and databases run | What scales independently, what is a single point, what needs a network path |

### Rules

1. Embed the diagram as an SVG in the page: `![Alt text](/diagrams/<name>.svg)`. Alt text describes what the diagram shows in one sentence. Show the interactive HTML below it with `<DiagramInteractive name="<name>" />` (a theme component that embeds it under a toggle and links it in a new tab). Do not use a plain markdown link to the HTML file: VitePress tries to route it as a page and shows a not-found page.
2. Directly under every diagram write **Reading the diagram**: what each shape and arrow type means, the order to read it in, and the one thing a reader should take away. Then give the legend table for that diagram type from the table above.
3. A sequence diagram has numbered steps that match a numbered list underneath. Say what is atomic and what is not, and mark the failure points.
4. Keep a diagram to one question. If it needs more than about 12 shapes, split it.
5. Diagram sources live in `docs/_authoring/diagram-sources/`. SVG and HTML are generated from them by the diagram script. Never edit generated files by hand. A diagram that disagrees with the code is a bug.
6. Diagrams must read in light and dark themes and must not rely on colour alone (use labels or shapes as well).
7. Small sequence or state diagrams may use fenced `mermaid`. Use it only when the diagram is under about 8 elements.

## Code samples

- Every C# sample comes from a compiled project under `samples/` or `tests/DocSamples.Tests`, included by region, under the rules of `docs/scripts/check-samples.mjs`. Never paste uncompiled C#.
- Prefer a complete, runnable example over fragments. Show the `using` lines when they are not obvious.
- Show the expected output or result after an example when it is observable.
- Other languages (`sql`, `json`, `yaml`, `bash`, `powershell`) are fine, but copy them from real files where possible.

## Reference pages

- Generated or checked against the code: names, types, defaults, ranges, metric names and tags, health check names, configuration keys.
- Tables only. One row per member. State the default and the valid range. Link each row to the concept page that explains it.
- A test or script should fail when a documented option or metric no longer exists. Add one when you add a reference page.

## Operations pages

For each feature with runtime behaviour: the metrics and health checks it exposes (name, unit, tags, meaning), what a healthy value looks like, suggested alerts, a runbook per failure (symptom, cause, check, fix, how to confirm), and capacity or limit numbers.

## Cross-cutting content every section needs

- **Glossary** entry for each new term, with one-sentence definition.
- **Security considerations** and **Limits** on every feature page.
- **Upgrade notes** where behaviour changed since the previous version (from `CHANGELOG.md`).
- **Troubleshooting**: the three most likely mistakes, with the exact error text and the fix.
- **Related**: guide, reference, operations, ADR, sample.

## Quality bar (a page is not done until all are true)

1. Every statement is verified against the code, an ADR or a test. Unverified statements are marked or removed.
2. Every option has a default and a valid range. Every limit has a number or says "unbounded" or "transport-dependent" with a link.
3. The status banner is present and matches `stages.md`.
4. Diagrams are embedded with alt text, a "Reading the diagram" section and a legend.
5. Every C# sample is compiled by the sample check.
6. Terms are defined at first use and match the glossary.
7. No marketing language, no filler, no unverified performance claim.
8. Links resolve (the docs build runs the dead-link check) and the page is in the sidebar.
9. A reviewer who has not read the design can follow the page without asking a question. Record that review in the pull request or the tracking list.

## Front matter

Every page begins with:

```
---
title: <page title>
description: <one sentence for search and previews>
type: concept | guide | reference | tutorial | operations | design
area: <messaging | durability | transports | security | operations | samples | ...>
verified: <version or commit the page was checked against>
---
```

A script checks that every published page has these fields and that `verified` is not older than the last change to the code areas the page documents.
