---
title: <Name of the concept>
description: <One sentence for search and previews>
type: concept
area: <messaging | durability | transports | security | operations | samples>
verified: <version or commit the page was checked against>
---

<!--
Template for a concept page. Rules: docs/_authoring/STYLE.md ("Required structure of a concept page").
Replace every <placeholder>. Omit a section only if it does not apply; never leave one empty.
Delete this comment and every other comment before publishing.
-->

# <Name of the concept>

::: info Status
Built and tested on net10.0 and net11.0. Verified against: <a fake client | the emulator | a real service>. Not verified: <list>. Decision record: [ADR <Mxx>](/adr/<Mxx-name>).
:::

<One paragraph: what it is and when you need it.>

## Definition

<One to three sentences. Define every term the first time it appears and link it to the [glossary](/reference/glossary).>

## Context

<Where it sits in a system, what it depends on, what depends on it. The problem it solves and what happens without it.>

## Concepts

### <First idea the reader must hold>

<Explain it. Order the H3 sections in the order the reader needs them.>

## How it works

1. <Step. State the guarantee: what is atomic, what is at least once.>
2. <Step.>

![<One sentence: what the diagram shows>](/diagrams/<name>.svg)

[Open the interactive version](/diagrams/<name>.html)

**Reading the diagram.** <What each shape and arrow type means, the order to read in, and the one thing to take away.>

<Legend table for the diagram type (see STYLE.md "Which diagram for which question").>

## Using it

<The smallest complete example, then the common variations. C# comes from a compiled project:>

<<< @/../samples/<Project>/<File>.cs#<region>{csharp}

<Expected result.>

## Configuration

| Option | Default | Valid range | Effect |
|---|---|---|---|
| `<Option>` | `<default>` | `<range>` | <effect> |

Full list: [<Reference page>](/reference/<page>).

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you see | What you do |
|---|---|---|---|---|
| <failure> | <behaviour> | <guarantee> | <log, metric or exception text> | <action> |

## Security considerations

<Who can do what, what is stored or logged, what to protect.>

## Limits and non-goals

<Numbers where they exist, or "unbounded" / "transport-dependent" with a link. What it does not do. What was not verified (copy from stages.md).>

## Operations

<Metrics, health checks and logs, by name. Link the operations page.>

## Compare and choose

<When to pick this over the alternatives in Sinew, and over doing it by hand.>

## Troubleshooting

<The three most likely mistakes, each with the exact error text and the fix.>

## Related

- [<Guide>](/guide/<page>)
- [<Reference>](/reference/<page>)
- [<ADR>](/adr/<page>)
- [<Sample>](/guide/samples/<page>)
