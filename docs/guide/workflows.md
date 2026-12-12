---
title: "Workflows"
description: "Sinew has no workflow-engine integration; this page says when a saga stops being enough and where the design is kept."
type: concept
area: workflows
verified: 3a2d6c4
---

# Workflows

::: info Status
Not built. There is no workflow engine integration in `src/`: no `Sinew.Workflows.*` package, no `Workflows` option and no way to start or signal an engine from a Sinew message. Nothing on this page is a feature. Built today: [lightweight sagas](/guide/messaging/lightweight-sagas).
:::

## Definition

A workflow engine (Durable Task, Temporal, Dapr Workflow) runs a long process from a recorded history, so it survives restarts, waits for days and can wait for people. Sinew has none of its own.

## Context

A [saga](/guide/sagas) suits a short, mostly linear flow across a few services, measured in minutes. A process that has many branches, needs human input, runs for days or weeks with many timers, or needs versioned definitions running side by side needs an engine. Sinew gives no mapping from messages to workflow starts or signals, no caller identity for activities and no test support for either.

The design for such an integration, with its packages, options and failure behaviour, is kept in [workflow integration design](/design/workflows).

## Related

- [Sagas](/guide/sagas)
- [Lightweight sagas](/guide/messaging/lightweight-sagas)
- [Workflow integration design](/design/workflows)
- [Stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md)
