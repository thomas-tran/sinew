---
layout: home

hero:
  image:
    src: /sinew-icon.png
    alt: Sinew
  name: Sinew
  text: Dispatch and messaging for .NET 10 and .NET 11
  tagline: MediatR-style handlers, durable messaging on any cloud, and a reviewable record of who can call what. Compiled at build time, Native AOT ready.
  actions:
    - theme: brand
      text: Get started
      link: /introduction/getting-started
    - theme: alt
      text: Guide
      link: /guide/configuration
    - theme: alt
      text: Technical design
      link: /design/

features:
  - title: Familiar, two files per feature
    details: A message and a handler. SendAsync, PublishAsync and behaviors work the way MediatR users expect, and a compatibility package moves existing code over without rewrites.
  - title: Compiled, not reflected
    details: A source generator wires handlers and pipelines at build time. No assembly scanning, no runtime code generation, full Native AOT and trimming on .NET 10 and .NET 11.
  - title: Durable messaging that behaves the same everywhere
    details: Transactional outbox, effectively-once processing, sagas, scheduling and partitioned sequential processing over Service Bus, Kafka, RabbitMQ, SQS/SNS, Pub/Sub and more.
  - title: Any cloud, any common database
    details: Azure, AWS and Google Cloud building blocks; PostgreSQL, SQL Server, Cosmos DB and DynamoDB stores; switch providers in configuration, not code.
  - title: Governed by default
    details: Routes are internal until exposed. Access rules, caller identity (users, services, AI agents), topics and message schemas are listed in a manifest that CI reviews on every change.
  - title: Scales by configuration
    details: The same code runs a back-office app and a peak-sale checkout, with CDC relays, key-parallel consumers, admission control and multi-tenant isolation switched on per service.
---

::: info Status
Sinew is a proposed design. Interfaces, package names and numbers in these pages are design targets to validate during implementation. See the [architecture document](/architecture) for the decisions behind them.
:::
