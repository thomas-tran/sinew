---
title: Claim check (not built)
description: Claim check, storing large message bodies in blob storage, is not built; this page says what to do instead.
type: concept
area: durability
verified: 5457b84
---

# Claim check (not built)

::: info Status
Not built. No package, option or API for this exists in version 1. A message that is too large for the transport fails when it is sent.
:::

Claim check is not built. It would store a large message body in blob storage and send a small envelope that carries a reference to it. Sinew does not do this. The only related piece is the pointer property of the interop wire profile, which carries a reference written by another system.

## What to do today

- Keep messages below the transport limit. Send an identifier in the message and let the consumer fetch the data from your own storage.
- Check the size limit of your transport on its guide page: [Azure Storage Queues](/guide/transports/azure-storage-queues) (a frame of at most 49152 bytes) or [Azure Service Bus](/guide/transports/azure-service-bus) (256 KiB by default).
- Know what an oversize message does to the outbox. The relay cannot send the row, so it releases it and backs the shard off, and rows behind it in the same shard wait. Keep contracts small enough that this cannot happen.

Blob claim check is listed for after 1.0 in the [version 1.0 plan](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/v1-plan.md).

## Related

- [Message stores](/guide/stores/)
- [Stores that are not built](/guide/stores/other-stores)
- [Roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md)
