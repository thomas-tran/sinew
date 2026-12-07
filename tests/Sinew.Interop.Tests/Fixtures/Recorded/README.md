# Recorded fixtures: drop real recordings here

This folder is empty on purpose. **No message recorded from a real existing system has been tested against Sinew.** The files in
`../Synthetic` were invented from the example contract in the adoption brief. See the guide page "Interop acceptance" in `docs/guide`
for the full explanation and the limits of what a pass means.

## How to add a recording

1. Record a message from your system with the Service Bus SDK or Service Bus Explorer: its message ID, correlation ID, subject, content
   type, every application property (with its type: text, number, boolean or timestamp) and the body, byte for byte.
   **Remove or replace secrets and personal data before the file goes into source control.** Sinew does not scrub anything for you.
2. Save it as one UTF-8 JSON file in this folder (subfolders are allowed), using the format of the files in `../Synthetic`:
   `format` is `sinew-interop-fixture/1`, `origin` is `RECORDED`, `description` says where and when it was recorded (not the content),
   `message` holds the recording and `expect` holds what you require Sinew to read from it.
3. If your system uses other property names than the defaults, copy `profile.example.json` to `profile.json` here and edit it. A file
   may also carry a `profile` object that overrides `profile.json` for that one message.
4. Run `dotnet test --project tests/Sinew.Interop.Tests -c Release --filter-class "*RecordedFixtureTests"`. The test discovers every
   `*.json` file here (other than the profile files), sends each message through the Service Bus transport on the fake client, runs the
   plain-properties profile over what the transport delivers, and compares the result with `expect`. Its name says RECORDED, so a report
   shows which messages were real.

The test is skipped, with that reason, while this folder holds no fixture. To keep recordings outside the repository, set
`SINEW_INTEROP_RECORDED_DIR` (see below) to a folder of fixture files; it is read in addition to this folder.

## What a pass does and does not show

It shows that the plain-properties profile, with your settings, reads your recording into the envelope you expect. It does not decode the
payload into your message type, does not run your handlers, and does not show that your subscription filters, your dead-letter processors
or your workflow triggers accept what Sinew *writes*; those need a message type and code of yours (add a case beside
`BrokerGoldenMessageTests` using your own contract). The fake namespace is not Service Bus.

## Fields of `expect`

| Field | Meaning |
|---|---|
| `outcome` | `accepted` or `rejected` (required) |
| `failureContains` | for `rejected`: text the refusal must contain |
| `contract`, `version` | contract wire name and version read from the message (`version` 0 means none) |
| `messageId`, `correlationId`, `source` | the identity values read |
| `time` | the instant read, ISO 8601 |
| `businessKey` | `{ "name": ..., "value": ... }` |
| `payload` | the payload text the decoder would receive |
| `payloadEmpty` | `true` when the payload must read as empty |

Only the fields you give are checked.
