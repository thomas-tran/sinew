---
title: Interop acceptance suite
description: The interop acceptance test suite, what it proves and how to add your own recordings.
type: guide
area: messaging
verified: 5457b84
---

# Interop acceptance suite

::: info Status
Built and tested with synthetic messages and a fake Service Bus client; the subscription-filter scenarios also run, opt in, against the Service Bus emulator. Not verified: any recording from a real system, and a real Service Bus namespace.
:::

The interop acceptance suite is the set of tests that shows Sinew can read what an existing publisher writes and write what an existing consumer reads, on the Service Bus transport and under the Azure Functions trigger. It lives in `tests/Sinew.Interop.Tests`.

::: warning No real recording has been tested
Every message in the suite is **SYNTHETIC**: invented for these tests from the example contract in the adoption brief (an order platform that publishes `orders.order-placed` and receives a partner's mixed-case `Fulfilment.ShipmentDispatched`). **None was recorded from an existing system.** A passing run shows that Sinew does what its profile options say. It does not show that your system's messages read or write correctly. Only recordings from your system can show that, and the suite has a place to put them (see [Drop in your own recordings](#drop-in-your-own-recordings)).

The broker in these tests is a fake Service Bus client written from the service documentation, not Service Bus. Only the filter-routing scenarios also run against the Service Bus emulator, and only when you accept the emulator's licence terms.
:::

## What is checked

| Case from the brief | Where | What a pass shows | Kind |
|---|---|---|---|
| Sinew reads a message an existing publisher wrote | `BrokerGoldenMessageTests`, `SyntheticFixtureTests` | Plain properties (text, numbers, timestamps) become the envelope: ID, correlation ID, producer, time, business key, contract by name | Characterises tiers 1.6 and 1.8; the typed timestamp case found a defect (below) |
| A non-Sinew consumer reads a message Sinew wrote | `BrokerGoldenMessageTests` | Through the Service Bus SDK types the message has plain string properties, subject, correlation ID, a JSON body, no `ce_*` or `sinew.*` properties | Characterisation |
| Empty body as `{}` | `BrokerGoldenMessageTests` | With `EmptyBodyAsObject` on, the broker holds `{}`; off (the default), it holds zero bytes | Characterisation |
| Subscription filter on the message-type property | `SubscriptionFilterRoutingTests`, `SqlFilterPredicateTests`, `EmulatorFilterRoutingTests` | The property a filter needs is present under the configured name with the exact value. In the default run the predicate is evaluated by **a small evaluator in the test, not the broker's**. `EmulatorFilterRoutingTests` runs the same scenarios against real subscription rules on the emulator (opt in with `SINEW_ACCEPT_SERVICEBUS_EMULATOR_EULA=Y`) | Characterisation |
| Dead-letter contract | `BrokerSettlementTests`, `FunctionsAdapterAcceptanceTests` | Reason, description and properties reach the dead-letter record, through the receiver and through the trigger actions. In the cases tested, the description and properties carry neither the payload nor an exception message; the properties carry the exception type | Characterisation |
| Complete last | `BrokerSettlementTests`, `FunctionsAdapterAcceptanceTests` | The handler and `OnSucceeded` run while the message is still locked; the broker is told afterwards; no hook runs after settlement. A failing hook leaves the message unsettled | Characterisation |
| One receiver under Functions | `FunctionsAdapterAcceptanceTests` | With `RunReceivers = false` the worker opens no receiver (a control test shows the probe would see one), and the message is settled only through the actions | Characterisation |
| Business key, correlation and message ID round trip | `BrokerGoldenMessageTests` | The same values come out of a Sinew consumer that went in at staging | Characterisation |
| Unregistered contract | `BrokerSettlementTests`, `FunctionsAdapterAcceptanceTests` | Dead-lettered as `UnknownContract` with the name; no handler runs; the payload is not parsed or echoed | Characterisation |

"Characterisation" means the test pins behaviour that was built earlier (ADR [M8](/adr/M8-string-identity-and-wire-profiles), [M10](/adr/M10-consumer-lifecycle-and-failure-policies), [M12](/adr/M12-azure-service-bus-and-functions)) and passed when first written. It is evidence that the behaviour holds end to end, not that new behaviour was needed.

## A defect the suite found

A publisher that writes an AMQP timestamp as a typed property (the SDK returns a `DateTime` or `DateTimeOffset`) had its time read through `Convert.ToString`: a month-first text with no fraction and no zone. The message time lost its milliseconds, and an offset value was not converted to UTC. The Service Bus transport and the Functions adapter now turn a timestamp property into round-trip UTC text. The test failed first, in both `ReceiverTests` (transport) and the golden-message tests (end to end).

## The fake client seam

The transport's own tests use a fake namespace made of subclasses of the Service Bus SDK client types. The interop project compiles the same files (linked, not copied). The fake models peek-lock, delivery count, scheduled enqueue, duplicate detection, dead-lettering with reason, description and properties, and topics with subscriptions. It has **no subscription filters**, no throttling and no real lock clock, and a difference from the service is possible. The emulator run exists to cover the filters. The tests that need the broker (settlement, ordering, routing) read the state of the fake after Sinew has acted.

## Drop in your own recordings

A recording tests more than any synthetic message. The suite reads fixture files from a folder, so adding one is a file, not code.

1. Record a message from your system with the Service Bus SDK or a tool such as Service Bus Explorer. Keep the message ID, correlation ID, subject, content type, every application property **with its type**, and the body.
2. **Remove or replace secrets and personal data** before the file goes into source control. Sinew does not scrub anything.
3. Save it as a UTF-8 JSON file under `tests/Sinew.Interop.Tests/Fixtures/Recorded` (subfolders are allowed):

```json
{
  "format": "sinew-interop-fixture/1",
  "origin": "RECORDED",
  "description": "Shipment notice from the ERP, queue fulfilment, recorded 2026-01-15",
  "message": {
    "messageId": "FUL-2026-77",
    "correlationId": "case-4711/2026",
    "subject": "Fulfilment.ShipmentDispatched",
    "contentType": "application/json",
    "properties": {
      "MessageType": "Fulfilment.ShipmentDispatched",
      "ContractVersion": 1,
      "Timestamp": { "type": "timestamp", "value": "2026-12-05T11:30:00.123Z" }
    },
    "body": "{\"orderNumber\":\"SO-1001\",\"carrier\":\"DHL\"}"
  },
  "expect": {
    "outcome": "accepted",
    "contract": "Fulfilment.ShipmentDispatched",
    "messageId": "FUL-2026-77",
    "time": "2026-12-05T11:30:00.123Z"
  }
}
```

Property values are JSON strings, whole numbers, booleans, or an object with `type` `timestamp` (a UTC `DateTime`) or `timestamp-offset` (a `DateTimeOffset`). Use `bodyBase64` instead of `body` for a body that is not text. The `expect` fields are `outcome` (`accepted` or `rejected`), `failureContains`, `contract`, `version`, `messageId`, `correlationId`, `source`, `time`, `businessKey`, `payload` and `payloadEmpty`; only the ones you give are checked.

4. If your system names its properties differently, copy `profile.example.json` in that folder to `profile.json` and edit it. A fixture can override the folder's settings with its own `profile` object. An unknown setting name is an error, so a typo does not pass quietly.
5. Run the recorded-fixture tests:

```powershell
dotnet test --project tests/Sinew.Interop.Tests -c Release --filter-class "*RecordedFixtureTests"
```

Or point the tests at a folder outside the repository, for recordings that cannot be committed:

```powershell
$env:SINEW_INTEROP_RECORDED_DIR = "D:\recordings\partner-a"
```

`RecordedFixtureTests` finds every `*.json` file under the recorded folder (and under that variable's folder), except `profile*.json`. Each file runs through the Service Bus transport on the fake client and the plain-properties profile, and the result is compared with `expect`. Test names start with `RECORDED fixture`, so a report shows which messages were real; the synthetic ones start with `SYNTHETIC fixture`. A file in the recorded folder whose `origin` is not `RECORDED` fails, so a synthetic file cannot be passed off as a recording.

While the recorded folder has no fixture the test is reported as **skipped**, with the reason "No recorded fixture is present". That skip is the honest state of this repository.

What a recorded fixture does not cover: it checks the profile's read side only. It does not decode the payload into your message type, run your handlers, or show that your subscription rules, dead-letter processors or workflow triggers accept what Sinew writes. Those need your own contract and code; add a case beside `BrokerGoldenMessageTests`.

Fixture files are copied to the test output folder at build time. A fixture you delete stays in an old output folder until you clean it (`dotnet clean`, or delete `bin`), so delete the copy there as well when you remove one.

## Limits

- No message from a real system and no real Service Bus namespace were involved. The fake is not the broker, and the emulator is not the service.
- The subscription-filter evaluator is test code written from the documented syntax. The emulator test compares it with the emulator's rule engine, not with a real namespace. Whether the broker matches property names case-insensitively was not checked, and the tests use the exact configured name.
- The Functions tests run the adapter against a fake settlement object, not in a Functions host. The host's own receiver, lock renewal and trigger binding were not exercised.
- In the Functions worker test the worker has no handler for the order, so the pipeline refuses it with `NoHandler`; the test is about who settled, not what the handler did. Handler discovery needs the source generator, which the interop project does not reference.
- The `SINEW_INTEROP_RECORDED_DIR` folder is read by the same discovery code the tests cover, but setting the variable itself is not covered by a test.
- Fixtures are read from the test output folder, so a recording added to the repository is used after the next build.

## Related

- [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop)
- [Azure Service Bus transport](/guide/transports/azure-service-bus)
- [Azure Functions trigger](/guide/transports/azure-functions)
- [Consumer lifecycle](/guide/messaging/consumer-lifecycle)
- [ADR M8](/adr/M8-string-identity-and-wire-profiles), [ADR M12](/adr/M12-azure-service-bus-and-functions)
