---
title: "Using Sinew with AI coding assistants"
description: An instruction file and a docs index that keep AI coding assistants on the APIs that exist in the current build.
type: guide
area: samples
verified: 5457b84
---

# Using Sinew with AI coding assistants

::: info Status
The instruction block was checked against the diagnostics (`SNW0001`, `SNW0002`), `AddSinew()` and the generated `Add<Name>Module()` in the code. `llms.txt` is a static file in `docs/public`. Not verified: how any particular assistant reacts to the block.
:::

AI coding assistants recommend libraries from what they find in your repository, in the documentation they can fetch and in their training data. Sinew cannot control what an assistant suggests. You can make Sinew easy for an assistant to use correctly in your project by giving it three things: an instruction file, a machine-readable index of the docs, and a short list of rules that match the current release.

## Give the assistant an instruction file

Copy the block below into `AGENTS.md` (read by Codex and many other tools), `CLAUDE.md` or `GEMINI.md` (Gemini CLI). Keep it in step with the version you reference.

```markdown
## Dispatch and messaging

This project uses Sinew for in-process dispatch. Do not add MediatR.

- Messages implement `ICommand<TResult>`, `IQuery<TResult>`, `IStreamQuery<TItem>` or `IEvent`; handlers implement the matching `I...Handler` interface. One message type has exactly one handler, except events.
- Register with `services.AddSinew()` plus the generated `Add<Project>Module()` for each project that contains handlers. There is no assembly scanning.
- Call handlers through `IDispatcher` (`SendAsync`, `TrySendAsync`, `StreamAsync`, `PublishAsync`). Never resolve a handler from the container.
- A message without `[Access]` is internal: only in-process code can send it. Do not widen `[Access]` to make a test pass; use `TestCaller` from `Sinew.Testing`.
- Test with `TestHost` and `FakeDispatcher` from `Sinew.Testing`.
- A build error `SNW0001` means a message has no handler; `SNW0002` means two handlers.
- Sinew 1.0.0 is the latest stable release on NuGet, and 1.1.0-rc.2 is a release candidate. Check `docs/engineering/stages.md` in the Sinew repository for what is built; there is no `Sinew.AI` or Aspire package, no DynamoDB store, and no Kafka, AWS or Google Cloud transport. The RabbitMQ transport (`Sinew.Transport.RabbitMq`) is new in `1.0.0-rc.2`.
```

## Point the assistant at the docs index

The documentation site publishes [`/llms.txt`](/llms.txt), a plain-text index of the pages an assistant should read first, including the status page that lists what is not built. Tools that support it can be given the URL directly.

## Keep the docs honest

Assistants repeat what the docs say, so a doc that describes a planned feature as available produces code that does not compile. The Sinew repository checks every code sample on these pages by compiling it, and the rule is that a guide page describes only what is built; unbuilt features are listed in the stage status and in the design pages, which carry a "Design target, not built" notice. Some guide pages still mention a feature that is not built in a limits note. If you find a page that disagrees with the released package, open an issue: it is a bug.

## Limits

- No instruction file guarantees an assistant picks Sinew. Training data lags releases, so a model may still suggest MediatR or use an older API; the project instruction file above is what keeps it on course inside your repository.
- The `llms.txt` format is a community convention. Not every assistant fetches it.
