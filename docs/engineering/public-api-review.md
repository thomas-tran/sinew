# Public API review aid

Release gate 1 ([v1 plan](v1-plan.md)) says the `PublicAPI.Unshipped.txt` files move to `Shipped` only after a review that looks for members that are more visible than intended. This page is the input to that review. It lists what is public, flags what looks too visible, and gives a recommendation for each flag. **It moves nothing to `Shipped`.** The one exception to "no code changed" is B5 (`SagaState` setters made `internal`, a small unshipped change with a test). The owner decides every other item.

Generated on 2026-12-07 from the 16 `PublicAPI.Unshipped.txt` files at commit `3f9166e` plus the changes on `wt/release-readiness` (only B5 touches the API). 267 public types, 1907 members. The tables below came from a script that reads those files and the sources; the judgements in the Rec. and Note columns and in the findings are mine and were checked against the code where a note says so. A type with no Rec. was not judged, only measured.

## How to read it

- Everything is unshipped, so any item can still change without a breaking-change cost. After the move to `Shipped`, a removal or signature change breaks package validation ([SUPPORT.md](../../SUPPORT.md)).
- "Used by" comes from a word match of the type name in other projects, so a common name can over-count and a use through a base type or a variable of `var` type is still found by its declaration. Test projects other than the type's own count as a use only to show who depends on it; whether a test needs a type to be public is a different question (`Sinew.Messaging` and `Sinew` already grant `InternalsVisibleTo` to their own test projects).
- Status 2026-12-07 (branch `wt/api-shape`): decisions A2, A3, A4, A6, A7, B1, D1 and D2 are implemented. The findings table and the per-package rows below keep the review's counts and member lists from before those changes, with a note on each affected row; `PublicAPI.Unshipped.txt` is the current list.
- Recommendations: **Keep** (looks right, with the reason), **Hide** (keep public, add `EditorBrowsable(Never)`), **Internal?** (no use found that needs it public), **Review** (a design question), **Owner** (a decision with a cost the owner should weigh).

## Findings

Ordered by what I would look at first. Confidence says how sure I am that the item is real; the severity is for the 1.0 freeze, not for security.

### A. Types that look more visible than intended

| # | Item | Evidence | Recommendation | Confidence |
|---|---|---|---|---|
| A1 | `AttributeValidationEngine` (Sinew.Validation) | Public sealed class, no public members, internal ctor. It is public because the protected ctor of `AttributeValidator<T>` takes it, and the documented validator pattern is `public sealed class PlaceOrderValidator(AttributeValidationEngine engine) : AttributeValidator<PlaceOrder>(engine);` (`docs/guide/handlers/validation.md`, `tests/Sinew.Validation.Tests/Shop.cs`). The generator finds validators as hand-written classes, so hiding the engine would change that pattern | **Decided: keep public** (owner, 2026-12-07). Say in the XML comment that it exists only to be injected. Freezing it freezes no members | High |
| A2 | `BackoffPolicy` (Sinew.Messaging) | Only `OutboxRelay` uses it; no other project references it | **Done: made internal** (decision A2) | High |
| A3 | `SagaTimeout` (Sinew.Messaging) | Users never construct it; `SagaContracts.AddSagaTimeouts` registers it | **Done: made internal**, `SagaContracts.TimeoutWireName` kept public (decision A3) | Medium |
| A4 | `JsonContractCodec<T>` (Sinew.Messaging) | Constructed only inside `ContractRegistryBuilder`; `IContractCodec<T>` is the extension point | **Done: made internal** (decision A4); a custom codec implements `IContractCodec<T>` | Medium |
| A5 | `SagaHost` (Sinew.Messaging) | Nothing in `src` registers or resolves it. `samples/AspireShop/AspireShop.Notifications/OrderSagaService.cs` and `tests/Sinew.Messaging.Tests/DocSamples/MessagingSamples.cs` construct it by hand, and `SinewMessagingBuilder` has no saga registration method | **Decided: keep public** (owner, 2026-12-07). Manual wiring is the only way to host a saga today. An `AddSaga` registration method is a possible 1.1 feature | High |
| A6 | Public constructors of DI-resolved services: `MessageConsumer`, `MessageSerializer`, `MessageStager`, `OutboxRelay`, `AzureServiceBusTransport`, `AzureStorageQueuesTransport`, `ServiceBusTriggerAdapter`, `SubscriptionSinks`, `ReceiverMonitor` | Each constructor parameter becomes a frozen signature at 1.0; adding a dependency later is a breaking change. Several samples reference these types (by hand or from DI, not checked per sample) | Where the registration method covers every supported use, make the constructor internal. Keep those a sample proves manual wiring for. **Done (decision A6):** the constructors of `AzureServiceBusTransport`, `AzureStorageQueuesTransport` and `ServiceBusTriggerAdapter` are internal, with `InternalsVisibleTo` for their test projects and `Sinew.Interop.Tests`; those of `MessageConsumer`, `MessageSerializer`, `MessageStager` and `OutboxRelay` stay public | Medium |
| A7 | `SinewModuleAttribute`, `DispatchScope` (Sinew) | Generator-facing, but not `EditorBrowsable(Never)` like `Route`, `EventRoute`, `RouteSupport`, `StreamRoute` | **Done: hidden** with `EditorBrowsable(Never)` (decision A7) | High |
| A8 | `Sinew.Infrastructure.AccessLevel`, `RouteKind`, `RouteDescriptor` | Read by `Sinew.Tool` and the manifest; visible in IntelliSense | Keep visible, or give the tool `InternalsVisibleTo` (already granted) and hide | Low |
| A9 | Store, transport and wire-profile SPI: `IMessageStore`, `IStoreTransaction`, `ILeaseStore`, `IRetentionStore`, `IOutboxBacklogStore`, `IReceiptTransaction`, `IRecurringTransaction`, `IQuarantineTransaction`, `ITransport`, `IReceiver`, `ISender`, `IWireProfile`, `IFaultReportingReceiver`, `IBacklogReportingReceiver` and their records | Public because stores and transports are separate packages. `Sinew.Messaging` alone has 137 types and about 1,200 members to freeze at 1.0, and much of it is SPI that application code never touches (not counted per type) | Say in the docs which types are SPI. Option: move the SPI to its own package before 1.0. Cost: a package split and more churn now | High that it is large; the split is an owner decision |

### B. Mutable shapes and shapes that will not grow safely

| # | Item | Evidence | Recommendation | Confidence |
|---|---|---|---|---|
| B1 | `byte[]` properties on records: `OutboxMessage` (3), `InboxEntry`, `SagaRecord`, `SerializedMessage` (2), `QuarantineEntry` (2), `ReceiptClaim`, `IdempotencyResult` | A record's `Equals` and `==` compare array references, not contents; and the arrays are mutable after a store returns them. The quarantine payload is the stored message, so a buggy store or caller can alter it in memory | `ReadOnlyMemory<byte>`. Changes every store, so decide now or never. **Done (decision B1):** the members listed are `ReadOnlyMemory<byte>`; `ReceiptClaim.Result` and `IdempotencyResult.Result` are `ReadOnlyMemory<byte>?` because absence is meaningful. Method parameters that carry a hash or result (`IReceiptTransaction.ClaimReceiptAsync`, `CompleteReceiptAsync`, `IDedupeStrategy.BeginAsync`, `IdempotentExecutor.ExecuteAsync`) are not record members and stay `byte[]` | High on the issue; medium on whether it is worth the churn |
| B2 | Positional records likely to gain members: `OutgoingEnvelope` (13 parameters), `TransportCapabilities` (about 11), `SettlementDecision`, `FailureDecision`, `FailureContext`, `QuarantineRecord`, `WireOutput`, `OutboxClaim`, `InboxEntry`, `RecurringRecord` | Adding a parameter to a positional record changes the constructor and `Deconstruct`: a binary and source break. `SettlementDecision` already grew twice during the build. `TransportCapabilities` and `OutgoingEnvelope` are written by third-party transport authors | `init` properties (some `required`) or factory methods for the types that third parties construct. Keep positional only for small stable value types such as `ContractKey` | High |
| B3 | Option classes with public setters (about 20 types, more than 100 setters) | Standard options pattern. Not checked per type: whether each consumer copies the values at construction, so a change after startup is ignored rather than racing. `EntraAppOnly` does copy (verified) | Keep. Check each one copies, or document "set before the host starts" | Medium |
| B4 | `MessageConsumerOptions` and `SubscriptionOptions` | Both carry dedupe, delivery attempts, retry delays, failure policy, hooks and quarantine flag (12 to 13 setters each) | One shared base or a nested options object, so they cannot drift | Medium |
| B5 | `SagaState.Id` and `SagaState.Version` public setters. **Fixed on `wt/release-readiness`: both setters are now `internal`.** | The runtime takes the stored version from the record, but reads `state.Id` when it builds the saved record and the timeout message, so a handler that assigns `Id` changes where the saga is saved | `internal set` | High |
| B6 | Mutable collections: `EntraAppOnlyOptions.AllowedApplications` (`IList<string>`), `PlainPropertiesOptions.BusinessKeyProperties` and `TypeSources` (`IList`), `AzureStorageQueuesOptions.QueueNames` (`IDictionary`) | Get-only collections that the options binder fills; mutable by anyone holding the options object. The Entra allowlist is security-relevant, and is copied into a `HashSet` when the policy is built | Keep (options pattern). Keep the copy-on-build | High |
| B7 | `ValidationResult.Errors`, `DispatchProblem.Errors` | `IReadOnlyDictionary<string, string[]>`: the dictionary is read-only, the arrays are not | Low value; `IReadOnlyList<string>` if the shape is touched anyway | Low |
| B8 | `EntraAppOnlyOptions.ReportOnly` | A setter that turns enforcement of the allowlist off, with a documented warning | Keep. Make sure the denial counter keeps counting while it is on (it does: `sinew.entra.app_only.denied` with `sinew.mode`) | High |

### C. Third-party types in the public API

| # | Package | Types exposed | Consequence |
|---|---|---|---|
| C1 | `Sinew.Transport.AzureServiceBus` | `ServiceBusClient`, `ServiceBusAdministrationClient`, `Azure.Core.TokenCredential` | A major version of `Azure.Messaging.ServiceBus` or `Azure.Core` is a Sinew major. Keeping them to the registration methods (A6) narrows it |
| C2 | `Sinew.Transport.AzureFunctions` | `ServiceBusReceivedMessage`, `ServiceBusMessageActions` (Functions worker extension) | Inevitable for a trigger adapter; same consequence |
| C3 | `Sinew.Transport.AzureStorageQueues` | `QueueClientOptions`, `QueueServiceClient` (factory delegate) | Same |
| C4 | `Sinew.Store.PostgreSql` | `NpgsqlDataSource`, `NpgsqlConnection`, `NpgsqlTransaction` | Deliberate (application SQL joins the outbox transaction). Npgsql is 10.x on `net10.0` and 11.x on `net11.0`; the type names match, the assemblies differ |
| C5 | `Sinew.Store.EntityFrameworkCore` | `DbContext`, `ModelBuilder`, `DbContextOptionsBuilder` | Deliberate. EF Core 10 and 11 per target |
| C6 | `Sinew.Messaging.KeyVault` | None | Good: the credential is `DefaultAzureCredential` inside the package, so the Azure SDK can change without an API change |

### D. Names that collide

| # | Names | Recommendation |
|---|---|---|
| D1 | `Sinew.Infrastructure.RouteDescriptor` and `Sinew.Messaging.RouteDescriptor` | Rename the messaging one before 1.0; a using of both namespaces is ambiguous. **Done: renamed** (decision D1). **Decided: rename `Sinew.Messaging.RouteDescriptor` to `SenderDescriptor`.** The first draft of this review suggested `SubscriptionRoute`, which is the wrong name: the messaging type is the send side (`ITransport.CreateSenderAsync(RouteDescriptor, ...)`), and the receive side is already `SubscriptionDescriptor` |
| D2 | `Sinew.Messaging.ISender` and `MediatR.ISender` (Sinew.Compat.MediatR) | The compat package copies MediatR's name on purpose; the messaging `ISender` is the transport sender SPI. Rename the SPI (`ITransportSender`) so a migrating project does not meet both. **Done** (decision D2) |
| D3 | `Sinew.Unit` and `MediatR.Unit` (a second struct in the compat package) | Intended for source compatibility; make sure the compat page says the two are different types |
| D4 | `Sinew.Compat.MediatR` declares the `MediatR` namespace | A project that references both it and the real MediatR package gets ambiguous types. The migration guide should say to remove MediatR |

### E. Not judged

- Member-level visibility (for example a public method that could be an explicit interface implementation). The tables stop at the type.
- The `Sinew.Testing.Conformance` abstract test classes (six types, 135 members): shipped as a package on purpose, so adapter authors can run them.
- `Sinew.Analyzers`, `Sinew.Analyzers.CodeFixes`, `Sinew.Generators` and `Sinew.Tool` have no public API files (the generator's output is pinned by snapshot tests).


## Per package

Columns: **Kind** (from the declaration); **Mem.** members listed in `PublicAPI.Unshipped.txt` for the type; **Used by** where the type name appears outside its own project (`src` = another package, `samples`, `tests` = test projects other than its own, `bench`); **Flags**: `set` = public setters, `coll` = collection or array properties, `ext` = third-party types in members, `pos` = positional record with about N parameters; **Rec.** and **Note** only where there is something to say. The member names are not repeated here: the `PublicAPI.Unshipped.txt` file next to each project has every signature.

### Sinew.Abstractions

28 types, 81 members (`src/Sinew.Abstractions/PublicAPI.Unshipped.txt`).

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `AccessAttribute` | sealed class | 5 | src 3 | set 2 | Keep | Setters `Callers` and `Policy` are attribute named arguments. The default caller set (User, Service, Workload) is a security decision; see the threat model. |
| `BusinessKeyAttribute` | sealed class | 2 | src 1 |  |  |  |
| `CallerKind` | enum | 6 | src 4, samples 1, tests 4 |  |  |  |
| `CallerKinds` | enum | 8 | src 4, samples 3, tests 6 |  |  |  |
| `DispatchFailedException` | sealed class | 3 | src 2, samples 3, tests 5 |  |  |  |
| `DispatchProblem` | sealed class | 6 | src 2, samples 3, tests 2 | coll 1 | Review | `Errors` exposes `string[]` values; mutable by the caller. |
| `DispatchResult<T>` | readonly struct | 5 | src 3, tests 2 |  |  |  |
| `FailureKind` | enum | 6 | src 2, samples 3, tests 6 |  |  |  |
| `HandlerLifetime` | enum | 3 | src 1, samples 2, tests 2 |  |  |  |
| `HandlerLifetimeAttribute` | sealed class | 2 | src 1 |  |  |  |
| `ICallerContext` | interface | 7 | src 4, samples 2, tests 7 |  |  |  |
| `ICommand` | interface | 0 | src 6, samples 6, tests 8 |  |  |  |
| `ICommand<TResult>` | interface | 0 | src 6, samples 6, tests 8 |  |  |  |
| `ICommandHandler<TCommand, TResult>` | interface | 1 | src 4, samples 6, tests 8 |  |  |  |
| `ICommandHandler<TCommand>` | interface | 1 | src 4, samples 6, tests 8 |  |  |  |
| `IDispatcher` | interface | 8 | src 6, samples 5, bench, tests 9 |  |  |  |
| `IEvent` | interface | 0 | src 5, samples 2, tests 6 |  |  |  |
| `IEventHandler<TEvent>` | interface | 1 | src 5, samples 3, tests 5 |  |  |  |
| `IIntegrationEvent` | interface | 0 | src 2, samples 3, tests 3 |  |  |  |
| `IMessage` | interface | 0 | src 5, samples 1, bench, tests 4 |  |  |  |
| `IQuery<TResult>` | interface | 0 | src 5, samples 3, bench, tests 7 |  |  |  |
| `IQueryHandler<TQuery, TResult>` | interface | 1 | src 3, samples 3, bench, tests 7 |  |  |  |
| `IStreamQuery<TItem>` | interface | 0 | src 3, samples 1, tests 4 |  |  |  |
| `IStreamQueryHandler<TQuery, TItem>` | interface | 1 | src 1, samples 1, tests 4 |  |  |  |
| `MessageAttribute` | sealed class | 4 | src 1, tests 1 | set 1 | Keep | `Version` is an attribute named argument. |
| `PublishStrategy` | enum | 2 | src 3, samples 1, tests 3 |  |  |  |
| `PublishStrategyAttribute` | sealed class | 2 | src 2 |  |  |  |
| `Unit` | readonly struct | 7 | src 5, tests 4 |  | Review | Same simple name as `MediatR.Unit` in `Sinew.Compat.MediatR`; the compat package carries its own `Unit` struct. |

### Sinew

34 types, 110 members (`src/Sinew/PublicAPI.Unshipped.txt`).

**Area: Infrastructure**

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `Infrastructure.AccessLevel` | enum | 2 | src 3, tests 2 |  | Review | Enum of the route descriptor; visible in IntelliSense. Needed by the tool; hide only if the tool reads it through IVT. |
| `Infrastructure.DispatchScope` | sealed class | 3 | src 1 |  | Hide | Generator-facing (internal ctor, passed to routes); not hidden from IntelliSense like `Route` and `EventRoute`. Done: hidden with `EditorBrowsable(Never)`. |
| `Infrastructure.EventRoute` | abstract class | 1 | src 1 |  |  |  |
| `Infrastructure.EventRoute<TEvent>` | abstract class | 3 | src 1 |  |  |  |
| `Infrastructure.Route` | abstract class | 1 | src 6, samples 1, tests 6 |  |  |  |
| `Infrastructure.Route<TMessage, TResult>` | abstract class | 2 | src 6, samples 1, tests 6 |  |  |  |
| `Infrastructure.Route<TMessage>` | abstract class | 3 | src 6, samples 1, tests 6 |  |  |  |
| `Infrastructure.RouteDescriptor` | sealed class | 9 | src 8, samples 1, tests 7 |  | Review | Same simple name as `Sinew.Messaging.RouteDescriptor`; a `using` of both namespaces is ambiguous. Used by the manifest and the tool, so it is not generator-only. Keep. The messaging type is now `SenderDescriptor`, so the names no longer clash. |
| `Infrastructure.RouteKind` | enum | 4 | src 2, tests 2 |  | Review | Same as `AccessLevel`. |
| `Infrastructure.RouteSupport` | static class | 4 | src 1 |  |  |  |
| `Infrastructure.SinewRouteAttribute` | sealed class | 9 | src 1 | coll 1 |  |  |
| `Infrastructure.StreamRoute<TQuery, TItem>` | abstract class | 2 | src 1, tests 1 |  |  |  |

**Area: Manifest**

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `IRouteManifest` | interface | 2 | tests 1 |  | Keep | Read by the tool and tests; part of the manifest contract. |

**Area: Root**

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `AccessDecision` | readonly struct | 5 | src 1, samples 2, tests 2 |  |  |  |
| `ApplyBehaviorAttribute` | sealed class | 6 | src 1 | set 2 | Keep | Attribute named arguments need setters. |
| `AuthorizationOutcome` | enum | 3 | src 1, samples 1, tests 4 |  |  |  |
| `CallerContext` | sealed class | 9 | src 3, samples 6, bench, tests 7 |  |  |  |
| `HookResult` | readonly struct | 7 | samples 1, tests 3 |  |  |  |
| `IAccessPolicyEvaluator` | interface | 1 | src 2, samples 2, tests 3 |  |  |  |
| `IAfterHandler<TMessage, TResult>` | interface | 1 | src 2, samples 1, tests 3 |  |  |  |
| `IBeforeHandler<TMessage>` | interface | 1 | src 2, samples 1, tests 3 |  |  |  |
| `IBehavior<TMessage, TResult>` | interface | 1 | src 3, samples 1, bench, tests 3 |  |  |  |
| `ICallerContextAccessor` | interface | 3 | src 4, samples 6, bench, tests 9 |  |  |  |
| `IFinallyHandler<TMessage>` | interface | 1 | src 2, samples 1, tests 3 |  |  |  |
| `IPipeline<TMessage, TResult>` | interface | 1 | nothing |  | Keep | Already `EditorBrowsable(Never)`; implemented by generated routes. |
| `IResourceAuthorizer<TMessage>` | interface | 1 | src 2, samples 1, tests 4 |  |  |  |
| `IStreamBehavior<TQuery, TItem>` | interface | 1 | src 1, samples 1, tests 1 |  |  |  |
| `IValidator<TMessage>` | interface | 1 | src 3, samples 3, tests 4 |  |  |  |
| `Next<TMessage, TResult>` | readonly struct | 3 | src 3, samples 1, bench, tests 5 |  |  |  |
| `ServiceCollectionExtensions` | static class | 3 | src 1, tests 2 |  |  |  |
| `SinewModuleAttribute` | sealed class | 2 | nothing |  | Hide | Emitted by the generator into consumer assemblies, so it must stay public, but it has no `EditorBrowsable(Never)` unlike the other generator-facing types. Done: hidden with `EditorBrowsable(Never)`. |
| `SinewOptions` | sealed class | 5 | src 2, tests 2 | set 2 | Keep | Options pattern. `MaxNestingDepth` rejects values below 1 in its setter. |
| `UseAttribute` | sealed class | 4 | src 1 | set 1 | Keep | Attribute named argument. |
| `ValidationResult` | readonly struct | 6 | src 2, samples 3, tests 6 | coll 1 | Review | `Errors` is a read-only dictionary of `string[]`; the arrays are mutable by the caller. |

### Sinew.AspNetCore

3 types, 10 members (`src/Sinew.AspNetCore/PublicAPI.Unshipped.txt`).

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `AspNetCoreServiceCollectionExtensions` | static class | 2 | nothing |  |  |  |
| `EntraAppOnlyOptions` | sealed class | 4 | own tests only | set 1, coll 1 | Review | Security-sensitive: `ReportOnly` turns enforcement off and `AllowedApplications` is a mutable list. The policy copies both at construction (`EntraAppOnly.cs`), so later changes have no effect; keep, and keep the XML warning. |
| `SinewEndpointRouteBuilderExtensions` | static class | 4 | nothing |  |  |  |

### Sinew.Validation

3 types, 3 members (`src/Sinew.Validation/PublicAPI.Unshipped.txt`).

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `AttributeValidationEngine` | sealed class | 0 | own tests only |  | Keep | Public sealed class with no public members and an internal ctor. It is public because `AttributeValidator<T>` has a protected ctor that takes it, and the documented validator pattern injects it. Decided: keep public. |
| `AttributeValidator<TMessage>` | abstract class | 2 | own tests only |  |  |  |
| `ValidationServiceCollectionExtensions` | static class | 1 | nothing |  |  |  |

### Sinew.Compat.MediatR

18 types, 31 members (`src/Sinew.Compat.MediatR/PublicAPI.Unshipped.txt`).

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `MediatR.ForeachAwaitPublisher` | sealed class | 1 | own tests only |  |  |  |
| `MediatR.IBaseRequest` | interface | 0 | nothing |  | Keep | Marker copied from MediatR for source compatibility. |
| `MediatR.IMediator` | interface | 0 | src 1, samples 1, bench |  |  |  |
| `MediatR.INotification` | interface | 0 | samples 1 |  |  |  |
| `MediatR.INotificationHandler<TNotification>` | interface | 1 | samples 1 |  |  |  |
| `MediatR.IPipelineBehavior<TRequest, TResponse>` | interface | 1 | samples 1, bench |  |  |  |
| `MediatR.IPublisher` | interface | 1 | src 1, samples 1 |  |  |  |
| `MediatR.IRequest` | interface | 0 | samples 1, bench |  |  |  |
| `MediatR.IRequest<TResponse>` | interface | 0 | samples 1, bench |  |  |  |
| `MediatR.IRequestHandler<TRequest, TResponse>` | interface | 1 | samples 1, bench |  |  |  |
| `MediatR.IRequestHandler<TRequest>` | interface | 1 | samples 1, bench |  |  |  |
| `MediatR.ISender` | interface | 2 | src 6, tests 5 |  |  |  |
| `MediatR.MediatRServiceConfiguration` | sealed class | 9 | own tests only | set 2 | Keep | Setters follow the MediatR configuration shape. |
| `MediatR.RequestHandlerDelegate<TResponse>` | delegate | 1 | samples 1, bench |  |  |  |
| `MediatR.TaskWhenAllPublisher` | sealed class | 1 | own tests only |  |  |  |
| `MediatR.Unit` | readonly struct | 9 | src 5, tests 3 |  | Review | Same simple name as `MediatR.Unit` in `Sinew.Compat.MediatR`; the compat package carries its own `Unit` struct. |
| `Infrastructure.MediatRPipeline<TRequest, TResponse>` | sealed class | 2 | nothing |  | Keep | Referenced by `[assembly: ApplyBehavior]` in a `buildTransitive` file of the consumer, so it must be public. Already `EditorBrowsable(Never)`. |
| `MediatRCompatibilityExtensions` | static class | 1 | nothing |  |  |  |

### Sinew.Messaging

137 types, 1234 members (`src/Sinew.Messaging/PublicAPI.Unshipped.txt`).

**Area: Consumer**

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `BatchItem<T>` | readonly struct | 3 | nothing |  |  |  |
| `BatchOptions` | sealed class | 11 | own tests only | set 5 |  |  |
| `ConsumeContext` | sealed class | 7 | samples 1, tests 2 |  |  |  |
| `ConsumerFailedContext` | sealed class | 6 | own tests only |  |  |  |
| `ConsumerStage` | enum | 3 | tests 1 |  |  |  |
| `ConsumerSucceededContext` | sealed class | 6 | own tests only |  |  |  |
| `DedupeDecision` | enum | 3 | own tests only |  |  |  |
| `DedupeStrategies` | static class | 3 | samples 1 |  |  |  |
| `FailureAction` | enum | 2 | tests 1 |  |  |  |
| `FailureContext` | readonly record struct | 17 | tests 1 | pos 5 | Review | Positional `record struct`; same growth risk. |
| `FailureDecision` | readonly record struct | 18 | samples 1, tests 1 | pos 4 | Review | Positional `record struct`; same growth risk. |
| `FailurePolicies` | static class | 3 | samples 1, tests 2 |  |  |  |
| `IBatchHandler<T>` | interface | 1 | own tests only |  |  |  |
| `IDedupeStrategy` | interface | 1 | own tests only |  |  |  |
| `IFailurePolicy` | interface | 1 | samples 1 |  |  |  |
| `MessageBatch<T>` | sealed class | 5 | own tests only |  |  |  |
| `MessageConsumer` | partial class | 5 | src 1, samples 4, tests 4 |  | Review | Public ctor with store, serializer, stager and options. Every ctor parameter is frozen at 1.0. Four samples reference it (by hand or from DI, not checked). |
| `MessageConsumerOptions` | sealed class | 27 | samples 3, tests 4 | set 13 | Review | 13 setters and close duplicate of `SubscriptionOptions` (dedupe, delivery attempts, retry delays, failure policy, hooks). Two copies of one option set will drift. |
| `QuarantineService` | sealed class | 4 | samples 1 |  |  |  |
| `RejectMessageException` | sealed class | 2 | tests 1 |  |  |  |
| `ReplayOutcome` | enum | 6 | samples 1 |  |  |  |

**Area: Contracts**

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `ContractEntry` | abstract class | 6 | nothing |  | Keep | Public abstract class with an internal constructor, so it cannot be subclassed; public only because registry lookups return it. |
| `ContractRegistry` | sealed class | 2 | tests 2 |  | Keep | Frozen at build. |
| `ContractRegistryBuilder` | partial class | 4 | tests 4 |  |  |  |
| `IContractCodec<T>` | interface | 3 | tests 1 |  |  |  |
| `JsonContractCodec<T>` | sealed class | 4 | nothing |  | Internal? | Constructed only by `ContractRegistryBuilder`; public only if a custom `Add(..., codec)` is a supported scenario. `IContractCodec<T>` is the extension point. Done: internal. |

**Area: Encryption**

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `ConfigurationMessageKeyProvider` | sealed class | 3 | own tests only |  |  |  |
| `IMessageKeyProvider` | interface | 2 | src 1, tests 2 |  |  |  |
| `MessageKey` | sealed class | 7 | src 1, tests 2 |  | Keep | Holds the key bytes; the XML docs and tests say it is never printed. |
| `PayloadEncryption` | sealed record | 17 | tests 1 |  |  |  |
| `StaticMessageKeyProvider` | sealed class | 3 | tests 2 |  | Keep | Used by tests in three projects; a production use would put a key in code, which the docs discourage. |

**Area: Envelope**

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `BusinessKey` | readonly record struct | 11 | src 1, samples 1, tests 1 |  |  |  |
| `CloudEventsHeaders` | static class | 2 | src 1, tests 3 |  |  |  |
| `CloudEventsWireProfile` | sealed class | 5 | own tests only |  |  |  |
| `ContractKey` | readonly record struct | 14 | src 3, tests 4 |  |  |  |
| `EnvelopeFormat` | static class | 6 | src 1, samples 1, tests 2 |  |  |  |
| `EnvelopeHeader` | sealed record | 40 | src 2, tests 3 |  |  |  |
| `IWireProfile` | interface | 4 | src 1 |  |  |  |
| `ReceivedWire` | sealed record | 13 | src 1 |  | Review | Positional record. |
| `TraceContextOptions` | sealed class | 7 | own tests only | set 3 |  |  |
| `WireOutput` | sealed record | 17 | src 1 | pos 5 | Review | Positional record, 5 parameters; implemented by profile authors. |
| `WireProfiles` | sealed class | 3 | tests 1 |  |  |  |

**Area: Hosting**

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `MessageStoreHealthCheck` | sealed class | 2 | samples 1 |  |  |  |
| `MessagingHostOptions` | sealed class | 21 | own tests only | set 10 | Keep | Options pattern; 10 setters. |
| `MessagingServiceCollectionExtensions` | static class | 1 | nothing |  |  |  |
| `OutboxRelayHealthCheck` | sealed class | 2 | samples 1 |  |  |  |
| `ReceiverMonitor` | sealed class | 1 | own tests only |  | Review | Internal ctor; public only because `ReceiversHealthCheck` takes it in a public ctor. |
| `ReceiversHealthCheck` | sealed class | 2 | samples 1 |  |  |  |
| `ReceiverState` | enum | 4 | own tests only |  |  |  |
| `ReceiverStatus` | readonly record struct | 17 | own tests only | pos 5 |  |  |
| `RetentionOptions` | sealed class | 16 | samples 1, tests 1 | set 7 | Keep | Options pattern; 7 setters. |
| `SinewMessagingBuilder` | sealed class | 20 | src 6, samples 3, tests 2 | set 2 |  |  |
| `SubscriptionOptions` | sealed class | 25 | own tests only | set 12 | Review | 12 setters; duplicates most of `MessageConsumerOptions`. |
| `SubscriptionSinks` | sealed class | 1 | src 1, tests 1 |  | Review | Internal ctor; public only so `Sinew.Transport.AzureFunctions` can resolve it. First-party packages could use `InternalsVisibleTo` as `Sinew` does for `Sinew.Messaging`; the cost is that a third-party adapter cannot. |

**Area: Idempotency**

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `IdempotencyOptions` | sealed class | 5 | src 1 | set 2 |  |  |
| `IdempotencyResult` | readonly record struct | 11 | src 1, tests 1 | coll 1 |  | Done: `Result` is `ReadOnlyMemory<byte>?`. |
| `IdempotencyResult<T>` | readonly record struct | 11 | src 1, tests 1 |  |  |  |
| `IdempotencyStatus` | enum | 5 | src 1, samples 1, tests 1 |  |  |  |
| `IdempotentExecutor` | sealed class | 3 | src 1, samples 1, tests 1 |  |  |  |

**Area: Outbox**

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `BackoffPolicy` | sealed class | 2 | own tests only |  | Internal? | Used only by `OutboxRelay`; no other package, sample or benchmark references it. Done: internal. |
| `IDirectPublisher` | interface | 1 | samples 1, tests 1 |  |  |  |
| `MessageStager` | sealed class | 4 | samples 4, tests 4 |  | Review | Public ctor; four samples reference it (by hand or from DI, not checked). |
| `MessageStagerOptions` | sealed class | 5 | tests 2 | set 2 |  |  |
| `OutboxRelay` | sealed class | 4 | samples 3, tests 6 |  | Review | Public ctor; three samples reference it (by hand or from DI, not checked). |
| `RelayCycleResult` | readonly record struct | 13 | nothing |  |  |  |
| `RelayOptions` | sealed class | 21 | tests 3 | set 10 | Review | 10 setters including `WireProfiles`, a mutable class. Options pattern. |
| `StoreTransactionAccessor` | sealed class | 3 | src 2, samples 2, tests 1 |  |  |  |

**Area: Root**

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `DeserializeResult` | readonly record struct | 9 | own tests only |  |  |  |
| `MessageSerializer` | sealed class | 5 | samples 3, tests 4 |  | Review | Public ctor; resolved from DI in `src`. Three samples reference it; whether by hand or from DI was not checked. |
| `MessageSerializerOptions` | sealed class | 7 | tests 4 | set 3 |  |  |
| `PayloadHash` | static class | 2 | src 3, tests 2 |  |  |  |
| `RejectReason` | static class | 12 | samples 1, tests 4 |  |  |  |
| `SerializedMessage` | sealed record | 19 | own tests only | coll 2, pos 5 | Owner | `byte[]` payload and hash on a record; same issue. Done: `ReadOnlyMemory<byte>`. |
| `StageOptions` | sealed record | 32 | samples 1, tests 2 |  |  |  |
| `TransportActivities` | static class | 1 | src 2 |  | Keep | Used by transports in other packages (`StartSettle`). |

**Area: Sagas**

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `Saga<TState>` | abstract class | 7 | src 3, tests 1 |  |  |  |
| `SagaContracts` | static class | 2 | own tests only |  |  |  |
| `SagaDefinition<TSaga, TState>` | sealed class | 10 | own tests only | set 2 |  |  |
| `SagaHost` | sealed class | 3 | src 0, samples 1, tests 3 |  | Keep | Public ctor and `Add`. Nothing in `src` registers it, but `samples/AspireShop` and the doc-sample tests construct it by hand. Decided: keep public; manual wiring is the supported route until a registration method exists. |
| `SagaNotFoundContext` | sealed class | 3 | nothing |  |  |  |
| `SagaNotFoundException` | sealed class | 2 | nothing |  | Keep | Thrown by the runtime; callers may want to catch it. |
| `SagaOptions` | sealed class | 7 | own tests only | set 3 |  |  |
| `SagaState` | abstract class | 5 | own tests only | set 2 | Review | Public setters on `Id` and `Version`. The runtime takes the stored version from the record, but it reads `state.Id` when it builds the saved record and the timeout message (`SagaHost.cs`), so a handler that assigns `Id` changes where the state is saved. Use `internal set`. |
| `SagaTimeout` | sealed record | 17 | nothing | pos 4 | Internal? | Users never construct it; `SagaContracts.AddSagaTimeouts` registers it. The wire name stays in `SagaContracts.TimeoutWireName`. Done: internal; `SagaContracts.TimeoutWireName` stays public. |

**Area: Scheduling**

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `IMessageScheduler` | interface | 3 | samples 1, tests 1 |  |  |  |
| `Missed` | enum | 2 | samples 1 |  |  |  |
| `RecurringOptions` | sealed class | 7 | nothing | set 3 |  |  |
| `RecurringSchedule` | sealed class | 4 | samples 1, tests 1 |  |  |  |
| `RecurringScheduler` | sealed class | 4 | samples 1, tests 1 |  |  |  |
| `ScheduledMessageId` | readonly record struct | 10 | samples 1, tests 1 |  |  |  |

**Area: Stores**

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `ClaimedOutboxMessage` | sealed record | 15 | src 2, tests 2 |  |  |  |
| `ILeaseStore` | interface | 3 | src 2, tests 2 |  |  |  |
| `IMessageStore` | interface | 6 | src 3, samples 3, tests 2 |  | Owner | The store SPI. Public because stores are separate packages, which freezes it at 1.0 with the record types it uses. Say so in the docs, or split the SPI into its own package. |
| `InboxEntry` | sealed record | 19 | src 3, tests 1 | coll 1, pos 5 | Owner | `byte[] PayloadHash` on a record; same equality and mutability issue. Done: `ReadOnlyMemory<byte>`. |
| `InboxOutcome` | enum | 4 | src 3, tests 1 |  |  |  |
| `InMemoryMessageStore` | sealed class | 15 | tests 2 |  | Keep | Useful in tests; used by tests in five projects. |
| `IOutboxBacklogStore` | interface | 1 | src 3 |  |  |  |
| `IQuarantineTransaction` | interface | 4 | src 3 |  |  |  |
| `IReceiptTransaction` | interface | 3 | src 2 |  |  |  |
| `IRecurringTransaction` | interface | 3 | src 2 |  |  |  |
| `IRetentionStore` | interface | 4 | src 3 |  |  |  |
| `IStoreTransaction` | interface | 7 | src 3, samples 1, tests 2 |  | Owner | Store SPI; see `IMessageStore`. |
| `Lease` | sealed record | 17 | src 2 | pos 4 |  |  |
| `OutboxBacklog` | readonly record struct | 11 | src 2 |  |  |  |
| `OutboxClaim` | sealed record | 19 | src 3, tests 2 | pos 5 |  |  |
| `OutboxMessage` | sealed record | 32 | src 3, tests 2 | coll 3 | Owner | Three `byte[]` properties on a record: record equality compares array references, and the arrays are mutable after the store returns them. `ReadOnlyMemory<byte>` would fix both but changes every store. Done: `ReadOnlyMemory<byte>`. |
| `QuarantineEntry` | sealed record | 26 | src 3 | coll 2 | Owner | `byte[]` envelope and payload on a record; the payload is stored as received, so this is also where an encrypted payload sits at rest. Done: `ReadOnlyMemory<byte>`. |
| `QuarantineQuery` | sealed record | 16 | src 3, samples 1 |  |  |  |
| `QuarantineRecord` | sealed record | 21 | src 3 | pos 6 | Review | Positional record, 6 parameters; a new field is a breaking constructor change. |
| `QuarantineStatus` | enum | 3 | src 3 |  |  |  |
| `ReceiptClaim` | readonly record struct | 11 | src 1 | coll 1 |  | Done: `Result` is `ReadOnlyMemory<byte>?`. |
| `ReceiptKey` | readonly record struct | 13 | src 2 |  |  |  |
| `ReceiptOutcome` | enum | 3 | src 2 |  |  |  |
| `RecurringRecord` | sealed record | 19 | src 2 | pos 5 |  |  |
| `SagaConflictException` | sealed class | 2 | src 3 |  |  |  |
| `SagaKey` | readonly record struct | 13 | src 3, tests 1 |  |  |  |
| `SagaRecord` | sealed record | 30 | src 3, tests 1 | coll 1 | Owner | `byte[] State` on a record; same issue. Done: `ReadOnlyMemory<byte>`. |
| `SagaStatus` | enum | 2 | src 3 |  |  |  |

**Area: Transport**

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `ConsumerMode` | enum | 4 | src 3, tests 3 |  |  |  |
| `DrainOptions` | sealed record | 13 | src 3, tests 3 |  |  |  |
| `IBacklogReportingReceiver` | interface | 1 | src 1 |  | Keep | Optional receiver interface; transport authors implement it. |
| `IFaultReportingReceiver` | interface | 1 | src 1 |  | Keep | Optional receiver interface used by the host; transport authors implement it. |
| `IMessageSink` | interface | 1 | src 5, samples 3, tests 6 |  |  |  |
| `IncomingEnvelope` | sealed class | 23 | src 6, samples 3, tests 6 |  |  |  |
| `IReceivedMessage` | interface | 5 | src 4, tests 2 |  |  |  |
| `IReceiver` | interface | 2 | src 4, samples 2, tests 5 |  |  |  |
| `ISender` | interface | 1 | src 6, tests 5 |  |  |  Done: renamed to `ITransportSender` (the MediatR compat type keeps its name). |
| `ITransport` | interface | 4 | src 4, samples 1, tests 6 |  | Owner | Transport SPI; frozen at 1.0. |
| `OrderingModel` | enum | 4 | src 4, tests 3 |  |  |  |
| `OutgoingEnvelope` | readonly record struct | 33 | src 4, tests 5 | pos 13 | Owner | Positional `record struct` with 13 parameters, built by the stager and read by every transport. Likely to grow; a new parameter breaks every caller and `Deconstruct` user. Prefer init properties or a factory. |
| `RouteDescriptor` | sealed record | 20 | src 8, samples 1, tests 7 |  | Rename | Decided: rename to `SenderDescriptor`. Same simple name as `Sinew.Infrastructure.RouteDescriptor`; a `using` of both namespaces is ambiguous. Used by the manifest and the tool, so it is not generator-only. Done: renamed to `SenderDescriptor`. |
| `SendBatchException` | sealed class | 2 | src 2, tests 2 |  |  |  |
| `SettlementDecision` | readonly record struct | 22 | src 5, samples 3, tests 6 | pos 5 | Owner | Positional `record struct` (5 parameters) that grew twice during the build (description, properties). Prefer factory methods only. |
| `SettlementKind` | enum | 4 | src 4, samples 1, tests 3 |  |  |  |
| `SettlementModel` | enum | 3 | src 3, tests 3 |  |  |  |
| `SubscriptionDescriptor` | sealed record | 26 | src 4, samples 3, tests 6 |  |  |  |
| `TransportCapabilities` | sealed record | 33 | src 3, tests 2 | pos 11 | Owner | Positional record with about 11 parameters; adding a capability later breaks the constructor. A transport author writes this by hand, so the break lands on third parties. |

### Sinew.Interop

3 types, 38 members (`src/Sinew.Interop/PublicAPI.Unshipped.txt`).

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `PlainPropertiesOptions` | sealed class | 31 | samples 1 | set 14, coll 2 | Review | 14 setters and two mutable `IList` properties. Options pattern; the profile reads them at construction (not checked for every property). |
| `PlainPropertiesProfile` | sealed class | 5 | samples 1 |  |  |  |
| `TypeSource` | enum | 2 | samples 1 |  |  |  |

### Sinew.Messaging.KeyVault

4 types, 19 members (`src/Providers/Sinew.Messaging.KeyVault/PublicAPI.Unshipped.txt`).

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `KeyVault.KeyVaultKeyProviderException` | sealed class | 1 | own tests only |  |  |  |
| `KeyVault.KeyVaultKeyProviderOptions` | sealed class | 12 | own tests only | set 5 | Keep | Options pattern. Exposes no Azure type; the credential is `DefaultAzureCredential` inside the package. |
| `KeyVault.KeyVaultMessageKeyProvider` | sealed class | 5 | own tests only |  |  |  |
| `KeyVault.KeyVaultRegistration` | static class | 1 | nothing |  |  |  |

### Sinew.Store.PostgreSql

5 types, 46 members (`src/Stores/Sinew.Store.PostgreSql/PublicAPI.Unshipped.txt`).

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `PostgreSqlMessageStore` | sealed class | 16 | samples 2 | ext 2 |  |  |
| `PostgreSqlMessagingRegistration` | static class | 2 | nothing | ext 2 |  |  |
| `PostgreSqlSchema` | partial class | 5 | samples 2 | ext 1 | Keep | `EnsureAsync` takes an `NpgsqlDataSource`. |
| `PostgreSqlStoreOptions` | sealed class | 3 | own tests only | set 1 |  |  |
| `PostgreSqlStoreTransaction` | sealed class | 20 | samples 1 | ext 2 | Keep | Exposes `NpgsqlConnection` and `NpgsqlTransaction` on purpose, so application SQL joins the outbox transaction. |

### Sinew.Store.EntityFrameworkCore

7 types, 39 members (`src/Stores/Sinew.Store.EntityFrameworkCore/PublicAPI.Unshipped.txt`).

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `EfCoreMessageStore<TContext>` | sealed class | 16 | samples 1 |  |  |  |
| `EfCoreMessagingRegistration` | static class | 1 | nothing |  |  |  |
| `EfCoreSchema` | static class | 4 | samples 1 | ext 1 |  |  |
| `EfCoreStoreProvider` | enum | 2 | own tests only |  |  |  |
| `EfCoreStoreTransaction<TContext>` | sealed class | 13 | samples 1 |  | Keep | Exposes the `DbContext` on purpose. |
| `SinewDbContextOptionsExtensions` | static class | 2 | nothing | ext 2 |  |  |
| `SinewModelBuilderExtensions` | static class | 1 | nothing | ext 1 |  |  |

### Sinew.Transport.InMemory

5 types, 52 members (`src/Transports/Sinew.Transport.InMemory/PublicAPI.Unshipped.txt`).

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `InMemoryTransport` | sealed class | 8 | samples 1, tests 3 |  |  |  |
| `InMemoryTransportOptions` | sealed class | 3 | own tests only | set 1 |  |  |
| `InMemoryTransportRegistration` | static class | 1 | nothing |  |  |  |
| `RejectedMessage` | sealed record | 19 | nothing | pos 7 | Keep | Test inspection record of the in-memory transport; positional with about 7 parameters, low risk because only the transport builds it. |
| `SettledMessage` | sealed record | 21 | nothing | pos 8 | Keep | Same as `RejectedMessage`. |

### Sinew.Transport.AzureServiceBus

5 types, 42 members (`src/Transports/Sinew.Transport.AzureServiceBus/PublicAPI.Unshipped.txt`).

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `AzureServiceBusOptions` | sealed class | 28 | tests 1 | set 12 | Keep | Options pattern; 12 setters. Exposes no Azure type. |
| `AzureServiceBusRegistration` | static class | 2 | own tests only | ext 1 | Review | `UseAzureServiceBus` takes an `Azure.Core.TokenCredential`. Expected, but ties the signature to Azure.Core. |
| `AzureServiceBusTransport` | sealed class | 7 | tests 2 | ext 1 | Review | Public ctor takes `ServiceBusClient` and `ServiceBusAdministrationClient`. Registration (`UseAzureServiceBus`) already covers normal use; making the ctor internal would keep the Azure types to the registration methods. Done: the constructor is internal. |
| `ServiceBusTopologyException` | sealed class | 2 | own tests only |  |  |  |
| `ServiceBusTopologyMode` | enum | 3 | samples 1 |  |  |  |

### Sinew.Transport.AzureFunctions

2 types, 4 members (`src/Transports/Sinew.Transport.AzureFunctions/PublicAPI.Unshipped.txt`).

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `AzureFunctionsRegistration` | static class | 1 | nothing |  |  |  |
| `ServiceBusTriggerAdapter` | sealed class | 3 | samples 1, tests 2 | ext 2 | Review | Azure SDK and Functions worker types in the signature (`ServiceBusReceivedMessage`, `ServiceBusMessageActions`): inevitable for a trigger adapter, but a major version of either package becomes a Sinew major. Done: the constructor is internal. |

### Sinew.Transport.AzureStorageQueues

3 types, 24 members (`src/Transports/Sinew.Transport.AzureStorageQueues/PublicAPI.Unshipped.txt`).

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `AzureStorageQueuesOptions` | sealed class | 16 | own tests only | set 7, coll 1 | Review | `QueueNames` is a mutable `IDictionary`, and 7 setters. Options pattern. |
| `AzureStorageQueuesRegistration` | static class | 2 | nothing | ext 1 | Review | `UseAzureStorageQueues` takes the same factory; Azure types in the signature. |
| `AzureStorageQueuesTransport` | sealed class | 6 | samples 2 | ext 1 | Review | Public ctor takes a `Func<QueueClientOptions, QueueServiceClient>`; two samples use it. Done: the constructor is internal. |

### Sinew.Testing

4 types, 39 members (`src/Sinew.Testing/PublicAPI.Unshipped.txt`).

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `FakeDispatcher` | sealed class | 14 | tests 1 |  |  |  |
| `MessageLog` | sealed class | 5 | nothing |  | Keep | Returned by `TestHost.Messages`, so it has to be public. |
| `TestCaller` | static class | 8 | tests 2 |  |  |  |
| `TestHost` | sealed class | 12 | tests 3 |  |  |  |

### Sinew.Testing.Conformance

6 types, 135 members (`src/Sinew.Testing.Conformance/PublicAPI.Unshipped.txt`).

| Type | Kind | Mem. | Used by | Flags | Rec. | Note |
|---|---|---|---|---|---|---|
| `QuarantineStoreConformanceTests` | abstract class | 22 | tests 3 |  |  |  |
| `ReceiptStoreConformanceTests` | abstract class | 16 | tests 2 |  |  |  |
| `RecurringStoreConformanceTests` | abstract class | 14 | tests 2 |  |  |  |
| `RetentionStoreConformanceTests` | abstract class | 27 | tests 3 |  |  |  |
| `StoreConformanceTests` | abstract class | 38 | tests 3 |  |  |  |
| `TransportConformanceTests` | abstract class | 18 | tests 3 |  |  |  |

## Decisions for the owner

The owner decided every item on 2026-12-07; the outcomes are in [v1-decisions.md](v1-decisions.md). Where a table row above differs from that page, this page was corrected to match it (A1, A5, D1 and the parameter counts).

1. Which of A1 to A5 become internal (cheap now, impossible after 1.0).
2. Whether the store and transport SPI stay inside `Sinew.Messaging` (A9).
3. Whether `byte[]` on records (B1) and positional records (B2) are worth a change before the freeze. These two have the largest cost after 1.0.
4. Name changes D1 and D2.
5. Then, and only then, move the files to `Shipped` and set the package-validation baseline.

## What this review did not do

- No reflection-based comparison between the PublicAPI files and the built assemblies; the analyzers `RS0016` and `RS0017` already enforce that equality at build time.
- No check that XML documentation exists for every member (`GenerateDocumentationFile` is on and a grep of the props files finds no CS1591 suppression, so a missing comment would be a build warning; the Release build has none).
- The "Used by" counts are a text match, not a symbol analysis.
