# Package reference

Sinew is split into packages so that a service references only what it uses: a contracts project needs one dependency-free package, a web host adds the ASP.NET Core binding, and each broker or database adapter is its own package. Adapters are compile-time references; there is no runtime assembly loading, which keeps Native AOT and trimming working.

## Target frameworks

- Runtime packages target `net10.0;net11.0` with an identical public API, checked by a public-API analyzer per target.
- `Sinew.Abstractions` also targets `netstandard2.0`, so message contracts can be shared with older services that only exchange messages over a transport.
- `Microsoft.Extensions.*` dependencies are 10.x on `net10.0` and 11.x on `net11.0`.
- The source generator and analyzers are one `netstandard2.0` assembly inside `Sinew`, built against the Roslyn version in the .NET 10 SDK, so they load in both the .NET 10 and .NET 11 SDKs and Visual Studio 2026.

See [target frameworks](/introduction/target-frameworks) for the support policy.

## Which packages do I need?

| Project | Reference |
|---|---|
| Contracts shared with other services | `Sinew.Abstractions` |
| Feature module (messages, handlers, sagas) | `Sinew` (plus `Sinew.Messaging` if it publishes or consumes) |
| Web host | `Sinew.AspNetCore`, a store, transports |
| Worker host | `Sinew.Messaging`, a store, transports |
| Tests | `Sinew.Testing` |
| Aspire AppHost | `Sinew.Aspire` |
| Validation from DataAnnotations | `Sinew.Validation` |
| CI | `Sinew.Tool` (as a .NET tool) |

## Core

| Package | Targets | Contents | Dependencies |
|---|---|---|---|
| `Sinew.Abstractions` | `net10.0`, `net11.0`, `netstandard2.0` (message interfaces and attributes only) | Message and handler interfaces, attributes (`[Message]`, `[Access]`, `[OrderingKey]`, `[Encrypted]`, `[PersonalData]`, ...) | None |
| `Sinew` | `net10.0`, `net11.0` | Dispatcher, pipeline, admission, `CallerContext`, route manifest (`IRouteManifest`), source generator and analyzers | `Sinew.Abstractions`; `Microsoft.Extensions.DependencyInjection.Abstractions`, `.Logging.Abstractions`, `.Options`, `.Diagnostics.Abstractions`, `.Compliance.Abstractions`; `System.Threading.RateLimiting` |
| `Sinew.Validation` | `net10.0`, `net11.0` | Opt-in DataAnnotations validation: `AttributeValidator<TMessage>`, `AddSinewAttributeValidation()`. Messages need `[ValidatableType]` and the caller's own `AddValidation()` | `Sinew`; `Microsoft.Extensions.Validation` (MIT, Microsoft), `Microsoft.Extensions.Options` |
| `Sinew.Messaging` | `net10.0`, `net11.0` | Envelope, outbox, dedupe, relay, consumer host, sagas, error actions, scheduling, recurring messages, local queues, keyed ordering, topics, quarantine operations, durable-local transport, in-memory store, encryption core | `Sinew`; `Microsoft.Extensions.Hosting.Abstractions`, `.Resilience`, `.Diagnostics.HealthChecks.Abstractions` |
| `Sinew.AspNetCore` | `net10.0`, `net11.0` | `MapCommand`, `MapQuery`, `MapStream`, ProblemDetails mapping, compile-time OpenAPI metadata, admin endpoints, SignalR helpers | `Sinew`; framework reference `Microsoft.AspNetCore.App` |

## Transports

| Package | Provider name | Dependencies |
|---|---|---|
| `Sinew.Transport.AzureServiceBus` | `AzureServiceBus` | `Azure.Messaging.ServiceBus`, `Azure.Identity` |
| `Sinew.Transport.EventHubs` | `EventHubs` | `Azure.Messaging.EventHubs`, `Azure.Messaging.EventHubs.Processor` |
| `Sinew.Transport.RabbitMQ` | `RabbitMq` | `RabbitMQ.Client` 7.x |
| `Sinew.Transport.Kafka` | `Kafka` | `Confluent.Kafka` (consumer groups and share groups) |
| `Sinew.Transport.AmazonSqs` | `AmazonSqs` | `AWSSDK.SQS`, `AWSSDK.SimpleNotificationService` |
| `Sinew.Transport.GooglePubSub` | `GooglePubSub` | `Google.Cloud.PubSub.V1` |
| `Sinew.Transport.Mqtt` (designed, deferred) | `Mqtt` | `MQTTnet` |
| `Sinew.Transport.Dapr` | `Dapr` | `Dapr.Client` |
| `Sinew.Transport.PostgreSqlQueue` | `PostgreSqlQueue` | `Npgsql` |
| `Sinew.Transport.SqlServerQueue` | `SqlServerQueue` | `Microsoft.Data.SqlClient` |
| `Sinew.Transport.InMemory` | `InMemory` | None |

There are 10 native adapters: Azure Service Bus, Event Hubs, RabbitMQ, Kafka, Amazon SQS/SNS, Google Pub/Sub, Dapr, database queues (PostgreSQL and SQL Server), in-memory and durable-local. The MQTT adapter is designed but deferred until a team needs it. All transport packages depend on `Sinew.Messaging` and target `net10.0;net11.0`. The durable-local transport (`DurableLocal`) is part of `Sinew.Messaging` and has no package of its own.

## Stores

| Package | Provider name | Dependencies | CDC |
|---|---|---|---|
| `Sinew.Store.SqlServer` | `SqlServer` | `Microsoft.Data.SqlClient` | SQL Server CDC |
| `Sinew.Store.PostgreSql` | `PostgreSql` | `Npgsql` | Logical decoding |
| `Sinew.Store.EntityFrameworkCore` | `EntityFrameworkCore` | `Microsoft.EntityFrameworkCore.Relational` (10.x / 11.x) | Through the underlying provider's store package |
| `Sinew.Store.CosmosDb` | `CosmosDb` | `Microsoft.Azure.Cosmos` | Change feed |
| `Sinew.Store.DynamoDb` | `DynamoDb` | `AWSSDK.DynamoDBv2` | DynamoDB Streams |
| `Sinew.Store.MongoDb` | `MongoDb` | `MongoDB.Driver` | — |
| `Sinew.Store.Sqlite` | `Sqlite` | `Microsoft.Data.Sqlite` | — |

The in-memory store (`InMemory`) is part of `Sinew.Messaging` and is meant for development and tests.

## Cloud integrations

| Package | Contents | Dependencies |
|---|---|---|
| `Sinew.Messaging.KeyVault` | **Built.** Key Vault key provider for message encryption ([guide](/guide/security/key-vault), [ADR M9](/adr/M9-azure-key-vault-key-provider)) | `Azure.Security.KeyVault.Keys`, `Azure.Identity` |
| `Sinew.Cloud.Azure` | Azure Blob claim-check store (planned; the Key Vault provider moved to its own package) | `Azure.Storage.Blobs`, `Azure.Identity` |
| `Sinew.Cloud.Aws` | AWS KMS key provider, S3 claim-check store | `AWSSDK.KeyManagementService`, `AWSSDK.S3` |
| `Sinew.Cloud.GoogleCloud` | Cloud KMS key provider, Cloud Storage claim-check store | `Google.Cloud.Kms.V1`, `Google.Cloud.Storage.V1` |

## Codecs

| Package | Contents | Dependencies |
|---|---|---|
| `Sinew.Codecs.Protobuf` | Protobuf codec | `Google.Protobuf` |
| `Sinew.Codecs.MessagePack` | MessagePack codec | `MessagePack` |
| `Sinew.Codecs.Avro` | Avro codec with schema registry | `Apache.Avro`, `Confluent.SchemaRegistry` |

System.Text.Json with source-generated contexts is built in and needs no package.

## Workflows, interop, AI and hosting

| Package | Contents | Dependencies |
|---|---|---|
| `Sinew.Workflows.DurableTask` | Start and signal Durable Task orchestrations from messages | `Microsoft.DurableTask.Client` |
| `Sinew.Workflows.Temporal` | Temporal integration | `Temporalio` |
| `Sinew.Workflows.Dapr` | Dapr Workflow integration | `Dapr.Workflow` |
| `Sinew.Interop.MassTransit` | MassTransit envelope mapper | None (maps the wire format; does not reference MassTransit) |
| `Sinew.Interop.NServiceBus` | NServiceBus envelope mapper | None (maps the wire format; does not reference NServiceBus) |
| `Sinew.AI` | MCP tool binding (`MapMcpTools`), MCP authorization, `Microsoft.Extensions.AI` middleware (model rate limits, token budgets) | `ModelContextProtocol.AspNetCore`, `Microsoft.Extensions.AI`; framework reference `Microsoft.AspNetCore.App` |
| `Sinew.Hosting.Serverless` | Azure Functions and AWS Lambda hosting: inline flush, sweeper, trigger adapters | `Microsoft.Azure.Functions.Worker.Extensions.Abstractions`, `Amazon.Lambda.Core`, `Amazon.Lambda.SQSEvents` |
| `Sinew.Aspire` | Aspire hosting integration (`WithSinewTopology`) | `Aspire.Hosting` |

## Testing, migration and tooling

| Package | Targets | Contents | Dependencies |
|---|---|---|---|
| `Sinew.Testing` | `net10.0`, `net11.0` | `TestHost`, `TestCaller`, `FakeDispatcher`, in-memory transport and store, stub transports | `Sinew.Messaging`, `Microsoft.Extensions.TimeProvider.Testing` |
| `Sinew.Testing.Conformance` | `net10.0`, `net11.0` | Conformance kit for transport and store authors | `Sinew.Testing` |
| `Sinew.Compat.MediatR` | `net10.0`, `net11.0` | MediatR-shaped interfaces (`IRequest<T>`, `ISender`, `IPipelineBehavior`, ...) in the `MediatR` namespace, mapped to Sinew. `MediatR.Unit` here is a different type from `Sinew.Unit`, and the package declares the `MediatR` namespace, so remove the `MediatR` package when you add it | `Sinew`. Does not reference MediatR |
| `Sinew.Tool` | `net10.0` (runs on .NET 10 and later) | `sinew`: `manifest`, `manifest check`, `explain`. Built. `topology`, `quarantine`, `schedule` and `store` are not built | .NET tool; reads assemblies with `System.Reflection.Metadata`, so it never loads your code |

None of the packages depends on a test framework or an assertion library.

## Versioning

All packages in a release share one version and follow semantic versioning. The envelope and store schemas are versioned separately: every release reads the previous major version's messages, so services upgrade one at a time without draining queues. A target framework is dropped only in a major release, after Microsoft support for it ends.

## Related

- [Target frameworks](/introduction/target-frameworks)
- [Configuration reference](/reference/configuration)
- [Transports](/guide/transports/)
- [Stores](/guide/stores/)
