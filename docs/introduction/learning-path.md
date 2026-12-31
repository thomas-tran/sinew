---
title: Learning path
description: The order to read the Sinew documentation in, from first contact to running a service, with the page to open at each step.
type: concept
area: introduction
verified: 5457b84
---

# Learning path

::: info Status
Built. Tested on .NET 10 and .NET 11. This page only orders other pages; their status banners say what each one verified. The latest stable version is 1.0.0; 1.1.0-rc.2 is a release candidate of the next minor version.
:::

The site has eight sections. You do not need all of them. This page gives the order that works for most readers and the shortcuts for the rest.

## The path

1. **New to Sinew.** Read [What is Sinew?](/introduction/what-is-sinew) and [Key capabilities](/introduction/capabilities). Decide with [Choosing Sinew](/introduction/choosing). About 15 minutes.
2. **Concepts.** Read the [concept pages](/concepts/) in order before you build; each ends with next steps. In-process use needs only message, handler and dispatcher and pipeline. About 30 minutes.
3. **Tutorial.** Build the shop with the [tutorial track](/tutorials/), starting at [Getting started](/introduction/getting-started). About two hours for all six.
4. **Use case.** Pick the one closest to your problem: [reliable order placement](/use-cases/reliable-order-placement), [order fulfilment saga](/use-cases/order-fulfilment-saga), [migrating from MediatR](/use-cases/migrating-from-mediatr), or follow one order through a store in the four-part [e-commerce series](/use-cases/ecommerce/).
5. **Guide.** Open the [how-to guide](/guide/) for the task in front of you.
6. **Operations.** Before go-live read [operations](/operations/), then keep [failure behaviour](/guide/operations/failure-behaviour) and the [runbook](/guide/operations/outbox-runbook) close.
7. **Reference and design.** Look things up in the [reference](/reference/). Read the [technical design](/design/) and the [decision records](/adr/) when you need to know why.

## Shortcuts

| You are | Start at |
|---|---|
| Replacing MediatR | [Migrating from MediatR](/use-cases/migrating-from-mediatr) |
| Only dispatching in process | [Getting started](/introduction/getting-started), then [tutorial 2](/tutorials/add-the-pipeline) |
| Adding reliable events to a service | [Tutorial 3](/tutorials/reliable-messaging-with-the-outbox) |
| Reviewing the design | [Architecture overview](/architecture), then the [decision records](/adr/) |
| Operating a service | [Operations](/operations/) |

## What is not covered

Pages marked "(not built)" in the sidebar describe features that do not exist. They sit in the Roadmap group and are not part of the path.

## Related

- [Concepts](/concepts/)
- [Tutorials](/tutorials/)
- [Use cases](/use-cases/)
