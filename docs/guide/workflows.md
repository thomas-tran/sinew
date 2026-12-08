---
title: "Workflows"
description: "When a saga is not enough, and the status of workflow-engine support."
type: concept
area: workflows
verified: af13b92
---

# Workflows

::: warning Status: not built
No workflow engine integration exists in `src`. Use [lightweight sagas](/guide/messaging/lightweight-sagas) for multi-step processes. Everything below is a design target, not a feature, and the code samples on this page are not compiled.
:::


Some business processes are too long or too human for a saga: a return that waits two weeks for a parcel and then for a warehouse inspection, a fraud review that waits for an analyst, a seller onboarding that spans several days of checks. Sinew does not build a workflow engine for these. It integrates with three existing ones (Durable Task, Temporal and Dapr Workflow) so that Sinew messages start and signal workflows, and workflow steps send Sinew commands with the usual access checks, outbox and idempotency.

## When to use a workflow engine

| Use | When | E-commerce example |
|---|---|---|
| A plain handler | One step, one service | `PlaceOrder` |
| A [saga](/guide/sagas) | A few steps across services, minutes long, compensation, no people | Checkout: reserve stock, authorize payment, confirm |
| A workflow engine | More than about five steps, many branches, days or weeks, human input, versioned definitions | Returns, fraud review, seller onboarding, multi-step AI agent jobs |

Signs that a saga should become a workflow:

- Its state machine needs a diagram to follow, or its handlers grow `if` chains on a `Stage` property.
- It waits for a person (an inspection, an approval).
- It has several timers measured in days.
- You need to change its logic while old instances are still running.
- Support staff ask "where is this return?" and need a per-instance history to answer.

Sagas and workflows coexist. Checkout stays a saga; returns become a workflow; both speak Sinew messages.

## Packages

| Package | Engine | Engine SDK it builds on |
|---|---|---|
| `Sinew.Workflows.DurableTask` | Durable Task (Durable Task Scheduler, Azure Durable Functions back ends) | `Microsoft.DurableTask.Client`, `Microsoft.DurableTask.Worker` |
| `Sinew.Workflows.Temporal` | Temporal (self-hosted or Temporal Cloud) | `Temporalio`, `Temporalio.Extensions.Hosting` |
| `Sinew.Workflows.Dapr` | Dapr Workflow | `Dapr.Workflow` |

You write workflows with the engine's own SDK. The integration adds three things:

1. **Start and signal from messages.** Map a message type to "start this workflow" or "signal this workflow instance". The mapping runs as a durable consumer, after the message's transaction commits.
2. **Caller identity in activities.** Activities run with a `System` caller named after the workflow, and with the tenant captured when the workflow started, so `IDispatcher` calls from activities pass access checks and are audited.
3. **Telemetry.** Correlation ID and trace context flow from the starting message into the workflow and back out through activities.

## Quick start

A customer requests a return. The Orders service publishes `ReturnRequested`; a returns workflow sends a label, waits up to 14 days for the parcel, waits for a warehouse inspection, then refunds or rejects.

```csharp
// Contracts
[Message("orders.return-requested", Version = 1)]
public sealed record ReturnRequested(Guid ReturnId, Guid OrderId, IReadOnlyList<OrderLine> Lines) : IIntegrationEvent;

[Message("shipping.return-parcel-received", Version = 1)]
public sealed record ReturnParcelReceived(Guid ReturnId, string Condition) : IIntegrationEvent;

[Message("orders.return-inspected", Version = 1)]
public sealed record ReturnInspected(Guid ReturnId, bool Approved, decimal RefundAmount) : IIntegrationEvent;

[Message("payments.refund-payment", Version = 1)]
[Dedupe(Key = nameof(RefundPayment.RefundId))]           // activities can retry: dedupe on the business key
public sealed record RefundPayment(Guid RefundId, Guid OrderId, decimal Amount) : ICommand;
```

```csharp
// Returns service: Program.cs
builder.Services.AddSinew(o =>
{
    o.UsePostgreSql(connectionStringName: "Returns");
    o.AddTransport("events", t => t.UseKafka("Kafka"));
    o.Route("orders.*").To("events");
    o.Route("shipping.*").To("events");

    o.Workflows.UseTemporal("Temporal");                                    // connection string name

    o.Workflows.Start<ReturnRequested, ReturnWorkflow>(m => $"return-{m.ReturnId}");
    o.Workflows.Signal<ReturnParcelReceived, ReturnWorkflow>(m => $"return-{m.ReturnId}", "ParcelReceived");
    o.Workflows.Signal<ReturnInspected, ReturnWorkflow>(m => $"return-{m.ReturnId}", "Inspected");
});

builder.Services
    .AddHostedTemporalWorker("temporal:7233", "default", "returns")
    .AddScopedActivities<ReturnActivities>()
    .AddWorkflow<ReturnWorkflow>();
```

```csharp
// The workflow: plain Temporal code
[Workflow]
public sealed class ReturnWorkflow
{
    private ReturnParcelReceived? parcel;
    private ReturnInspected? inspection;

    [WorkflowRun]
    public async Task<string> RunAsync(ReturnRequested request)
    {
        var options = new ActivityOptions { StartToCloseTimeout = TimeSpan.FromMinutes(1) };

        await Workflow.ExecuteActivityAsync(
            (ReturnActivities a) => a.SendReturnLabelAsync(request.ReturnId, request.OrderId), options);

        if (!await Workflow.WaitConditionAsync(() => parcel is not null, TimeSpan.FromDays(14)))
        {
            await Workflow.ExecuteActivityAsync(
                (ReturnActivities a) => a.CloseReturnAsync(request.ReturnId, "ParcelNotReceived"), options);
            return "Expired";
        }

        await Workflow.WaitConditionAsync(() => inspection is not null);   // a person inspects the item

        if (!inspection!.Approved)
        {
            await Workflow.ExecuteActivityAsync(
                (ReturnActivities a) => a.CloseReturnAsync(request.ReturnId, "Rejected"), options);
            return "Rejected";
        }

        await Workflow.ExecuteActivityAsync(
            (ReturnActivities a) => a.RefundAsync(request.ReturnId, request.OrderId, inspection.RefundAmount), options);
        return "Refunded";
    }

    [WorkflowSignal("ParcelReceived")]
    public Task ParcelReceivedAsync(ReturnParcelReceived m) { parcel = m; return Task.CompletedTask; }

    [WorkflowSignal("Inspected")]
    public Task InspectedAsync(ReturnInspected m) { inspection = m; return Task.CompletedTask; }
}
```

```csharp
// Activities: do the I/O through Sinew
public sealed class ReturnActivities(IDispatcher dispatcher)
{
    [Activity]
    public async Task RefundAsync(Guid returnId, Guid orderId, decimal amount)
    {
        var ct = ActivityExecutionContext.Current.CancellationToken;
        // RefundId = ReturnId: a retried activity sends the same business key
        await dispatcher.SendAsync(new RefundPayment(returnId, orderId, amount), ct);
    }

    [Activity]
    public Task SendReturnLabelAsync(Guid returnId, Guid orderId) => /* ... */ Task.CompletedTask;

    [Activity]
    public Task CloseReturnAsync(Guid returnId, string reason) => /* ... */ Task.CompletedTask;
}
```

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

```csharp
// Orders service: the return is recorded and the workflow start is staged together
[Transactional]
public sealed class RequestReturnHandler(OrdersDb db, IDispatcher dispatcher) : ICommandHandler<RequestReturn>
{
    public async ValueTask HandleAsync(RequestReturn cmd, CancellationToken ct)
    {
        var ret = OrderReturn.Create(cmd.OrderId, cmd.Lines);
        db.Returns.Add(ret);
        await dispatcher.PublishAsync(new ReturnRequested(ret.Id, cmd.OrderId, cmd.Lines), ct);
    }
}
```

Start and signal mappings accept messages that arrive durably: integration events, remote commands, and events on durable [local queues](/guide/messaging/local-queues).

### Duplicate signals

The call to the engine is not part of the consumer's database transaction. If the process crashes after the engine accepted a signal but before the dedupe record committed, the message is redelivered and the signal is sent again. Starts are safe (the instance ID makes them idempotent); **signals are at least once**. Write signal handlers so that receiving the same signal twice does nothing new, as the quick start does by assigning a field.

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

- Give the command an identifier derived from the workflow, not generated in the activity (`RefundId = ReturnId` above).
- Mark the receiving side with `[Dedupe(Key = nameof(RefundPayment.RefundId))]`, so the inbox is keyed on it.

Calls from an activity are outside any `[Transactional]` route, so each `SendAsync` or `PublishAsync` commits its outbox row in its own short transaction (analyzer SNW0202 reports this as information). That is correct for activities: the engine's history is the record of what happened, not your database.

## Workflow code and Sinew

Workflow code (the `[WorkflowRun]` method, orchestrators) must be deterministic: engines replay it from history. Never inject `IDispatcher`, a `DbContext` or an `HttpClient` into workflow code; call them from activities. The integration's analyzers do not inspect workflow code; the engines' own analyzers and replay tests do.

## Durable Task and Dapr Workflow

The mapping configuration is the same for each engine; only the `Use...` call and the workflow code change.

```csharp
// Durable Task
o.Workflows.UseDurableTask("DurableTask");
o.Workflows.Start<ReturnRequested, ReturnOrchestrator>(m => $"return-{m.ReturnId}");
o.Workflows.Signal<ReturnParcelReceived, ReturnOrchestrator>(m => $"return-{m.ReturnId}", "ParcelReceived");

[DurableTask]
public sealed class ReturnOrchestrator : TaskOrchestrator<ReturnRequested, string>
{
    public override async Task<string> RunAsync(TaskOrchestrationContext context, ReturnRequested request)
    {
        await context.CallActivityAsync(nameof(SendReturnLabel), request);
        try
        {
            await context.WaitForExternalEvent<ReturnParcelReceived>("ParcelReceived", TimeSpan.FromDays(14));
        }
        catch (TaskCanceledException)
        {
            await context.CallActivityAsync(nameof(CloseReturn), request.ReturnId);
            return "Expired";
        }
        // ... inspection and refund as in the Temporal example
        return "Refunded";
    }
}
```

```csharp
// Dapr Workflow
o.Workflows.UseDaprWorkflow();
o.Workflows.Start<ReturnRequested, ReturnDaprWorkflow>(m => $"return-{m.ReturnId}");
o.Workflows.Signal<ReturnParcelReceived, ReturnDaprWorkflow>(m => $"return-{m.ReturnId}", "ParcelReceived");

public sealed class ReturnDaprWorkflow : Workflow<ReturnRequested, string>
{
    public override async Task<string> RunAsync(WorkflowContext context, ReturnRequested request)
    {
        await context.CallActivityAsync(nameof(SendReturnLabelActivity), request);
        var parcel = await context.WaitForExternalEventAsync<ReturnParcelReceived>("ParcelReceived", TimeSpan.FromDays(14));
        // ...
        return "Refunded";
    }
}
```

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

Register the engine's worker with the engine's own hosting extensions, as in the quick start. One service can use only one engine through the integration.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Engine unavailable when starting or signalling | Transient failure; the consumer retries under its error policy; the message is not lost |
| Workflow already started | Start treated as success |
| Signal for an instance that does not exist | Quarantined as `WorkflowNotFound` |
| Crash after the engine accepted a signal | Signal sent again on redelivery (at least once) |
| Activity fails | The engine retries it with its own retry policy |
| Activity sends a command twice | Receiver dedupes on the business key |
| Access denied for an activity's command | `DispatchException` with `FailureKind.Denied`; the activity fails and the engine retries. Fix the route's `[Access]` |

## Testing

Test the mappings with the Sinew test host and the workflow logic with the engine's own test tools.

```csharp
[Fact]
public async Task A_return_request_starts_one_workflow()
{
    await using var host = await TestHost.StartAsync(s => s.AddReturnsModule());

    await host.ExecuteAndWaitAsync(() => host.DeliverAsync(new ReturnRequested(returnId, orderId, lines)));
    await host.ExecuteAndWaitAsync(() => host.DeliverAsync(new ReturnParcelReceived(returnId, "Good")));

    host.Workflows.Started<ReturnWorkflow>().Should().ContainSingle(w => w.InstanceId == $"return-{returnId}");
    host.Workflows.Signalled<ReturnWorkflow>("ParcelReceived").Should().ContainSingle();
}
```

When an integration package is registered, the test host replaces the engine client with a recording fake, exposed as `host.Workflows`. For the workflow itself, use Temporal's time-skipping test environment, the Durable Task in-process test host or Dapr's workflow test support, and replay tests against recorded histories before deploying a changed workflow.

## Related

- [Sagas](/guide/sagas)
- [Messaging overview](/guide/messaging/)
- [Idempotency](/guide/durability/idempotency)
- [Access and caller identity](/guide/security/access)
- [Dapr transport](/guide/transports/dapr)
- [Packages](/reference/packages)
