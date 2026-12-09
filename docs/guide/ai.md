---
title: "AI agents and MCP tools"
description: What Sinew offers for AI agent callers today (the Agent caller kind and access policy) and which AI features do not exist.
type: concept
area: security
verified: af13b92
---

# AI agents and MCP tools

::: info Status
Built. Tested on .NET 10 and .NET 11: the `Agent` caller kind (`CallerKind.Agent`, `CallerKinds.Agent`) and the `[Access]` policy that decides which caller kinds may reach a route. Not built: a `Sinew.AI` package, MCP tool registration, Model Context Protocol authorization, `Microsoft.Extensions.AI` behaviors (rate limit, token budget, cache) and an audit sink for tool calls. No source project, public API line or test exists for them. Not verified: use with any real agent runtime or MCP server.
:::

Sinew does not ship an MCP server or an AI integration package. What it gives you is the part that matters when you write your own: a caller identity with an `Agent` kind, and an access policy that fails closed.

## Definition

An **agent caller** is a `CallerContext` whose `Kind` is `CallerKind.Agent`. A route is reachable by agents only when its `[Access]` attribute lists `CallerKinds.Agent`. See the [glossary](/reference/glossary) for caller and access terms.

## Context

Without a policy, an agent that can call your dispatcher can call every command. Sinew treats a message with no `[Access]` as internal: only in-process code may send it. An agent identity therefore needs an explicit grant on each route.

## How it works

1. Your own code (an MCP tool method, a chat endpoint) receives the agent request and builds a `CallerContext` of kind `Agent` from your authentication.
2. It sets that caller for the scope and calls `IDispatcher.SendAsync`, `TrySendAsync` or `StreamAsync`.
3. The dispatcher checks admission and the access guard before the handler runs. A route without `CallerKinds.Agent` is refused with a `DispatchProblem`; with `TrySendAsync` you read it from the `DispatchResult`, with `SendAsync` it is thrown as `DispatchFailedException`.
4. The resource authorizer and validation run as for any other caller.

The code that calls the dispatcher is yours and is not shipped or tested by Sinew. The guarantee Sinew gives is the check in step 3.

## Using it

See [access policy](/guide/security/access) for the `[Access]` attribute, caller kinds and the compiled examples, and [testing](/guide/testing) for `TestCaller`, which lets a test act as any caller kind.

## Behaviour under failure

| Failure | What Sinew does | What you do |
|---|---|---|
| Agent calls a route without `CallerKinds.Agent` | Refused by the access guard before the handler | Add the kind to `[Access]` only if agents should reach the route |
| No caller in scope | Denied | Set the caller before dispatching |

## Security considerations

Grant `CallerKinds.Agent` per route, never `CallerKinds.All`. An agent acts on behalf of a user: Sinew does not model delegation, so decide in your own code whose identity the `CallerContext` carries and use a resource authorizer for per-resource rules.

## Limits and non-goals

Everything in the status banner marked not built is a non-goal for version 1.0 unless it appears on the [roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md).

## Compare and choose

Use the Model Context Protocol SDK for the protocol and Sinew for the policy check behind your tool methods.

## Related

- [Access policy](/guide/security/access)
- [Use case: refunds with an AI assistant](/use-cases/refunds-with-an-ai-assistant)
- [Testing](/guide/testing)
- [Streaming handlers](/guide/handlers/streaming)
