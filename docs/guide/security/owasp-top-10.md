---
title: OWASP Top 10
description: What Sinew does about each risk in the OWASP Top 10 of 2025, what it leaves to you, and what nobody has checked.
type: reference
area: security
verified: develop 931c6cd
---

# OWASP Top 10

::: info Status
A self-assessment against the [OWASP Top 10:2025](https://owasp.org/Top10/2025/), made on 2026-12-25 by reading the code and by attacking it in tests. It is not a certification, and OWASP certifies no product. Not done: a penetration test of a running service, an independent review of this page, a dedicated cryptography review. The detail per component is in the [threat model](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/threat-model.md).
:::

The Top 10 describes risks of web applications. Sinew is a library in yours, so each risk has a part that Sinew covers and a part only you can. A service is not safe because it uses Sinew.

## Overview

| Risk | Sinew's part |
|---|---|
| [A01 Broken Access Control](#a01-broken-access-control) | Covered, with open design points |
| [A02 Security Misconfiguration](#a02-security-misconfiguration) | Covered, with small gaps |
| [A03 Software Supply Chain Failures](#a03-software-supply-chain-failures) | Covered for the packages |
| [A04 Cryptographic Failures](#a04-cryptographic-failures) | Covered, with open design points |
| [A05 Injection](#a05-injection) | Covered |
| [A06 Insecure Design](#a06-insecure-design) | Covered, with open design points |
| [A07 Authentication Failures](#a07-authentication-failures) | Out of scope, except how a caller is derived |
| [A08 Software or Data Integrity Failures](#a08-software-or-data-integrity-failures) | Covered for encrypted contracts |
| [A09 Security Logging and Alerting Failures](#a09-security-logging-and-alerting-failures) | Logging covered, alerting is yours |
| [A10 Mishandling of Exceptional Conditions](#a10-mishandling-of-exceptional-conditions) | Covered |

## A01 Broken Access Control

**Sinew.** A dispatch without a caller is denied. `[Access]` checks the caller kind and the policy for local dispatch, HTTP, events, batches and sagas, and a resource authorizer checks the record ([access](/guide/security/access)). `MapCommand` and `MapQuery` refuse a route without `[Access]`. The quarantine endpoints need a policy, and refuse a replay or discard that a browser sends from another site. The claim-check reference holds no address, so a message cannot make a receiver call a host of its choice.

**You.**

- Put `[Access]` on every route. A route without it runs for any caller that is in the process.
- With cookie sign-in, protect your own POST routes against cross-site requests: `SameSite` cookies and antiforgery tokens. Sinew guards only its quarantine endpoints.
- Check the tenant in your handlers. The tenant of a message comes from its sender and is not checked against a list.
- A `SagaHost` you create by hand checks no access. `SubscribeSagas` does.

## A02 Security Misconfiguration

**Sinew.** The host stops at the start on a missing key provider, container, queue or store feature. The Service Bus and Event Hubs transports and the Cosmos DB store create nothing by default. The Cosmos DB store refuses an account whose settings would break its guarantees. Problem details name no type or route outside Development. The quarantine endpoints send `Cache-Control: no-store`.

**You.**

- Create topology and tables with a deployment identity, and run the service with fewer rights ([first start](/guide/stores/first-start)). The RabbitMQ transport creates missing queues by default.
- Use TLS to the broker and the database. Sinew does not warn about an `amqp://` address or an emulator outside Development.
- Give the [Container Apps probes](/guide/cloud/azure-container-apps) a port that is not public.

## A03 Software Supply Chain Failures

**Sinew.** Dependencies are pinned in lock files and restored in locked mode. CI fails on a known vulnerability and on a licence that is not allowed. A nightly job checks the NuGet and the documentation packages again. Actions are pinned by commit, CodeQL reads the C# code and the workflows, and releases carry an attestation ([support](/guide/support)).

**You.** Verify the attestation, use lock files, and update when a release fixes a security defect.

## A04 Cryptographic Failures

**Sinew.** An encrypted contract uses AES-256-GCM, and the message ID, contract, tenant, key ID and expiry are authenticated with it ([encryption](/guide/security/encryption)). Data keys can be wrapped by Key Vault.

**You.**

- Mark contracts that hold personal data `[Encrypted]`. Payloads are in clear by default: in the outbox, on the broker, in the quarantine and in a claim-check store.
- Rotate data keys. Sinew does not count their use.
- The key a message names is not bound to its tenant. Do not rely on encryption to separate tenants that share one key provider.
- Idempotency results are stored in clear.

## A05 Injection

**Sinew.** The stores pass every value as a parameter, Cosmos DB included, and table and schema names from options are validated. Nothing on the wire names a .NET type. Values from a message are escaped before they are logged or printed by the tool.

**You.** The SQL, HTML and commands in your handlers. A validated message is still input from outside.

## A06 Insecure Design

**Sinew.** The [threat model](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/threat-model.md) names every open point. Limits exist for the payload, headers, nesting depth, concurrency and retries.

**You.** Rate limits per user, and the business rules an attacker would abuse. Sinew has no rate limiting.

## A07 Authentication Failures

**Sinew.** Sinew authenticates nobody. It builds the caller from the principal ASP.NET Core validated, never from a header or body.

**You.**

- Validate the issuer, audience and tenant of a token in your JWT handler. Sinew does not check the `tid` claim.
- A policy that names authentication schemes does not run them inside a dispatch. Put `RequireAuthorization` on the endpoint. Sinew logs a warning once per policy (event 104).
- The user ID is the `sub` claim alone. If you accept several issuers, make sure two of them cannot issue the same `sub`, or map it yourself.
- The caller of a received message counts as authenticated for `RequireAuthenticatedUser`. Require a claim or a caller kind where that matters.

## A08 Software or Data Integrity Failures

**Sinew.** An encrypted message that was changed is refused. A stored payload is checked against its SHA-256. The deserializer builds registered contracts only. The `sinew` tool reads assemblies without running them.

**You.**

- Anyone who can publish to a queue can forge a message that is not encrypted, its ID and tenant included. Give the send right to the services that need it.
- Duplicate detection compares payloads with a fast hash, not a cryptographic one. A publisher who wants two different payloads to look equal may manage it.

## A09 Security Logging and Alerting Failures

**Sinew.** These are logged as warnings, without user IDs or payloads:

| Event ID | Package | Meaning |
|---|---|---|
| 4 | `Sinew` | A caller was denied a route, with the reason |
| 104 | `Sinew.AspNetCore` | A policy names authentication schemes that a dispatch does not run |
| 205 | `Sinew.Messaging` | A rejected message was not kept, because its ID is already in the quarantine |
| 211, 213, 214 | `Sinew.Messaging` | An operator's replay failed, with the operator's subject |
| 216, 217 | `Sinew.Messaging` | A replay or a discard was refused, with the operator's subject |
| 326 | `Sinew.Messaging` | Rejected messages of a subscription are lost: no dead-letter queue and no quarantine |

`sinew.access.denied` counts denials by route and reason ([metrics](/reference/metrics#security)).

**You.** Keep these logs, and alert on them. Start with a rise in `sinew.access.denied` and in `sinew.quarantine.added`. Sinew has no audit store of its own.

## A10 Mishandling of Exceptional Conditions

**Sinew.** A check that fails to run denies. A message that cannot be read is rejected with a reason and does not stop the receiver, whatever its bytes are. A receiver whose loop dies is replaced and reported. An error in a handler rolls its transaction back.

**You.** Do not catch an exception in a handler and return success. Alert on the [health checks](/reference/metrics#health-checks).

## What the assessment found

The check on 2026-12-25 found defects in released code, and they are fixed in the version after it. The [changelog](https://github.com/thomas-tran/sinew/blob/develop/CHANGELOG.md) lists them under Security. The most serious were a Service Bus message that stopped a receiver without a sign (A10) and sagas that skipped `[Access]` (A01).

## Related

- [Access policy and caller identity](/guide/security/access)
- [Message encryption](/guide/security/encryption)
- [Security design](/design/security)
