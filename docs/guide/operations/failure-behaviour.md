---
title: Failure behaviour
description: What Sinew does when a process, broker or store fails, which delivery guarantee holds, and what an operator sees and does.
type: operations
area: operations
verified: 5457b84
---

# Failure behaviour

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: in-memory fakes, PostgreSQL 17.6 in Docker, the Service Bus emulator and Azurite where the test table names them. A broker outage is tested at the network level for Storage Queues and against a fake namespace for Service Bus. Not verified: a real Azure subscription, a real Azure outage, SQL Server failure behaviour, and the limits listed at the end of this page.
:::

This page says what Sinew does when something fails, which delivery guarantee you keep, what an operator can see, and what you have to do. Every row names the automated test that shows it, so you can read the test instead of trusting the sentence. The last section lists what the tests do not cover.

## The guarantee in one paragraph

Delivery between services is **at least once**. The outbox commits with your business data, the relay sends until the broker accepts, and the broker redelivers until a consumer settles. A message can therefore arrive more than once, with the same message ID. The consumer's inbox turns that into **effectively once** for work done through the handler's own store transaction: the inbox record and the handler's writes commit together or not at all. Sinew never gives **at most once**: it does not drop a message to avoid a duplicate. Work a handler does outside that transaction (an HTTP call, a second database, an email) can run again; pass `ConsumeContext.IdempotencyKey` downstream.

## The matrix

In the guarantee column, "at least once" means the message can arrive again, and "effectively once" means that repeat does not repeat the committed effect.

| Failure | What the framework does | Guarantee | What the operator sees | What you must do |
|---|---|---|---|---|
| Process crashes between the handler commit and the settle | The broker redelivers. The inbox finds the record and completes the message as a duplicate without running the handler | At least once delivery, effectively once effect | `sinew.duplicates` (`sinew.layer=consumer`), `sinew.consumer.handled` outcome `duplicate` | Nothing. Keep handler writes in the handler's transaction |
| Process crashes between the outbox commit and the send | The row is committed, so a later relay sends it. Nothing is lost | At least once | `sinew.relay.sent` resumes on restart; the relay health check is unhealthy until the first cycle | Nothing |
| Process crashes after the send and before the mark | The row is claimed but not marked, so the relay sends it again after the claim lapses, with the same message ID. The inbox absorbs the second copy | At least once delivery, effectively once effect | `sinew.duplicates`, a second send of one ID | Nothing. Size the claim and lease times for how long you can wait after a crash |
| Host restarts, graceful | The host stops taking messages, waits for in-flight handlers up to `ShutdownTimeout`, then the relay finishes its batch, makes a last cycle and releases its lease | At least once | Listener and relay stop logs; no lost leases | Set `ShutdownTimeout` above your longest handler, or accept cancellation and redelivery |
| Host is killed, or `ShutdownTimeout` runs out | In-flight handlers are cancelled, their transactions roll back, the messages are redelivered to another host. A relay lease expires and another relay takes the shard | At least once | `sinew.consumer.handled` retries rise on the survivor; `sinew.relay.lease.lost` if the old relay returns | Nothing. Handlers must tolerate cancellation |
| Duplicate delivery | The inbox compares the message ID and payload hash per consumer. A repeat while the first attempt runs waits for it; a repeat after commit completes as a duplicate. A failed first attempt lets the repeat run the handler itself | Effectively once for store effects | `sinew.duplicates`; the `OnSucceeded` hook runs again on a redelivery so a hook that failed once is not lost | Make hooks idempotent. Make non-store side effects idempotent |
| Lease or lock lost during the handler | The handler's token is cancelled, its transaction rolls back and the broker redelivers. A late settle on a lost lock is counted and does not stop the receiver | At least once | `sinew.consumer.lease.lost`; settle logs | Keep handlers shorter than the lock, or raise the lock duration. A handler that ignores its token can still finish side effects |
| Lease or lock lost during a hook | A failed renewal is logged (event 203 or 204) and the hook continues. The transport's own lease rules apply, so the message may come back and run the hook again | At least once | Warning log 203 (hook) or 204 (held for a batch or key) | Make hooks idempotent |
| Relay loses its shard lease between send and mark | The fenced mark touches no rows; the new owner sends the row again. Both copies carry one ID | At least once | `sinew.relay.lease.lost` | Nothing |
| Poison message | `OnFailed` runs, then the failure policy retries with backoff until `MaxDeliveryAttempts`, then rejects as `RetriesExhausted`. With `QuarantineRejected` the message is parked in its own transaction. The handler's work for each failed attempt is rolled back | Not delivered; kept for replay | `sinew.quarantine.added` by reason; log 200 per failed attempt, 201 on rejection | Fix the cause, then replay from quarantine. Without quarantine the message goes to the broker's dead-letter queue, if it has one |
| Parking a poison message fails | The exception reaches the receiver, nothing is settled and the message is not rejected, so the broker redelivers it | At least once | The exception reaches the receiver; what it does next is the transport's | Restore the store |
| Broker outage during send | The relay releases the batch, counts the attempt and backs the shard off with jitter. A send that takes longer than half of `LeaseTtl` is cancelled and handled the same way. When the broker returns, the same IDs are sent | At least once | Log 100 (warning), `sinew.relay.shards.backing_off`, relay check degraded | Restore the broker. The outbox keeps the messages |
| Broker outage during receive | The Service Bus and Storage Queues receivers log each failed receive, back off up to a cap and keep polling; nothing is locked, so the messages stay on the queue with their delivery count unchanged and arrive once the broker is back. A receiver that dies is replaced by the host after a delay | At least once | Service Bus log 400 and Storage Queues log 300 (warning) per failed poll; for a dead receiver log 320 (error), `sinew.receiver.restarts`, consumers check unhealthy while it waits | Restore the broker. No restart is needed |
| Broker outage during settle | The settle throws and is logged. The message stays locked, then returns when the lock expires with a higher delivery count. The receiver keeps running. If the handler had committed, the inbox makes the repeat a duplicate | At least once delivery, effectively once effect | Settle failure log from the transport; delivery count rises | Nothing |
| Store outage during stage | The staging call throws to the caller. Nothing is staged and the business row rolls back with it | Nothing sent | The exception at the call site | Retry the request. Do not catch and continue: the event is not in the outbox |
| Store outage while recording the inbox entry, or at commit | The attempt fails and the failure policy retries. The handler's work rolls back; the redelivery commits once. If every attempt fails the message is rejected as `RetriesExhausted` | At least once | Log 200 with the stage; `sinew.consumer.handled` retry | Restore the store. Check the dead-letter queue or quarantine after a long outage |
| Store outage during relay claim | The cycle fails, is logged, and the loop backs off and continues | At least once | Log 101 (error), relay check unhealthy, store check unhealthy | Restore the store |
| Store outage during relay mark-sent | The cycle fails. The row stays claimed, so it is sent again after the claim lapses and the inbox absorbs the repeat | At least once delivery, effectively once effect | Log 101, then `sinew.duplicates` | Nothing |
| Store outage during retention or maintenance | The failing kind is counted and logged; other kinds and the next interval run | Not affected | `sinew.retention.failures`, logs 300 and 310 | Restore the store. Tables grow while retention cannot run |
| Cancellation mid-batch | The batch handler's token is cancelled, nothing in the batch commits, and the cancellation reaches the transport so the broker redelivers. The next host handles the whole batch | At least once | Stop logs | Nothing |
| Cancellation mid-ordered-key | The key's later messages do not run. The next host takes the key and handles it in order, with no repeated commit | At least once, order kept | Stop logs | Nothing |
| Clock skew on scheduled messages | Due times are compared with the clock of whichever process asks. A relay clock ahead sends early by the skew; one behind sends late by the skew and loses nothing. A consumer clock ahead of `ExpiresIn` rejects the message as `Expired` | At least once | `sinew.clock.skew`; warning log 342 | Run NTP on every host. Treat scheduled times as accurate to the skew between hosts |
| Relay clock far ahead of the lease length | The relay can take a lease another relay still holds, so a row can be sent twice. The inbox still handles it once | At least once delivery, effectively once effect | `sinew.clock.skew`, relay check degraded, `sinew.relay.lease.lost`, `sinew.duplicates` | Keep clock skew at or below one sixth of `LeaseTtl` (5 s by default). See [clock skew tolerance](#clock-skew-tolerance) |
| A connection dies inside a staging transaction | The publish fails to the caller and both the business row and the event roll back together | Nothing sent | The exception at the call site | Retry the request |
| An outbox row cannot be decoded | Characterised as a **limit** for the bad row's own shard, isolated from the others. The relay gives the claimed batch back, logs event 102, counts `sinew.relay.shard.failures`, backs that shard off and carries on with the other shards in the same cycle; the cycle does not throw. The rows behind the bad one in the same shard wait, so a key order never inverts. This is the default, `UnreadableRows = Block` | Rows in the bad shard are delayed until an operator acts. Other shards are not delayed | Log 102 (error), `sinew.relay.shard.failures`, `sinew.relay.shards.failing`, relay check unhealthy | Follow the [outbox runbook](/guide/operations/outbox-runbook): remove or repair the row. A row written by a newer build (envelope version above the relay's) is not corrupt: upgrade the relay instead |
| A damaged outbox row, with `RelayOptions.UnreadableRows` set to `Quarantine` | The relay moves the row to the quarantine in one transaction and sends the rows behind it. A store failure or a crash during the move leaves the row in exactly one of the two places. A row a newer build wrote still blocks its shard | The parked message is not sent until an operator releases it. **Per-key order is broken for its ordering key**; other keys keep theirs | Log 106 (error), `sinew.relay.rows.quarantined`, `sinew.quarantine.added` with `UnreadableOutboxRow` | [Repair and release it, or discard it](/guide/operations/outbox-runbook#a-parked-row) |

## Tests behind each row

The tests live in the repository and run in CI on `net10.0` and `net11.0`. Those marked "PostgreSQL" need Docker and are tagged `Integration`.

| Failure | Tests |
|---|---|
| Crash after handler commit | `ConsumerFailureTests.Crash_between_the_handler_commit_and_settlement_redelivers_and_the_inbox_runs_the_handler_once`; PostgreSQL: `PostgreSqlFailureMatrixTests.Crash_between_the_handler_commit_and_settlement_is_a_duplicate_for_a_consumer_on_a_new_connection` |
| Crash between outbox commit and send | `OutboxCrashTests.Crash_after_commit_and_before_any_send_loses_nothing_a_new_relay_sends_the_event`; PostgreSQL: `PostgreSqlOutboxPublishTests.Crash_between_commit_and_send_loses_nothing_a_restarted_process_sends_the_event` |
| Crash after send, before mark | `OutboxCrashTests.Crash_after_send_and_before_mark_delivers_twice_with_one_message_id_and_the_consumer_handles_it_once`; PostgreSQL: `PostgreSqlOutboxPublishTests.Crash_after_send_and_before_mark_resends_with_one_message_id_and_the_inbox_handles_it_once` |
| Restart of host and relay | `ShutdownAndTakeoverTests`: `Graceful_stop_waits_for_the_in_flight_handler_and_the_message_is_not_redelivered`, `Stop_that_cannot_wait_cancels_the_handler_and_another_host_handles_the_message_once`, `Host_killed_mid_processing_is_replaced_by_another_and_every_message_is_handled_once`, `Relay_host_killed_after_send_and_before_mark_is_replaced_when_its_lease_expires_and_the_inbox_removes_the_duplicate`, `Graceful_stop_lets_the_relay_finish_the_batch_it_is_sending_and_releases_its_lease`, `Second_relay_host_takes_over_the_lease_of_a_host_that_stopped_cleanly` |
| Duplicate delivery | `ConsumerFailureTests.A_redelivery_that_overlaps_the_running_handler_waits_for_it_and_completes_as_a_duplicate`, `...overlaps_a_handler_which_then_fails_runs_the_handler_itself_and_commits_once`, `A_redelivery_while_the_succeeded_hook_runs_runs_the_hook_again_as_a_duplicate`; `MessageConsumerTests.OnMessage_for_a_duplicate_runs_the_handler_once_and_completes_both`; store conformance CK_S05 |
| Lease loss during the handler | Service Bus `ReceiverTests.The_handler_token_is_cancelled_when_the_lock_cannot_be_renewed_because_it_is_lost` and `A_lost_lock_when_the_sink_settles_is_counted_and_does_not_stop_the_receiver`; Storage Queues `The_handlers_token_is_cancelled_when_the_lease_is_lost` |
| Lease loss during hooks | `ConsumerLifecycleTests.A_renewal_that_fails_does_not_fail_the_hook_and_is_logged`, `A_redelivery_the_inbox_calls_a_duplicate_still_runs_OnSucceeded_so_a_hook_that_failed_once_is_not_lost` |
| Relay lease loss | `OutboxRelayTests.RunOnce_when_the_lease_is_lost_between_send_and_mark_counts_it_and_the_new_owner_wins` |
| Poison message | `QuarantineConsumerTests.A_message_whose_retries_are_exhausted_is_parked_after_the_failure_hook_and_the_handlers_work_is_rolled_back`, `When_parking_fails_the_exception_reaches_the_receiver_and_the_message_is_not_rejected`, `A_redelivered_rejection_is_parked_once`; `LifecycleHostTests.A_quarantining_subscription_parks_the_poison_message_and_an_operator_replays_it_after_the_fix` |
| Broker outage, send | Storage Queues `BrokerOutageTests.A_relay_that_cannot_reach_the_queue_keeps_the_event_and_sends_it_once_when_the_queue_is_back` (Azurite behind a proxy that cuts the network); Service Bus `BrokerOutageTests.A_send_during_an_outage_fails_for_the_whole_batch_and_stores_nothing_and_the_same_batch_sends_after_it`; `OutboxRelayTests.RunOnce_when_the_transport_throws_releases_the_rows_and_backs_off_then_resends_the_same_id`; `HealthCheckTests.Relay_check_is_degraded_while_a_shard_backs_off_after_a_failed_send`; PostgreSQL: `PostgreSqlStoreTests.Relay_when_the_transport_throws_keeps_the_row_counts_attempts_and_sends_it_once_the_broker_recovers` |
| Broker outage, receive | Storage Queues `BrokerOutageTests.A_receiver_that_loses_the_queue_keeps_polling_and_delivers_what_arrives_after_the_queue_is_back`; Service Bus `BrokerOutageTests.A_receiver_that_cannot_reach_the_namespace_leaves_the_message_on_the_queue_and_delivers_it_once_after_the_outage`; `ReceiverRestartTests.A_receiver_that_died_is_replaced_and_delivers_again`, `The_health_check_is_unhealthy_while_a_receiver_waits_for_its_replacement_and_healthy_after`; Service Bus `A_failed_receive_is_retried_with_backoff_and_messages_arrive_afterwards` |
| Broker outage, settle | Service Bus `BrokerOutageTests.An_outage_that_starts_while_a_message_is_being_handled_leaves_it_locked_then_redelivered_and_the_receiver_keeps_going`, `SettlementFailureTests.A_broker_outage_while_settling_leaves_the_message_locked_until_the_lock_runs_out_and_the_receiver_keeps_going` (complete, retry, reject); Storage Queues `SettlementFailureTests.A_service_outage_while_deleting_a_handled_message_redelivers_it_after_the_visibility_timeout_and_the_receiver_keeps_going`; transport conformance CK_T05 |
| Store outage, stage | `HostFailureTests.Store_outage_while_staging_fails_the_publish_to_the_caller_and_stages_nothing`; PostgreSQL: `A_connection_that_dies_during_staging_fails_the_publish_and_rolls_back_the_business_row_and_the_event` |
| Store outage, inbox record and commit | `ConsumerFailureTests`: `Store_outage_while_recording_the_inbox_entry_retries_the_message_and_the_redelivery_commits_it_once`, `Store_outage_at_commit_rolls_back_the_handlers_work_and_the_redelivery_commits_it_once`, `Store_outage_while_the_handler_stages_a_follow_up_retries_the_message_and_stages_nothing_from_the_failed_attempt`, `Store_outage_that_outlasts_every_attempt_rejects_the_message_as_retries_exhausted_and_commits_nothing` |
| Store outage, relay claim | `HealthCheckTests.Relay_check_is_unhealthy_while_the_hosted_relay_cannot_reach_the_store`, `Store_check_is_unhealthy_and_names_the_failure_when_the_store_is_unreachable` |
| Store outage, relay mark-sent | `HostFailureTests.Store_outage_while_the_relay_marks_rows_sent_is_logged_and_the_resend_is_absorbed_by_the_inbox` |
| Store outage, retention | `RetentionTests.A_kind_that_fails_is_counted_and_does_not_stop_the_other_kinds`; `MaintenanceTests.Maintenance_survives_a_store_failure_and_purges_on_a_later_run` |
| Cancellation mid-batch | `HostFailureTests.A_host_that_stops_in_the_middle_of_a_batch_commits_nothing_and_the_next_host_handles_the_whole_batch`; `BatchConsumerTests.Cancellation_while_the_handler_runs_reaches_the_caller_and_commits_nothing` |
| Cancellation mid-ordered-key | `HostFailureTests.A_host_that_stops_in_the_middle_of_an_ordered_key_hands_the_key_on_without_reordering_or_repeating_a_commit`; `OrderedMessageSinkTests.Cancellation_while_a_retry_waits_throws_and_nothing_further_runs_for_the_key` |
| Clock skew | `ClockSkewTests` (consumer ahead of or behind `ExpiresIn`); PostgreSQL: `A_relay_whose_clock_runs_ahead_sends_a_scheduled_message_early_by_the_skew`, `A_relay_whose_clock_runs_behind_sends_a_scheduled_message_late_by_the_skew_and_does_not_lose_it`, `A_relay_whose_clock_runs_ahead_by_more_than_the_lease_takes_a_live_lease_and_the_message_is_sent_twice_but_handled_once`; `PostgreSqlSchedulingTests.A_scheduled_message_survives_a_restart_and_is_sent_once_when_due` |
| Unreadable outbox row | `RelayFailureTests.A_row_with_an_unreadable_envelope_holds_back_its_own_shard_and_the_rows_behind_it`, `An_unreadable_row_in_one_shard_does_not_stop_the_other_shards`, `An_unreadable_row_in_the_last_shard_does_not_stop_the_shards_before_it`, `An_unreadable_row_is_counted_per_shard_and_logged_at_error`, `A_shard_with_an_unreadable_row_backs_off_before_it_is_tried_again`, `The_relay_check_is_unhealthy_while_a_shard_cannot_read_a_row` |
| Damaged outbox row, quarantine on | `RelayQuarantineTests` (among them `A_damaged_row_is_parked_and_the_rows_behind_it_are_sent`, `A_row_in_a_newer_format_blocks_the_shard_and_is_not_parked`, `A_transport_failure_parks_nothing`, `A_store_failure_while_parking_blocks_the_shard_and_the_row_is_parked_once_the_store_is_back`, `A_relay_that_dies_while_parking_loses_no_row_and_parks_none_twice`), `OutboxQuarantineReleaseTests`, `PostgreSqlOutboxRepairTests` (PostgreSQL), `SqlServerOutboxRepairTests` (SQL Server) and the store kit `OutboxQuarantineStoreConformanceTests` |

Store outages are injected with `FaultInjectingStore`, which fails one named operation (begin, stage, record inbox, commit, claim, mark sent, release, add quarantine) and forwards the rest.

## What the logs, traces and metrics never hold

Tests drive a message through every path above (a failed send, a resend, a delivery, a handler failure to quarantine, a tampered body, a wrong key, an unknown key, no handler) and search the captured logs, spans, metric tags and quarantine records for the payload, the business key value and the key material. Findings:

- Logs, metric tags and quarantine text fields hold no payload plaintext and no key material (`NoSecretsInTelemetryTests`).
- An encrypted body stays encrypted in a quarantine record. A message that arrived in plaintext (no handler, or a plaintext message for a contract that requires encryption) is stored as it arrived, because that is what the sender put on the wire.
- The failure detail sent to the broker names the exception type and never its message.
- A connection string passed where a namespace is expected is refused without echoing its key (Service Bus `ConnectionStringSecretTests`). A wrong PostgreSQL password does not appear in the exception that Npgsql throws (`PostgreSqlConnectionSecretTests`).
- Span attributes do include `[BusinessKey]` values, as documented. Metric tags never include a message ID, ordering key or business key.
- A handler's own exception message is logged and traced as the handler wrote it. If your handler puts a secret in an exception message, it will be in the log. Sinew does not rewrite exception text.

## Clock skew tolerance

Sinew does not use the database clock. Every lease, claim and due decision uses the `TimeProvider` of the host that makes the call, and the store passes that time to SQL as a parameter (the PostgreSQL store has no SQL `now()`). Two hosts with different clocks can therefore disagree about whether a lease is still live or a message is due. The host measures the difference and warns, but it does not correct for it.

What skew does:

- **Scheduled messages.** A relay whose clock is ahead sends a message early by the skew. A relay whose clock is behind sends it late by the skew and loses nothing.
- **Leases and claims.** The relay lease and the outbox claim both last `LeaseTtl`, which is 30 seconds by default, and the relay renews the lease on every cycle. A relay whose clock is ahead of the lease holder by more than the remaining lifetime of the lease sees it as expired and can take it. Both relays then send the same rows. The copies carry one message ID and the inbox handles the message once, so the effect is a duplicate send, not a duplicate effect.
- **Expiry.** A consumer whose clock is ahead of a message's `ExpiresAt` rejects it as `Expired`.

What to do:

- Run NTP (or the cloud provider's time service) on every host that runs a relay or a consumer.
- Keep the maximum skew between any two hosts at or below **one sixth of `LeaseTtl`: 5 seconds with the default 30 seconds**. The reasoning: a steal needs a skew larger than the lease's remaining life. Right after a renewal that is nearly the whole `LeaseTtl`, but a relay that is backing off or busy renews late (the relay backoff reaches 30 seconds, as long as the lease), so the remaining life can be much shorter. A sixth leaves room for that. Never allow more than a quarter of `LeaseTtl`.
- If you change `LeaseTtl`, change the limit with it, in the same ratio. A shorter `LeaseTtl` makes the limit tighter.
- Treat scheduled times as accurate only to the skew between hosts.

### How skew is detected

Every process that calls `UseHost()` reads the clock of the database at start and then every five minutes, and compares it with its own.

- The gauge `sinew.clock.skew` is host time minus database time in seconds. It is positive when the host is ahead.
- Above the limit the host logs a warning (event 342), and `OutboxRelayHealthCheck` is degraded where the relay runs. The relay keeps sending: stopping it would turn a possible duplicate into a certain delay.
- The limit is `MaxClockSkew`, by default a twelfth of `LeaseTtl` (2.5 seconds). Two hosts that are each within it of the database are within a sixth of each other, which is the limit above.
- The measurement can be wrong by half the round trip. The host takes the fastest of three and warns only when the skew is over the limit even with that error.

Set `ClockProbeInterval` to zero to turn it off. The PostgreSQL and Entity Framework Core stores can tell the time, through the optional `IStoreClock`. The in-memory store has no other clock to compare with and reports nothing.

## What is not covered

- **No real Azure outage or database failover.** A Storage Queues outage is a TCP proxy that closes every connection between the Azure SDK and Azurite, so the SDK, the transport, the relay and the consumer are real and the network is cut. A Service Bus outage is a switch on the fake namespace, which fails operations the way an unreachable service does but is not the real SDK's network stack. A real outage on Azure Service Bus, a real storage account or a database that fails over has not been tested. PostgreSQL failure is simulated by terminating one connection, not by stopping the server.
- **Soak and chaos.** Each test injects one fault once. Release gate 6 (24 hours with injected faults) is separate and not part of this page.
- **Skew is reported, not guarded.** A host with a wrong clock logs a warning and keeps working. A relay clock far ahead of `LeaseTtl` can send a row twice (handled once by the inbox). See [Clock skew tolerance](#clock-skew-tolerance) for the limit to keep.
- **A crash while the relay parks a damaged row** is tested with a store that throws before or after the move, not by killing the process or the database.
- **Handler exception text is not redacted.** See above.
- **Side effects outside the handler's transaction.** Sinew cannot make an HTTP call or a second database effectively once. It tells the handler the idempotency key.
- **Health check exceptions.** The Sinew checks do not attach an exception to their result and put no exception text in the description or data; the store check logs the exception instead (event 350), and `HealthCheckTests` checks the result for a planted secret. A check you write, or the framework wrapping a check that throws, can still attach one. The logged exception is not redacted.
- **Other stores and transports.** The failure tests that need a real database run against PostgreSQL. Other stores are covered only by the shared store conformance suite, not by the per-failure tests above.

## Related

- [Outbox and relay](/guide/messaging/outbox-and-relay), [consumer lifecycle](/guide/messaging/consumer-lifecycle), [quarantine](/guide/durability/quarantine)
- [Observability](/guide/observability), [metrics reference](/reference/metrics)
