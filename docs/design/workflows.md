---
title: Workflow integration design
description: "Design of a workflow-engine integration (Durable Task, Temporal, Dapr Workflow) for processes too long or too human for a saga. Not built."
type: design
area: workflows
verified: 3a2d6c4
---

# Workflow integration design

::: warning Design target, not built
No workflow engine integration exists in `src/`. None of the packages (`Sinew.Workflows.*`), options (`o.Workflows.*`), consumer names (`workflow:<name>`), `WorkflowNotFound` rejection or test-host members named on this page exist. For multi-step processes use [lightweight sagas](/guide/messaging/lightweight-sagas). This text was moved from the guide page [Workflows](/guide/workflows) so the design is kept; names and behaviour are intent and may change.
:::

This page is the design for a workflow integration, kept so you can judge when a saga stops being enough. Some business processes are too long or too human for a saga: a return that waits two weeks for a parcel and then for a warehouse inspection, a fraud review that waits for an analyst, a seller onboarding that spans several days of checks. The design is not a workflow engine of Sinew's own. It would integrate with existing ones (Durable Task, Temporal and Dapr Workflow) so that Sinew messages start and signal workflows, and workflow steps send Sinew commands with the usual access checks, outbox and idempotency. The bridge to Durable Task is the subject of [ADR A1](/adr/A1-durable-agents-and-the-agent-framework).

## When to use a workflow engine

| Use | When | E-commerce example |
|---|---|---|
| A plain handler | One step, one service | `PlaceOrder` |
| A [saga](/guide/sagas) | A few steps across services, minutes long, compensation, no people | Order: reserve stock, confirm or cancel |
| A workflow engine | More than about five steps, many branches, days or weeks, human input, versioned definitions | Returns, fraud review, seller onboarding, multi-step AI agent jobs |

Signs that a saga should become a workflow:

- Its state machine needs a diagram to follow, or its handlers grow `if` chains on a `Stage` property.
- It waits for a person (an inspection, an approval).
- It has several timers measured in days.
- You need to change its logic while old instances are still running.
- Support staff ask "where is this return?" and need a per-instance history to answer.

Sagas and workflows coexist. The order saga stays a saga; returns become a workflow; both speak Sinew messages.

## Packages (not built)

| Package | Engine | Engine SDK it builds on |
|---|---|---|
| `Sinew.Workflows.DurableTask` | Durable Task (Durable Task Scheduler, Azure Durable Functions back ends) | `Microsoft.DurableTask.Client`, `Microsoft.DurableTask.Worker` |
| `Sinew.Workflows.Temporal` | Temporal (self-hosted or Temporal Cloud) | `Temporalio`, `Temporalio.Extensions.Hosting` |
| `Sinew.Workflows.Dapr` | Dapr Workflow | `Dapr.Workflow` |

You write workflows with the engine's own SDK. The integration adds three things:

1. **Start and signal from messages.** Map a message type to "start this workflow" or "signal this workflow instance". The mapping runs as a durable consumer, after the message's transaction commits.
2. **Caller identity in activities.** Activities run with a `System` caller named after the workflow, and with the tenant captured when the workflow started, so `IDispatcher` calls from activities pass access checks and are audited.
3. **Telemetry.** Correlation ID and trace context flow from the starting message into the workflow and back out through activities.

## Example

A customer requests a return. The Orders service publishes `ReturnRequested`; a returns workflow sends a label, waits up to 14 days for the parcel, waits for a warehouse inspection, then refunds or rejects.

## How messages start and signal workflows

`o.Workflows.Start<TMessage, TWorkflow>(instanceId)` and `o.Workflows.Signal<TMessage, TWorkflow>(instanceId, signalName)` register generated consumers named `workflow:<WorkflowName>`. Each one:

1. Receives the message like any other consumer: envelope checks, tenant validation, access check.
2. Computes the workflow instance ID from the message (`return-{ReturnId}`).
3. Calls the engine's client: start the workflow with the message as its input, or deliver the message as a signal.
4. Writes its dedupe record and settles the message.

| Operation | Durable Task | Temporal | Dapr Workflow |
|---|---|---|---|
| Start | Schedule a new orchestration instance with the given instance ID | Start a workflow with the given workflow ID | Schedule a new workflow with the given instance ID |
| Signal | Raise an external event | Signal the workflow | Raise an event |
| Already started | Treated as success | Treated as success (ID conflict) | Treated as success |
| Instance not found on signal | Quarantined as `WorkflowNotFound` | Quarantined | Quarantined |

Because the start mapping runs as a consumer, starting a workflow is atomic with your business data: publish the event (or send a command) in your transaction, and the workflow starts after commit. You never call the engine's client from inside a transaction.

Start and signal mappings would accept messages that arrive durably: integration events, and the remote commands and durable [local queues](/guide/messaging/local-queues) that are also not built.

### Duplicate signals

The call to the engine is not part of the consumer's database transaction. If the process crashes after the engine accepted a signal but before the dedupe record committed, the message is redelivered and the signal is sent again. Starts are safe (the instance ID makes them idempotent); **signals are at least once**. Write signal handlers so that receiving the same signal twice does nothing new, for example by assigning a field.

## Activities and caller identity

Activities are where workflows do I/O. In a Sinew service, an activity usually sends a command or publishes an event through `IDispatcher`, so that the receiving service gets the usual outbox, dedupe and access control.

The integration installs an activity interceptor (or middleware, depending on the engine) that sets:

| Context | Value in an activity |
|---|---|
| Caller | `System`, named `workflow:<WorkflowName>`, for example `workflow:ReturnWorkflow` |
| Tenant | The tenant of the message that started the workflow |
| Correlation ID | The correlation ID of the starting message |
| Trace context | Continued from the starting message |

The routes an activity calls must accept `System` callers. Every call is audited with the workflow name, instance ID and activity.

### Activities retry

Every engine retries failed activities, and an activity can run again after it already succeeded (a worker crash before the engine recorded the result). A command sent from a retried activity gets a **new message ID** each time, so message-ID dedupe at the receiver does not catch it. Use a business key:

- Give the command an identifier derived from the workflow, not generated in the activity (for example `RefundId = ReturnId`).
- Make the receiving side deduplicate on that identifier. The inbox keys on the message ID only; a business-key dedupe attribute is not built, so use an [idempotency receipt](/guide/durability/idempotency-receipts) or an idempotent handler.

Calls from an activity are outside any store transaction, so each `PublishAsync` commits its outbox row in its own short transaction (see [publishing integration events](/guide/messaging/publishing-integration-events)). That is correct for activities: the engine's history is the record of what happened, not your database.

## Workflow code and Sinew

Workflow code (the `[WorkflowRun]` method, orchestrators) must be deterministic: engines replay it from history. Never inject `IDispatcher`, a `DbContext` or an `HttpClient` into workflow code; call them from activities. The integration's analyzers do not inspect workflow code; the engines' own analyzers and replay tests do.

## Durable Task and Dapr Workflow

The mapping configuration would be the same for each engine; only the `Use...` call and the workflow code change.

### Choosing an engine

| Engine | Choose it when | Operational cost |
|---|---|---|
| Durable Task | You run on Azure and want a managed back end (Durable Task Scheduler) or already use Durable Functions | Managed service, or a storage back end you operate |
| Temporal | You need rich workflow tooling, long histories, versioning and a mature UI, self-hosted or Temporal Cloud | A Temporal cluster (and its database), or Temporal Cloud |
| Dapr Workflow | You already run Dapr sidecars, possibly with the [Dapr transport](/guide/transports/dapr) | The Dapr runtime and its state store |

All three are open source (MIT for Temporal and the Durable Task SDKs; Apache-2.0 for Dapr and the older Durable Task Framework). Check licences and hosting terms before you commit.

## Options

| Option | Default | Effect |
|---|---|---|
| `o.Workflows.UseDurableTask(connectionStringName)` | Not configured | Registers the Durable Task client |
| `o.Workflows.UseTemporal(connectionStringName)` | Not configured | Registers the Temporal client |
| `o.Workflows.UseDaprWorkflow()` | Not configured | Registers the Dapr Workflow client |
| `o.Workflows.Start<TMessage, TWorkflow>(instanceId)` | None | Starts `TWorkflow` with the message as input |
| `o.Workflows.Signal<TMessage, TWorkflow>(instanceId, name)` | None | Signals the instance with the message as payload |

Register the engine's worker with the engine's own hosting extensions. One service can use only one engine through the integration.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Engine unavailable when starting or signalling | Transient failure; the consumer retries under its error policy; the message is not lost |
| Workflow already started | Start treated as success |
| Signal for an instance that does not exist | Quarantined as `WorkflowNotFound` |
| Crash after the engine accepted a signal | Signal sent again on redelivery (at least once) |
| Activity fails | The engine retries it with its own retry policy |
| Activity sends a command twice | Receiver dedupes on the business key |
| Access denied for an activity's command | `DispatchFailedException` with `FailureKind.Denied`; the activity fails and the engine retries. Fix the route's `[Access]` |

## Testing

Test the mappings with the Sinew test host and the workflow logic with the engine's own test tools. When an integration package is registered, the test host would replace the engine client with a recording fake, exposed as `host.Workflows`. For the workflow itself, use Temporal's time-skipping test environment, the Durable Task in-process test host or Dapr's workflow test support, and replay tests against recorded histories before deploying a changed workflow.

## Related

- [Sagas](/guide/sagas)
- [Messaging overview](/guide/messaging/)
- [Idempotency](/guide/durability/idempotency)
- [Access and caller identity](/guide/security/access)
- [Dapr transport](/guide/transports/dapr)
- [Packages](/reference/packages)
