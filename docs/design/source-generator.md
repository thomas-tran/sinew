---
title: Source generator design
description: "Design of the Sinew source generator: what the built generator emits and reports, and the endpoint, serializer, interceptor and manifest-fragment parts of the design that do not exist."
type: design
area: dispatch
verified: 5457b84
---

# Source generator design

::: info Status
Built: an incremental generator that discovers handlers, batch handlers, behaviors, hooks, validators and resource authorizers, emits one route per message (`Routes/{name}.g.cs`), one route per integration or local event, a module registration file with the lifetime from `[HandlerLifetime]` and the `[assembly: SinewModule]` attribute, closes generic handlers over the closed generic messages in the project, applies `[Use]` and `[assembly: ApplyBehavior]`, and emits the route attributes the `sinew` tool reads. It reports SNW0001 to SNW0009, SNW0011, SNW0012 and SNW0016 to SNW0018, and the analyzers SNW0201 and SNW0601 and their code fixes exist. Tested on .NET 10 and .NET 11. Verified against: snapshot, incremental-cache and compile-and-run tests, and the Native AOT publish of the samples. Not built: the host `AddSinew()` that registers every module, endpoint request delegates and OpenAPI metadata, System.Text.Json metadata for wire contracts, MCP descriptors, interceptors, the manifest fragment with contracts and bindings, saga discovery, and every other SNW rule named below. Those sections are marked and were not verified. Decision records: [ADR S1](/adr/S1-route-lookup-and-interceptors), [ADR S4](/adr/S4-generator-on-the-dotnet-10-sdk).
:::

The generator is the part of Sinew that runs at build time. It turns message records, handlers, middleware and bindings into straight-line code, DI registration, serializer metadata and a manifest, so that nothing is discovered by reflection at runtime. The analyzers that ship beside it turn design rules into build errors. [ADR-001](/design/#architecture-decision-records) records the decision to generate at compile time.

## Responsibilities

Built:

- Discover handlers, batch handlers, behaviors, hooks, validators and resource authorizers in the current compilation. Exception handlers and sagas are not discovered.
- Resolve each route: the message, its result, its handler, its `[Access]` facts and the validators, authorizers, behaviors and hooks that apply.
- Close generic handlers over the closed generic messages written in the project.
- Weave each route's pipeline at build time, applying `[Use]` and `[assembly: ApplyBehavior]` behaviors filtered by generic constraint (and namespace for the assembly attribute).
- Emit one route class per message and per event, the module registration, and one `SinewRoute` attribute per route for the `sinew` tool.
- Stay incremental: a keystroke in a handler body must not regenerate unrelated output.

Design only, not built: discover Sinew modules in referenced assemblies, expand polymorphic handlers, resolve delivery mode, ordering key accessor, topic template and admission attributes, and emit the `Send(object)` lookup table, DI constructor factories, endpoint request delegates with OpenAPI metadata, System.Text.Json metadata for every wire contract and a manifest fragment with contracts.

## Non-goals

- **Runtime extensibility.** Routes and pipelines are fixed at build time. Behaviors can check feature flags at runtime, but the set of behaviors a route has cannot change.
- **Reflection fallback.** There is no "slow path" that scans assemblies when generation is incomplete. A missing handler is a build error (SNW0001). A message whose module was not registered fails at run time with `NotFound` and code `route-not-found`.
- **Replacing other generators.** The generator does not chain into the System.Text.Json, Request Delegate or logging generators. Roslyn runs all generators against the same input compilation, so output from one generator is invisible to the others. Where Sinew needs what those generators produce, it emits equivalent code itself (see [Serializer metadata](#serializer-metadata)).

## Context

The generator and analyzers ship in the `Sinew` package under `analyzers/dotnet/cs/`. Code fixes ship in a separate assembly in the same folder, because code fixes depend on `Microsoft.CodeAnalysis.Workspaces`, which a generator must not load. `Sinew.Abstractions` carries no generator: a contracts project that references only Abstractions (including a `netstandard2.0` one) produces no generated code, and its messages are processed in the projects that reference it.

In the [component architecture](/design/#component-map) the generator feeds the dispatcher core (routes and pipelines) and the manifest tool (the `SinewRoute` attributes in the assembly). Endpoint delegates are written by the entry adapter at run time, and MCP tool descriptors are not built. The diagram shows what a feature developer writes and what the build and CI add.

![Workflow of a change: the developer writes a message and handler, the build runs the generator and analyzers and emits routes, CI checks the route manifest against the committed baseline and runs tests, and a failed build or a changed route stops the change before merge.](/diagrams/03-developer-workflow.svg)

<DiagramInteractive name="03-developer-workflow" />

**Reading the diagram.** Read it left to right, one row per place where the work happens. The top row is what you do; the next rows are what the build and CI do for you; the bottom row is where a change stops. The dashed arrow from the code fixes back to your code is an editor suggestion that you accept or not. The one thing to take away: a missing handler fails the build, and a route whose access changed fails CI until someone commits the new manifest.

1. **Message and handler.** You write the message record and its handler.
2. **Code fixes.** In the editor, code fixes convert a blocking call that `SNW0201` reports to `await`, add `[Encrypted]` to a message that `SNW0601` reports, or generate a stub for a message with no handler (`SNW0001`).
3. **Generator and analyzers.** `dotnet build` runs the source generator, which reports the diagnostics `SNW0001` to `SNW0009`, `SNW0011`, `SNW0012` and `SNW0016` to `SNW0018`. A message with no handler or a command with two handlers is an error and the build fails.
4. **Generated code.** The generator emits one route per message, the `Add{Name}Module()` registration and one `SinewRoute` attribute per route.
5. **sinew manifest check.** In CI, `sinew manifest check` reads the attributes from the built assembly without running it and compares the routes with the committed `sinew-manifest.json`. Refresh the baseline with `sinew manifest <target> --out <file>`.
6. **Tests.** CI runs the unit and integration tests, which use `TestHost` and `FakeDispatcher` for handlers and the conformance kits for stores and transports.
7. **Merge.** The pull request is ready to merge when both CI jobs pass.

| Stage | Who runs it | Input | Output | Stops the change when |
|---|---|---|---|---|
| Generator and analyzers | `dotnet build` | Your source | Routes, module, route attributes, diagnostics | An error diagnostic is reported |
| Manifest gate | CI | Built assembly and committed manifest | Exit code 0, 1 (violations) or 2 (the tool could not run) | The built routes differ from the baseline in a class named in `--fail-on` (default: any difference) |
| Tests | CI | Test projects | Pass or fail | A test fails |


## What is built

The generator is `src/Sinew.Generators/SinewGenerator.cs`, an `IIncrementalGenerator` in the `Sinew` package. Its stages are named with `WithTrackingName` and the incremental cache is tested.

| Output file | Content |
|---|---|
| `Routes/{name}.g.cs` | One route per message: the pipeline stages for the handler, behaviors, hooks, validators and authorizers the message has, in the fixed order of [dispatcher and pipeline](/design/dispatcher-and-pipeline) |
| `Routes/{name}.g.cs` (events) | One route per event, with its handlers and the publish strategy |
| `Sinew.Module.g.cs` | The `Add{Name}Module()` extension that registers handlers with the lifetime chosen by `[HandlerLifetime]` and adds each route to the route table, and `[assembly: SinewModule("{Name}")]` |
| `Sinew.Manifest.g.cs` | `[assembly: SinewRoute]` attributes that `sinew manifest` reads without loading the host |

- `{name}` is the message's full name as an identifier plus `_Route` or `_EventRoute`. A file name over 120 characters, which a closed generic message can reach, is cut and ends in 16 hex digits of a SHA-256 hash of the whole name, so it stays unique and the same in every build. The class in the file keeps the full name. A file system refuses a name over 255 characters, and `EmitCompilerGeneratedFiles` then failed the build with `CS0016`.
- The module name defaults to the last assembly name segment. Set `<SinewModuleName>` to avoid a clash; it is the only MSBuild property the generator reads (`buildTransitive/Sinew.props`).
- You register each module by calling `AddSinew()` and its own `Add{Name}Module()`. A single generated registration for all referenced projects is not built.
- Diagnostics reported by the generator: SNW0001 to SNW0009, SNW0011, SNW0012 and SNW0016 to SNW0018. SNW0201 (blocking on async) and SNW0601 (personal data in a message that is not encrypted) are separate analyzers. See the [analyzers reference](/reference/analyzers).
- **Batch handlers** (`IBatchHandler<T>` of `Sinew.Messaging`, matched by name, so the generator needs no reference to that package) are registered under the service key `Sinew.BatchHandler`. The consumer host resolves a registration without a key first, so a registration that an application writes is never replaced or duplicated. A factory creates the handler, so a container that validates registrations on build does not fail over a handler this host never subscribes. A contract that the project registers itself, found by a syntax step of its own, is left alone. The reasoning is in [ADR M13](/adr/M13-batch-processing-and-ordered-consumption#addendum-2026-12-23-the-generator-registers-batch-handlers).
- The generator builds against Roslyn 5.0 and runs in the .NET 10 SDK ([ADR S4](/adr/S4-generator-on-the-dotnet-10-sdk)).
- A type-by-type lookup is used for `Send(object)` through the route table; there are no interceptors ([ADR S1](/adr/S1-route-lookup-and-interceptors)).

## Design: data structures, algorithms and analyzers

::: warning Not built
The sections below are the original design. Where they differ from the section "What is built" above, the built section and the code are right. Endpoint delegates, JSON metadata, MCP descriptors, interceptors, the host entry point, manifest fragments with contracts and bindings, saga discovery, SNW0010, SNW0013 to SNW0015, SNW0101 to SNW0104, SNW0401, SNW0402, SNW0501 and SNW9000 do not exist in `src/`. The design also gives SNW0003, SNW0011 and SNW0012 meanings that differ from the built rules of the same number (the [analyzers reference](/reference/analyzers) lists the built ones). A rule number in the design sections below is the design's, not the built rule's.
:::

### Data structures

#### Pipeline models

Every value that flows between incremental stages is an immutable, equatable model. Models never hold `ISymbol`, `SyntaxNode`, `SemanticModel`, `Compilation` or `Location`, because those defeat caching and keep whole compilations alive in the IDE.

```csharp
internal readonly record struct EquatableArray<T>(ImmutableArray<T> Items) where T : IEquatable<T>
{
    public bool Equals(EquatableArray<T> other) => Items.AsSpan().SequenceEqual(other.Items.AsSpan());
    public override int GetHashCode() { /* combine element hashes */ }
}

internal sealed record LocationInfo(string FilePath, TextSpan Span, LinePositionSpan LineSpan);

internal sealed record MessageModel(
    string FullyQualifiedName,          // global::Shop.Orders.PlaceOrder
    MessageKind Kind,                   // Command, CommandWithResult, Query, Event, IntegrationEvent, StreamQuery
    string? ResultType,
    string? WireName, int? WireVersion, // [Message]
    AccessModel Access,
    DeliveryMode Delivery,
    OrderingKeyModel? OrderingKey,      // property name and accessor expression
    string? TopicTemplate,
    bool Transactional, IdempotencyModel? Idempotent,
    AdmissionModel? Admission, int? TimeoutSeconds, int? ExpiresSeconds,
    bool Encrypted, EquatableArray<string> PersonalDataProperties,
    bool IsPublic, LocationInfo Location);

internal sealed record HandlerModel(
    string FullyQualifiedName, string MessageType, string? ResultType,
    HandlerShape Shape,                 // Command, Query, Event, Stream, Batch, Saga
    EquatableArray<string> OpenTypeParameters,   // non-empty for open-generic handlers
    EquatableArray<ConstraintModel> Constraints,
    ConstructorModel Constructor,       // parameters, keyed-service attributes
    EquatableArray<string> UseBehaviors, // [Use(typeof(...))]
    LocationInfo Location);

internal sealed record RouteModel(
    string RouteId, MessageModel Message, HandlerModel? Handler,  // null handler: remote command or pure integration event
    EquatableArray<PipelineEntry> Pipeline,
    EquatableArray<HookModel> Hooks,
    EquatableArray<BindingModel> Bindings);
```

The route ID is the `[Message]` wire name when one exists (`orders.order-placed`), otherwise the fully qualified CLR name (`Shop.Orders.PlaceOrder`). Route IDs are the join key for the manifest, telemetry and the CLI.

#### Generated artefacts

| Artefact | File (per project) | Purpose |
|---|---|---|
| Route invokers and pipelines | `Routes/{RouteId}.g.cs`, one per route | Straight-line pipeline per route ([dispatcher and pipeline](/design/dispatcher-and-pipeline)) |
| Module registration | `Sinew.Module.g.cs` | `AddOrdersModule()` extension; DI factories; route table contributions; `[assembly: SinewModule]` |
| Host entry point | `Sinew.Host.g.cs` (executables and test projects only) | `AddSinew(...)` that registers every referenced module |
| Send-by-object table | `Sinew.TypeTable.g.cs` | Contributions to the host's `FrozenDictionary<Type, IRouteInvoker>` |
| Serializer metadata | `Contracts/{WireName}.Json.g.cs` | `JsonTypeInfo<T>` factories and polymorphism configuration |
| Endpoints | `Endpoints.g.cs` | Request delegates and metadata for `MapCommand`, `MapQuery`, `MapStream` |
| MCP tool descriptors | `McpTools.g.cs` | Tool name, description, input schema, route invoker |
| Manifest | `Sinew.Manifest.g.cs` | UTF-8 manifest fragment as an assembly attribute and a `ReadOnlySpan<byte>` property |
| Interceptors (opt-in) | `Interceptors.g.cs` | `[InterceptsLocation]` methods for direct call sites |

One file per route keeps generated diffs small and lets the IDE show a route's pipeline with "Go to definition".

### Algorithms

#### Incremental pipeline

```text
AnalyzerConfigOptions ─► GeneratorOptions (MSBuild properties)                     ─┐
ForAttributeWithMetadataName("Sinew.MessageAttribute")   ─► MessageModel   ─┤
ForAttributeWithMetadataName("Sinew.SagaAttribute")      ─► SagaModel      ─┤
CreateSyntaxProvider(class/record with base list, name filter)    ─► HandlerModel   ─┤
CreateSyntaxProvider(same, middleware interface names)            ─► MiddlewareModel─┼─► Collect ─► RouteResolver ─► RouteModel[] ─► Emit
CreateSyntaxProvider(invocations: MapCommand, MapQuery, MapStream,                   │
                     MapMcpTools, Route(..).To, Topics.Allow, Behaviors.Add) ─► BindingModel
CompilationProvider.Select(assembly attributes: ApplyBehavior)    ─► ConventionModel ─┤
CompilationProvider.Select(referenced assemblies with [SinewModule]) ─► ModuleRef ─┘
```

1. **Options.** `AnalyzerConfigOptionsProvider` reads MSBuild properties exposed through `CompilerVisibleProperty` (see [Configuration](#configuration)) into a `GeneratorOptions` record.
2. **Attribute-driven discovery.** `ForAttributeWithMetadataName` finds `[Message]` and `[Saga]` types. It uses the syntax index of attribute names, so it does not inspect unrelated nodes. `[Message]` discovery is what finds remote commands and integration events that have no local handler.
3. **Interface-driven discovery.** Handlers carry no attribute, so they need a syntax provider. The predicate is purely syntactic and cheap: a non-abstract class or record whose own base list contains a simple generic name in a fixed set (`ICommandHandler`, `IQueryHandler`, `IEventHandler`, `IStreamQueryHandler`, `IBatchHandler`, `IBehavior`, `IBeforeHandler`, `IAfterHandler`, `IAfterCommit`, `IFinallyHandler`, `IExceptionHandler`, `IExceptionAction`, `IStreamBehavior`, `IValidator`, `IResourceAuthorizer`, `IUpcaster`, `Saga`). The transform confirms the symbol against the real interface and extracts a model.
4. **Bindings.** A syntax provider selects invocations whose member name is in the binding set, then confirms that the method symbol belongs to Sinew. Arguments must be constants or `typeof` expressions to be recorded; otherwise the binding is recorded as dynamic (see [manifest](/design/manifest)).
5. **Conventions and modules.** `CompilationProvider.Select` extracts assembly-level `[ApplyBehavior]` attributes and the list of referenced Sinew modules. These selectors run on every compilation change, but they read only assembly attributes, and their equatable output stops downstream stages when nothing changed.
6. **Resolve.** All models are collected and the route resolver builds `RouteModel[]`: one route per message, handler pairing, polymorphic and open-generic expansion, pipeline weaving, ordering-key resolution and diagnostics.
7. **Emit.** `RegisterSourceOutput` writes one file per route and one file per aggregate artefact. Aggregates depend on the collected route list; per-route files depend only on their own route model, so editing one handler regenerates one route file plus the aggregates whose content actually changed.

Design assumption: semantic transforms may re-run on any compilation change, so they must be cheap and their models must compare equal when nothing relevant changed. The [Testing](#testing) section verifies this with step-tracking tests.

**Discovery limit.** A class that implements a handler interface only through a base class, or through a `using` alias, does not match the syntactic predicate. The analyzer (which sees the full semantic model) reports SNW0010, "handler interface is not declared directly on the class", with a code fix that adds it.

#### Route resolution

1. For each message type, find handlers whose message type argument is the message.
2. Commands and queries must have exactly one handler (SNW0001, SNW0002). A command with a `[Message]` name and no local handler is a **remote command** and gets an outbox-staging route instead.
3. Events may have zero or more handlers. Each handler of an integration event becomes its own consumer route (`{RouteId}#{HandlerName}`), with its own dedupe record, retries and quarantine.
4. **Polymorphic handlers.** A handler for a base type or interface (`IEventHandler<IOrderEvent>`) is added to the route of every concrete message type in the known set that converts to it.
5. **Open-generic handlers and behaviors** (`AuditHandler<T> : IEventHandler<T> where T : IAuditable`) are closed over each known message type that satisfies the constraints. As built for handlers (stage 1): the generator reads a generic handler class as a pattern over its type parameters, finds the closed generic message types whose names are written in the project's source (a syntax-provider step named `ClosedMessages`), unifies the two structurally, and checks the constraints from facts recorded about each type argument (reference or non-nullable value type, unmanaged, usable with `new()`, base types and interfaces). It does not call `ClassifyConversion`, and an `unmanaged` constraint on a generic handler is rejected (SNW0007). A handler for a bare type parameter is closed over the concrete events of the project only; for a command or query it is rejected. The known set for events is the declared events, the public events of referenced Sinew assemblies and the closed generic events written in source. A closed type that is only inferred, or written in another project, is not found. Closed types give routes IDs such as `Shop.Catalog.Create<Shop.Catalog.Product>`. Roslyn exposes no public constraint-satisfaction API, so the resolver checks constraints itself: reference or value type, `unmanaged`, `notnull`, `new()`, base class, and interface implementation through `Compilation.ClassifyConversion`.
6. The **known set** is: messages declared or used as handler type arguments in this compilation, `[Message]` types in this compilation, and message types listed in the manifests of referenced modules.
7. **Ordering key.** In order: `[OrderingKey]` property, then constant `o.Ordering.ByMessage<T>(e => e.Prop)` and `ByProperty(...)` calls found by the binding provider, then the saga correlation property. The generator emits a typed accessor (`static string Key(OrderPlaced m) => m.OrderId.ToString("N")`), so ordering never uses reflection. More than one `[OrderingKey]` is SNW0301.

#### Pipeline weaving

The fixed stages are always present in the same order (telemetry, admission, access guard, rate limit, validation, resource authorization, behaviors, unit of work, handler). The rate limit and the unit of work are not built; the built order is in [dispatcher and pipeline](/design/dispatcher-and-pipeline#stage-order). Stages that do nothing for a route are omitted from its generated code, not skipped at runtime: an internal query with no validator, no authorizer and no behaviors compiles to telemetry, admission, a caller-present check and the handler call.

Behaviors are collected from four sources and filtered by generic constraint. As built, the constraints of both `TMessage` and `TResult` are checked from the same facts as for generic handlers: `int?` does not satisfy `struct`, and a type with `required` members does not satisfy `new()` unless its constructor has `[SetsRequiredMembers]`. `notnull` and nullable annotations are not checked, because the compiler only warns about them.

| Source | Example | Scope |
|---|---|---|
| Attribute on message or handler | `[Use(typeof(FraudCheck<,>))]` | That route |
| Assembly attribute with namespace filter | `[assembly: ApplyBehavior(typeof(TenantAudit<,>), Namespace = "Shop.Orders.*", Order = 200)]` | Routes compiled in that assembly, or in assemblies that reference a conventions assembly declaring it |
| Global registration | `o.Behaviors.Add(typeof(Timing<,>), Order = 100)` | Routes compiled in the host project, and module routes whose message type the host can reference |
| Hooks and exception handlers | `IBeforeHandler<CancelOrder>` | Discovered; no registration |

Ordering is deterministic: by `Order` ascending, then by source (attribute, assembly, global), then by fully qualified type name. The woven list is written to the route manifest as the route's `pipeline` (built), so removing a behavior from a route shows up in review. An event route has no behaviors, so an assembly attribute whose namespace filter leaves it only the events of the project is reported (SNW0017, built); a namespace with no messages and an attribute without a filter are not. Built ordering: by `Order` ascending, then by type name; the host-wide registration is not built.

#### Generic static slots and the type table

Not built. The dispatcher finds a route through a `RouteTable`, a frozen dictionary from message type to route that is built from the registered modules the first time a dispatcher is resolved ([ADR S1](/adr/S1-route-lookup-and-interceptors)). The design below is the earlier plan.

Each route gets a stateless invoker singleton. The dispatcher finds it without hashing on the common paths:

```csharp
// In Sinew (core), simplified
public static class EventSlot<TEvent> where TEvent : IEvent
{
    public static IEventRoute<TEvent>? Route;                  // set once by module registration
}

public static class ResultSlot<TResult>
{
    public static Type? SingleMessageType;                      // most result types belong to one message
    public static IRouteInvoker<TResult>? SingleInvoker;
    public static FrozenDictionary<Type, IRouteInvoker<TResult>>? Many;
}
```

- `PublishAsync<TEvent>` reads `EventSlot<TEvent>.Route` and checks `evt.GetType() == typeof(TEvent)`; a derived runtime type falls back to the type table.
- `SendAsync<TResult>(ICommand<TResult>)` has no generic parameter for the message type, so it reads `ResultSlot<TResult>`: when one message type produces `TResult` (for example `OrderReceipt` from `PlaceOrder`), the check is a single type-handle comparison. Otherwise it looks up `Many`.
- `SendAsync(object)` and void `SendAsync(ICommand)` use the host's `FrozenDictionary<Type, IRouteInvoker>` built once at startup from every module's contributions.

Invariant: static slots hold only stateless generated code. Per-host state (enabled routes, DI container, options, host behaviors) lives in the host's route table, reached through the dispatch scope. Several hosts in one process, such as parallel test hosts, never share configuration. A host that does not include a module fails with `NotFound` for that module's routes, even though the static slot is populated.

#### DI registration

As built, the module registers each handler, validator, authorizer, hook and behavior type with `TryAdd{Lifetime}<T>(services)` and the container constructs it. The lifetime follows `[HandlerLifetime]` on a handler; validators, hooks and behaviors stay scoped. A singleton whose largest constructor takes a service known to be scoped is SNW0005. Routes resolve every handler from the dispatch scope whatever its lifetime. This is the `Sinew.Module.g.cs` of the generator snapshot test (`tests/Sinew.Generators.Tests/Snapshots/Module.verified.txt`), without the `global::` prefixes:

```csharp
[assembly: SinewModule("Orders")]

namespace Microsoft.Extensions.DependencyInjection;

public static class OrdersModuleServiceCollectionExtensions
{
    public static IServiceCollection AddOrdersModule(this IServiceCollection services)
    {
        ServiceCollectionDescriptorExtensions.TryAddScoped<Shop.Orders.PlaceOrderHandler>(services);
        ServiceCollectionDescriptorExtensions.TryAddScoped<Shop.Orders.PlaceOrderValidator>(services);
        ServiceCollectionDescriptorExtensions.TryAddScoped<Shop.Orders.ReserveStock>(services);
        ServiceCollectionDescriptorExtensions.TryAddScoped<Shop.Orders.SendConfirmation>(services);
        Sinew.ServiceCollectionExtensions.AddSinewRoute(services, Sinew.Generated.Shop_Orders_PlaceOrder_Route.Instance);
        Sinew.ServiceCollectionExtensions.AddSinewEventRoute(services, Sinew.Generated.Shop_Orders_OrderPlaced_EventRoute.Instance);
        return services;
    }
}
```

Not built: constructor factories (`new Handler(sp.GetRequiredService<...>())`), `[ActivatorUtilitiesConstructor]` selection and `[FromKeyedServices]` handling. The container does those today.

#### Cross-project module discovery

1. Every project that contains routes emits `[assembly: SinewModule(typeof(...))]` and a public `Add{Module}Module()` extension. The module name comes from `SinewModuleName`, defaulting to the last segment of the assembly name (`Shop.Orders` gives `AddOrdersModule`).
2. An executable or test project's generator reads `compilation.SourceModule.ReferencedAssemblySymbols`, keeps those that carry `SinewModuleAttribute`, and emits `AddSinew(...)` that calls each module's registration in a stable order (by assembly name), then registers the host's own routes. This is compile-time symbol inspection, not reflection, and it works under Native AOT because the result is plain method calls.
3. The module attribute also carries the module's manifest fragment, which the host's generator uses to extend the known message set for open-generic expansion and to merge the manifest.

Two modules with the same module name produce SNW0013 in the host.

#### Serializer metadata

Every wire contract (integration events, remote commands, their replies, and types reachable from them) needs System.Text.Json metadata for Native AOT. Because the System.Text.Json generator cannot see Sinew's output, the generator emits `JsonTypeInfo<T>` factories itself, using the public `JsonMetadataServices` API that source-generated contexts are built on. Code compiled against that API must keep running on later System.Text.Json versions, which is why it is a stable target.

- Supported contract shapes: records and classes with public properties or primary constructors, primitives, `Guid`, `DateTimeOffset`, `decimal`, enums, nullable value types, arrays, `List<T>`, `IReadOnlyList<T>`, dictionaries with string keys, nested contracts, closed hierarchies, and properties with `[JsonConverter]` (the converter is instantiated directly).
- Serializer options are fixed per contract set and recorded in the manifest: camelCase names unless `[JsonPropertyName]` is present, enums as strings, `null` properties omitted, `RespectNullableAnnotations = true`, `RespectRequiredConstructorParameters = true`, unknown members skipped. The schema compatibility rules in [manifest](/design/manifest) assume these options.
- **Escape hatch.** If the compilation declares a `JsonSerializerContext` with `[JsonSerializable(typeof(T))]` for a contract, the generator uses that context's `JsonTypeInfo` for `T` instead. Unsupported shapes without such a context produce SNW0014 with a code fix that creates the context.
- **Polymorphism.** On `net10.0` the emitted metadata fills `JsonPolymorphismOptions.DerivedTypes` for every closed hierarchy, which is the configuration `[JsonDerivedType]` would produce. On `net11.0` it uses System.Text.Json's closed-hierarchy support. Invariant: the wire shape (discriminator property name and values) is identical on both targets, because a .NET 10 producer and a .NET 11 consumer exchange the same messages. A conformance test serializes every contract on both targets and compares bytes.

#### Endpoints and OpenAPI metadata

ASP.NET Core's Request Delegate Generator intercepts `MapPost` calls in user source; it cannot see calls in Sinew's generated code. The generator therefore emits a complete `RequestDelegate` per binding (bind route values, query and body with the contract's `JsonTypeInfo`, read `Idempotency-Key`, build the `CallerContext`, call `TrySendAsync`, map `DispatchResult<T>` to a result) and attaches metadata to the endpoint builder:

- `IAcceptsMetadata` for the request body, `IProducesResponseTypeMetadata` for the result (202 or 200) and for ProblemDetails responses (400, 403, 404, 409, 429, 503);
- operation ID equal to the route ID, tags from the module name, summary from the message's XML documentation comment when present;
- the Sinew JSON metadata resolver is added to the HTTP JSON options, so the OpenAPI document generator describes request and response schemas without reflection.

#### Interceptors (optional)

Interceptors have been stable since the .NET 9.0.2xx SDK. When `SinewInterceptors` is `true`, the generator rewrites direct calls whose argument's static type is a concrete, known message type:

```csharp
// <auto-generated/> Interceptors.g.cs (illustrative)
namespace Sinew.Generated.Interceptors;

file static class DispatchInterceptors
{
    [global::System.Runtime.CompilerServices.InterceptsLocation(1, "kQ3uY8...")]   // from GetInterceptableLocation
    public static global::System.Threading.Tasks.ValueTask<global::Shop.Orders.OrderReceipt> SendAsync_PlaceOrder(
        this global::Sinew.IDispatcher dispatcher,
        global::Sinew.ICommand<global::Shop.Orders.OrderReceipt> command,
        global::System.Threading.CancellationToken ct = default)
        => dispatcher is global::Sinew.Infrastructure.Dispatcher d
            ? global::Sinew.Generated.Routes.PlaceOrder_Route.Instance.InvokeAsync(d.Scope, (global::Shop.Orders.PlaceOrder)command, ct)
            : dispatcher.SendAsync(command, ct);   // FakeDispatcher and other implementations
}
```

- Locations come from `SemanticModel.GetInterceptableLocation`, emitted as `[InterceptsLocation(version, data)]`.
- The package's build props add `Sinew.Generated.Interceptors` to `InterceptorsNamespaces` when the property is on.
- Not intercepted: calls through a variable typed as a base interface, generic methods whose message type is a type parameter, method groups and delegates, calls in other (precompiled) assemblies, and calls inside other generators' output such as Razor components. These use the generic static slot, which remains the baseline.
- The interceptor falls back to the interface call for any `IDispatcher` that is not the framework's implementation, so `FakeDispatcher` keeps recording.

Whether to keep interceptors at all is an open decision (architecture section 19): they must show a measured gain over the static slot and acceptable IDE behaviour.

#### Manifest data

The generator serializes the module's manifest fragment (routes, access, contracts with schemas, pipelines, topics, compile-time bindings) to UTF-8 JSON and emits it twice: as an `[assembly: SinewManifest("...")]` attribute, which the CLI reads with `System.Reflection.Metadata` without loading or executing the assembly, and as a `ReadOnlySpan<byte>` property, which the host reads at startup without allocating a string. Output is canonical (sorted keys and arrays) so the same source always produces byte-identical manifests. The format is defined in [manifest](/design/manifest).

### Analyzer architecture

| Concern | Design |
|---|---|
| Where rules run | Separate `DiagnosticAnalyzer` classes, not generator-reported diagnostics, for everything the IDE should show while typing. The generator reports only resolution failures it alone can detect |
| Global rules | The design's SNW0003 (broadcast message type with no handler) and SNW0501, like the built SNW0001 and SNW0002, need the whole compilation: `RegisterCompilationStartAction` collects symbols, `RegisterCompilationEndAction` reports. These run on full builds and in the IDE's background analysis |
| Manifest rules | SNW0103 and SNW0104 read the committed `sinew.manifest.json` from `AdditionalFiles` and compare it with the current compilation's model, so access widening and breaking schema changes show in the IDE before CI |
| Shared logic | Analyzers and generator share the model-building code (one assembly), so a rule and the code it guards cannot disagree |
| Generated code | Analyzers run with `GeneratedCodeAnalysisFlags.None`; generated files are excluded from user-facing rules |
| Code fixes | Separate assembly: insert `[Access(Policy = "")]`, derive a `[Message]` name from the namespace, convert `.Result` to `await`, add `[Encrypted]`, generate a handler stub, add the handler interface directly (SNW0010), create a serializer context (SNW0014) |

The complete rule list is in [analyzers](/reference/analyzers).

### Concurrency and failure analysis

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Generator throws on unexpected input | Caught at each stage boundary | Report SNW9000 with the exception type and the route being processed; emit nothing for that route | The build fails with a diagnostic, never with a compiler crash or a silently missing route |
| Handler hidden behind a base class or alias | SNW0010 in the analyzer | Code fix adds the interface | Every handler the analyzer sees is a route |
| Two routes claim one wire name and version | Resolver | SNW0015 error naming both types | A (name, version) pair maps to one contract |
| Compact-envelope type key collision (32-bit) | Resolver, across the known set | Error; rename or version the contract | No two allowlisted contracts share a type key ([envelope and codecs](/design/envelope-and-codecs)) |
| Module referenced twice under different names | Host generator | SNW0013 | One registration per module |
| Consumer uses a language version older than C# 12 | Options stage | Design: an error. Not built; the built SNW0011 is a different rule | Generated code always compiles |
| Stale interceptor location after an edit | Roslyn reports a location mismatch | Next generator run re-emits locations; the IDE may show a transient error | Builds from a clean state are always consistent |
| Contract shape not supported by emitted metadata | Resolver | SNW0014 with code fix | Every wire contract is AOT-serializable |

### Performance considerations

- **Build-time targets:** an edit that changes no model must not regenerate routes, and generation must stay fast for a large project. No generator timings are recorded.
- Models are small records with structural equality; `EquatableArray<T>` avoids reference-equality cache misses on `ImmutableArray<T>`.
- No `Compilation` or symbols are captured in models, so old compilations can be collected.
- Emission uses one pooled `StringBuilder` per output file with an indentation helper; no Roslyn syntax factory, which is several times slower for large outputs.
- Per-route files mean the compiler re-binds only changed files in the IDE.
- Runtime effect of generated code: no reflection, no `MakeGenericType`, no `Activator`, no runtime code generation; the samples are published with Native AOT in CI.

### Configuration

MSBuild properties, exposed to the generator through `CompilerVisibleProperty` in the package's build props. Only `SinewModuleName` is built. The other properties are design.

| Property | Default | Meaning |
|---|---|---|
| `SinewModuleName` | Last segment of the assembly name | Name used for `Add{Name}Module()` and in the manifest |
| `SinewHost` | `true` for `OutputType` `Exe`, and for test projects | Emit `AddSinew(...)` and merge referenced modules |
| `SinewInterceptors` | `false` | Emit interceptors for direct call sites |
| `SinewEmitManifest` | `true` | Embed the manifest fragment |
| `SinewEmitEndpoints` | `true` when the project references `Sinew.AspNetCore` | Emit request delegates for bindings |
| `EmitCompilerGeneratedFiles` | `false` (MSBuild standard) | Write generated files to `obj/` for inspection |

### Observability

- Generated types carry `[GeneratedCode("Sinew.Generators", "1.0")]`. The manifest does not record the generator version.
- Build timing is visible through the standard compiler switches (`-p:ReportAnalyzer=true` and binary logs), which report time per generator and analyzer.
- `sinew explain Shop.Orders.PlaceOrder src/Orders.Api` prints the route's access and pipeline stages from the route attributes the generator emitted.
- At runtime, generated code calls the core's telemetry stage; it adds no telemetry of its own.

### Testing

| Layer | How |
|---|---|
| Snapshot tests | Run the generator through `CSharpGeneratorDriver` on small input projects (the e-commerce messages) and compare every output file with approved snapshots. A snapshot change is reviewed like code |
| Incremental caching | Name each stage with `WithTrackingName`, run the driver, apply an edit (handler body, unrelated file, attribute change) and assert each stage's `IncrementalStepRunReason` (`Cached` or `Unchanged` where expected) |
| Analyzer tests | `Microsoft.CodeAnalysis.Testing` verifiers for the SNW0201 analyzer and its two code fixes (`tests/Sinew.Analyzers.Tests`). The generator's diagnostics are tested in `tests/Sinew.Generators.Tests` |
| Compile and run | The emitted code is compiled in the generator tests, and the unit tests in `tests/Sinew.Tests` run generated routes through the real dispatcher on every target framework |
| AOT | CI publishes the samples (`GettingStarted`, `GenericHandlers`, `ShopApi`, `MessagingAot`) with Native AOT |
| Serializer parity | Not built: the generator emits no serializer metadata |
| Determinism | Two clean builds produce byte-identical generated files and manifests |

#### Roslyn version policy

- The generator is built against the `Microsoft.CodeAnalysis.CSharp` version that ships with the .NET 10 SDK. It therefore loads in .NET 10 and later SDKs and in Visual Studio 2026.
- APIs newer than that Roslyn version are not used, even when building with the .NET 11 SDK.
- The generator tests compile the emitted code and fail on any compile error or warning in generated files. A language-version check on the consumer project is not built.
- When .NET 12 ships, the generator moves to the .NET 12 SDK's Roslyn only in a release that drops .NET 10 SDK support ([versioning and compatibility](/design/versioning-and-compatibility)).

### Open questions

- Interceptors: keep, or rely on static slots only (needs measured gain and IDE behaviour data).
- Global behaviors registered in the host cannot be woven into module routes whose message types are internal to the module. Options: require conventions assemblies (`[assembly: ApplyBehavior]`) for cross-module behaviors, or emit a host behavior slot per route. The current design reports such routes in the manifest.
- Emitting System.Text.Json metadata ourselves is a maintenance cost. The alternative, a code-fix-created serializer context in each project, adds a file developers must keep.
- Whether to emit the manifest fragment compressed for very large services.

### Related

- [Dispatcher and pipeline](/design/dispatcher-and-pipeline)
- [Manifest](/design/manifest)
- [Analyzers](/reference/analyzers)
- [Handlers](/guide/handlers/)
- [Messages](/guide/messages)
- [Supported .NET versions](/introduction/target-frameworks)
