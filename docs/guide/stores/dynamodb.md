---
title: DynamoDB store (not built)
description: The DynamoDB message store does not exist yet; this page says what to use instead.
type: concept
area: durability
verified: af13b92
---

# DynamoDB store (not built)

::: info Status
Not built. No package, option or API for this exists in version 1.
:::

A DynamoDB store would write outbox and inbox items in the same transaction as your business items. Nothing of this is implemented, so there are no options, metrics or configuration to document.

## What to use today

- Use PostgreSQL or the [EF Core store](/guide/stores/entity-framework-core) on SQL Server or PostgreSQL.
- Use the [in-memory store](/guide/stores/message-store) for tests only.

## Related

- [Message stores](/guide/stores/)
- [Stores that are not built](/guide/stores/other-stores)
- [Roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md)
