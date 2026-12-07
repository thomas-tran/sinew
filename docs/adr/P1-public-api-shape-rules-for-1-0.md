---
title: "P1: Public API shape rules for 1.0"
description: Rules for init-only record properties and additive store and transport SPI changes.
type: design
area: messaging
verified: 3ba3b98
---

# P1: Public API shape rules for 1.0

**Status:** Accepted by the product owner on 2026-12-07 (items B2 and A9 of the [1.0 decisions](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/v1-decisions.md)). Rules only; they change no code · **Scope:** every package with a `PublicAPI.Shipped.txt`, and the store, transport and wire-profile SPI in `Sinew.Messaging`

## Context

After 1.0 a public member can be added in a minor release and removed only in a major one ([SUPPORT.md](https://github.com/thomas-tran/sinew/blob/develop/SUPPORT.md)). Two shapes decide whether the library can still grow without a break: the records that third parties construct, and the interfaces that third parties implement. This ADR states one rule for each, so a reviewer has something to check a change against.

## Decision 1: new members of a public record are optional `init` properties

Positional records that third parties construct or deconstruct keep their positional parameter list. A new member is added as an optional `init` property with a default that means "as before". It is never added as a constructor parameter, and it is never `required`.

Why. A new positional parameter changes the constructor and the `Deconstruct` signature, which breaks every caller that was compiled against the old one, even when the parameter has a default value (the default is baked into the caller, and the old constructor no longer exists). An `init` property adds a member and leaves the existing constructor, `Deconstruct` and `with` expressions as they were. A `required` member makes every existing object initializer fail to compile.

Evidence that the pattern works: `TransportCapabilities.MaxBatchSize` was added as an `init` property after the type existed (`TransportContracts.cs`). Parameter counts today: `OutgoingEnvelope` 13, `SettlementDecision` 5, `TransportCapabilities` 11. `QuarantineQuery.Tenant` follows the rule.

Consequences.

- A reviewer rejects a change that appends a parameter to a positional record in a `PublicAPI.Shipped.txt` package, or adds a `required` member to a type third parties construct.
- A new member has a default that keeps the old behaviour. If no such default exists, the change is a new type or a new overload, not a new member.
- Record equality includes new properties. A change that adds one may change the result of `==` for values built before; say so in the changelog.
- Options classes (B3) are not covered: they already use settable properties.

## Decision 2: the store, transport and wire-profile SPI grows only by additive changes

The SPI stays inside `Sinew.Messaging` (no `Sinew.Messaging.Abstractions` package). The types that make it up are listed in [the store contract page](/guide/stores/message-store#the-spi-and-how-it-may-change). The rule: the SPI grows only by new optional interfaces and new `init` members of its records. An existing interface never gains a member, never changes a signature and never gets a new required implementation.

Why. A third-party store or transport implements these interfaces. A new member on an interface breaks every existing implementation until its author updates it. A new optional interface that the library tests with `is` breaks nobody: an older implementation does not have it and the library falls back.

Evidence that the pattern works: [ADR M14](/adr/M14-retention-and-receiver-supervision) added `IRetentionStore`, `IOutboxBacklogStore` and `IFaultReportingReceiver` as optional interfaces without a change to `IMessageStore`, `ITransport` or `IReceiver`, and `IQuarantineTransaction`, `IReceiptTransaction` and `IRecurringTransaction` were added to `IStoreTransaction` implementations the same way.

Consequences.

- A change that needs a new store capability adds an interface, and the code that uses it tests `store is INewInterface` and keeps the old behaviour when the test is false.
- A change that needs a new field on an SPI record adds an `init` property (Decision 1).
- If the SPI must change incompatibly, it waits for a major version. Splitting the SPI into its own package later is possible, but needs type forwarding and a new package ID; it is not planned.
- Conformance cases ([the testing strategy](/design/testing-strategy)) for an optional interface are opt-in, like the receipt, recurring and quarantine kits.

## Alternatives considered

- **Split the SPI into `Sinew.Messaging.Abstractions` before 1.0.** Cleaner for third-party authors, but it moves about 137 types' worth of decisions, changes every first-party reference and fixes a new package ID. No third-party store or transport author is known, so it solves a problem nobody has yet.
- **Mark the SPI experimental for 1.0.** Keeps the freeze narrow, but every third-party author must suppress a diagnostic, and package validation behaviour with experimental types was not checked.
- **Convert positional records to classes with `init` properties.** Breaks deconstruction and every `new X(a, b, c)` call that exists today.

## Not verified

- Package validation was not run against a hypothetical addition to prove the rules; they follow from how C# binds constructors and interface members.
- The count of "about 137 types" is from the [decision pack](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/v1-decisions.md), not recounted here.
