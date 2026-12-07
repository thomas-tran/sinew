---
title: <Feature> operations
description: <One sentence for search and previews>
type: operations
area: operations
verified: <version or commit the page was checked against>
---

<!--
Template for an operations page. Rules: docs/_authoring/STYLE.md ("Operations pages").
Answers "How do I run and fix it?". Every metric, health check and log name comes from the code.
Delete this comment and every other comment before publishing.
-->

# <Feature> operations

::: info Status
Built and tested on net10.0 and net11.0. Verified against: <a fake client | the emulator | a real service>. Not verified: <list>.
:::

<One paragraph: what runs, what the operator is responsible for.>

## Signals to watch

### Metrics

| Name | Unit | Tags | Meaning | Healthy value |
|---|---|---|---|---|
| `sinew.<name>` | `<unit>` | `<tag>` | <meaning> | <what normal looks like> |

### Health checks

| Name | Reports | Unhealthy when |
|---|---|---|
| `<check name>` | <data keys> | <condition> |

### Logs

| Event or message text | Level | Meaning |
|---|---|---|
| `<log text>` | <level> | <meaning> |

## Suggested alerts

| Alert | Condition | Why it matters | Severity |
|---|---|---|---|
| <name> | <metric, threshold, duration> | <what breaks if ignored> | <page or ticket> |

## Runbooks

### <Failure name>

- **Symptom:** <what the operator sees, with exact text or metric>
- **Cause:** <why it happens>
- **Check:** <command, query or metric that confirms the cause>
- **Fix:** <steps>
- **Confirm:** <how to know it is fixed>

## Capacity and limits

| Limit | Value | Source | What happens at the limit |
|---|---|---|---|
| <limit> | <number, "unbounded" or "transport-dependent" with a link> | <option or code> | <behaviour> |

## Security considerations

<Who may run the operator actions, what is logged, what to protect.>

## Related

- [<Concept page>](/guide/<page>)
- [<Reference page>](/reference/<page>)
- [Failure behaviour](/guide/operations/failure-behaviour)
