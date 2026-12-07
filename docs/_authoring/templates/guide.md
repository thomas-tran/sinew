---
title: <Verb phrase: how to do X>
description: <One sentence for search and previews>
type: guide
area: <messaging | durability | transports | security | operations | samples>
verified: <version or commit the page was checked against>
---

<!--
Template for a how-to guide. Rules: docs/_authoring/STYLE.md ("Page types", "Code samples").
A guide answers "How do I do X?". Do not explain the concept here; link the concept page.
Delete this comment and every other comment before publishing.
-->

# <How to do X>

::: info Status
Built and tested on net10.0 and net11.0. Verified against: <a fake client | the emulator | a real service>. Not verified: <list>.
:::

<One or two sentences: what you will have at the end and when you need this.>

## Prerequisites

- <Package and version, for example `Sinew.Messaging`>
- <Service or emulator that must be running>
- <A concept the reader should know, linked: [Outbox](/reference/glossary)>

## Steps

### 1. <First step>

<What to do and why. Show the code from a compiled project:>

<<< @/../samples/<Project>/<File>.cs#<region>{csharp}

### 2. <Second step>

<What to do.>

### 3. <Third step>

<What to do.>

## Complete example

<The whole working example, from a compiled project. Show `using` lines when they are not obvious.>

<<< @/../samples/<Project>/<File>.cs#<region>{csharp}

## Expected result

<What the reader sees when it works: output, log line, metric, row in a table.>

```text
<observable output>
```

## Troubleshooting

| Symptom or exact error text | Cause | Fix |
|---|---|---|
| `<error text>` | <cause> | <fix> |
| `<error text>` | <cause> | <fix> |
| `<error text>` | <cause> | <fix> |

## Next steps

- [<Concept page that explains why>](/guide/<page>)
- [<Reference for the options used>](/reference/<page>)
- [<Operations page>](/guide/<page>)
