---
title: Cosmos DB store (not built)
description: The Cosmos DB message store does not exist yet; this page says what to use instead.
type: concept
area: durability
verified: 5457b84
---

# Cosmos DB store (not built)

::: info Status
Not built. No package, option or API for this exists in version 1.
:::

There is no Cosmos DB message store. It is not built, so there are no options, metrics or configuration to document. The idea is a store that keeps outbox, inbox and saga documents next to your business documents and commits them in one transactional batch.

## What to use today

- Keep message state in PostgreSQL, or in SQL Server or PostgreSQL through the [EF Core store](/guide/stores/entity-framework-core), in the same database transaction as your business data.
- Use the [in-memory store](/guide/stores/message-store) for tests only. It keeps nothing across restarts.

## Related

- [Message stores](/guide/stores/)
- [Stores that are not built](/guide/stores/other-stores)
- [Roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md)
