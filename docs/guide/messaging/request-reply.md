---
title: Request and reply
description: Request/reply over a broker is not built; what to use instead.
type: design
area: messaging
verified: 5457b84
---

# Request and reply

::: info Status
Not built. `IDispatcher` has no `RequestAsync`, and no code correlates a reply message to a waiting caller. Verified against: `Dispatching.cs` and a search of `src/`. Listed in [feature parity](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/feature-parity.md).
:::

Request/reply would send a command to another service over a broker and wait for the answer. This page exists so you do not look for it. A reply that a caller waits for is not durable, and an HTTP call or an event is the better fit.

## What to use instead

| You need | Use |
|---|---|
| An answer now | An HTTP or gRPC call from your own code. |
| The other service's result later | Send a command (or publish an event) and consume the reply as an event. A [saga](/guide/messaging/lightweight-sagas) can hold the state between the two. |

## Related

- [Sending and publishing](/guide/messaging/sending-and-publishing)
- [Lightweight sagas](/guide/messaging/lightweight-sagas)
