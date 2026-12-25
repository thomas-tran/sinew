using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

/// <summary>What a <see cref="IDedupeStrategy"/> decided about a delivery.</summary>
public enum DedupeDecision
{
    /// <summary>Run the handler. Anything the strategy wrote joins the handler's transaction.</summary>
    Proceed,

    /// <summary>The message was handled before: skip the handler and acknowledge.</summary>
    Duplicate,

    /// <summary>The ID was used before for a different payload: refuse the message.</summary>
    IdConflict,
}

/// <summary>Decides, inside the handler's transaction, whether a delivery is new. Pluggable per ADR-003.</summary>
public interface IDedupeStrategy
{
    /// <summary>Called once per delivery before the handler, in the transaction that commits the handler's effects.</summary>
    /// <param name="transaction">The handler's transaction.</param>
    /// <param name="consumer">The consumer name; a message is handled once per consumer.</param>
    /// <param name="header">The validated envelope.</param>
    /// <param name="payloadHash">The hash of the received payload bytes.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The decision.</returns>
    ValueTask<DedupeDecision> BeginAsync(IStoreTransaction transaction, string consumer, EnvelopeHeader header, byte[] payloadHash, CancellationToken ct);
}

/// <summary>The built-in dedupe strategies.</summary>
public static class DedupeStrategies
{
    /// <summary>
    /// Records the message ID in the inbox in the handler's transaction, so the record and the handler's effects commit together.
    /// A concurrent duplicate waits for the first attempt to finish. A message whose ID was seen with a different payload is refused
    /// as <see cref="RejectReason.IdConflict"/>; <see cref="InboxAcceptingChangedPayload"/> is the alternative. The default.
    /// </summary>
    public static IDedupeStrategy Inbox { get; } = new InboxDedupe();

    /// <summary>
    /// Keeps no record: every delivery runs the handler. Use only when the handler is idempotent on its own, for example a
    /// keyed upsert; <see cref="ConsumeContext.IdempotencyKey"/> is stable across redeliveries for that purpose.
    /// </summary>
    public static IDedupeStrategy HandlerIsIdempotent { get; } = new NoDedupe();

    /// <summary>
    /// Like <see cref="Inbox"/>, except that a message whose ID was seen before with a different payload is accepted: the handler runs
    /// again and the new payload replaces the stored one, so a redelivery of the new payload is then a duplicate. For a consumer whose
    /// producer legitimately sends an updated message under the same business-derived ID. The handler must be able to apply an update
    /// of a message it already handled. It gives up the protection against a producer that reuses an ID by mistake.
    /// </summary>
    public static IDedupeStrategy InboxAcceptingChangedPayload { get; } = new InboxDedupe(replaceOnConflict: true);

    private sealed class InboxDedupe(bool replaceOnConflict = false) : IDedupeStrategy
    {
        public async ValueTask<DedupeDecision> BeginAsync(IStoreTransaction transaction, string consumer, EnvelopeHeader header, byte[] payloadHash, CancellationToken ct)
        {
            var outcome = await transaction.RecordInboxAsync(new InboxEntry(header.Tenant, consumer, header.Id, payloadHash, replaceOnConflict), ct).ConfigureAwait(false);
            return outcome switch
            {
                InboxOutcome.Recorded or InboxOutcome.Replaced => DedupeDecision.Proceed,
                InboxOutcome.Duplicate => DedupeDecision.Duplicate,
                _ => DedupeDecision.IdConflict,
            };
        }
    }

    private sealed class NoDedupe : IDedupeStrategy
    {
        public ValueTask<DedupeDecision> BeginAsync(IStoreTransaction transaction, string consumer, EnvelopeHeader header, byte[] payloadHash, CancellationToken ct) =>
            new(DedupeDecision.Proceed);
    }
}

/// <summary>Thrown by a handler to refuse the message for good: nothing is retried and the message is rejected with <see cref="Reason"/>.</summary>
public sealed class RejectMessageException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="reason">A reason code, for example <see cref="RejectReason.NoHandler"/> or a handler-specific code.</param>
    /// <param name="message">What was wrong, without payload content.</param>
    public RejectMessageException(string reason, string message)
        : base(message)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);
        Reason = reason;
    }

    /// <summary>The reason code.</summary>
    public string Reason { get; }
}

/// <summary>Settings for <see cref="MessageConsumer"/>.</summary>
public sealed class MessageConsumerOptions
{
    // Set from TraceContextOptions.PropagateBaggage by the host; a consumer built by hand does not restore baggage.
    internal bool PropagateBaggage { get; set; }

    // Told the outcome of every delivery of the consumer host's receivers. Null when the subscription has no circuit breaker.
    internal CircuitBreaker? Breaker { get; set; }

    internal ClaimCheck? ClaimCheck { get; set; }

    /// <summary>The consumer name. A message is handled once per name, so two services (or two handlers of one event) use different names.</summary>
    public required string Name { get; set; }

    /// <summary>
    /// Whether the consumer uses the message store: a transaction per delivery that holds the inbox record, the handler's writes and the
    /// messages it stages. Default <see langword="true"/>. Set <see langword="false"/> for a consumer with no database (a processor that
    /// only calls other services): it opens no transaction, <see cref="Dedupe"/> must be left at its default or set to
    /// <see cref="DedupeStrategies.HandlerIsIdempotent"/> and means exactly that (a redelivered message runs the handler again), the
    /// context's <see cref="ConsumeContext.Transaction"/> and <see cref="ConsumeContext.StageAsync"/> fail with an explanatory error,
    /// and no quarantine record can be written. The store argument of the constructor may then be <see langword="null"/>.
    /// </summary>
    public bool UseMessageStore { get; set; } = true;

    /// <summary>How duplicates are detected. Defaults to <see cref="DedupeStrategies.Inbox"/>.</summary>
    public IDedupeStrategy Dedupe { get; set; } = DedupeStrategies.Inbox;

    /// <summary>How a received message is mapped to an envelope and payload. Defaults to <see cref="CloudEventsWireProfile"/>.</summary>
    public IWireProfile WireProfile { get; set; } = CloudEventsWireProfile.Instance;

    /// <summary>
    /// Decides what happens to a delivery whose handler or <see cref="OnSucceeded"/> hook threw. When <see langword="null"/> the
    /// consumer retries with <see cref="FailurePolicies.ExponentialRetry"/> and the three settings below. When set, those settings are ignored.
    /// </summary>
    public IFailurePolicy? FailurePolicy { get; set; }

    /// <summary>The delivery count at which a failing message is rejected as <see cref="RejectReason.RetriesExhausted"/>. Used only when <see cref="FailurePolicy"/> is <see langword="null"/>.</summary>
    public int MaxDeliveryAttempts { get; set; } = 5;

    /// <summary>The redelivery delay after the first failure. Doubles with each delivery. Not negative. Used only when <see cref="FailurePolicy"/> is <see langword="null"/>.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest redelivery delay. Not negative. Used only when <see cref="FailurePolicy"/> is <see langword="null"/>.</summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Runs after the handler succeeded and its transaction committed, and before the message is settled. If it throws, the message is
    /// not completed: the <see cref="FailurePolicy"/> decides what happens, and <see cref="OnFailed"/> runs. On a redelivery the inbox
    /// reports as a duplicate it runs again with <see cref="ConsumerSucceededContext.IsDuplicate"/> set, so it is at least once and
    /// must be idempotent. The consumer renews the message lease while it runs, every <see cref="HookLeaseRenewInterval"/>.
    /// </summary>
    public Func<ConsumerSucceededContext, CancellationToken, ValueTask>? OnSucceeded { get; set; }

    /// <summary>
    /// Runs when a delivery is about to be abandoned or rejected, after the <see cref="FailurePolicy"/> decided and before the
    /// transport settles the message. It cannot change the decision. If it throws, the exception is logged and counted and the
    /// decision stands. The consumer renews the message lease while it runs.
    /// </summary>
    public Func<ConsumerFailedContext, CancellationToken, ValueTask>? OnFailed { get; set; }

    /// <summary>
    /// Writes every message the consumer rejects to the store's quarantine before the transport settles it, so a poison message is kept
    /// for an operator to replay (<see cref="QuarantineService"/>) instead of being lost when the broker deletes or dead-letters it.
    /// The record is written in its own transaction after <see cref="OnFailed"/> and after the handler's work rolled back. If the write
    /// fails the exception goes to the receiver and the message is not rejected, so it is redelivered rather than lost. Default
    /// <see langword="false"/>. Needs a store whose transactions implement <see cref="IQuarantineTransaction"/> and
    /// <see cref="UseMessageStore"/> <see langword="true"/>. Messages that are retried are not quarantined.
    /// </summary>
    public bool QuarantineRejected { get; set; }

    /// <summary>
    /// What a batch does when its handler throws. <see langword="true"/> (the default) rolls the batch back and runs each message
    /// alone, so the message that fails is the only one that is retried or rejected. <see langword="false"/> gives every message of
    /// the batch the same failure. See <see cref="MessageConsumer.OnBatchAsync"/>.
    /// </summary>
    public bool IsolateBatchFailures { get; set; } = true;

    /// <summary>
    /// How often the consumer asks the transport to extend the message lease while a hook runs, starting with one request when the hook
    /// starts. Set it well below the broker's lock duration. A transport that cannot renew ignores the request, and one that has a
    /// ceiling (Azure Storage Queues: <c>MaxLeaseRenewal</c>) stops extending at it: a hook that outlives the ceiling loses the message to
    /// another receiver and runs again there. Default 10 seconds.
    /// </summary>
    public TimeSpan HookLeaseRenewInterval { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>What a handler sees: the message envelope, the transaction its effects commit in, and a way to stage follow-up messages.</summary>
public sealed class ConsumeContext
{
    private readonly MessageStager _stager;
    private readonly IStoreTransaction? _transaction;
    private readonly string _consumer;

    internal ConsumeContext(MessageStager stager, IStoreTransaction? transaction, EnvelopeHeader header, string consumer, int deliveryCount)
    {
        _stager = stager;
        _transaction = transaction;
        _consumer = consumer;
        Header = header;
        DeliveryCount = deliveryCount;
        IdempotencyKey = consumer + ":" + header.Id;
    }

    /// <summary>The transaction. Write business data through it so it commits with the dedupe record and staged messages.</summary>
    /// <exception cref="InvalidOperationException">The consumer is store-less (<see cref="MessageConsumerOptions.UseMessageStore"/> is <see langword="false"/>) and has no transaction.</exception>
    public IStoreTransaction Transaction => _transaction ?? throw new InvalidOperationException(
        $"Consumer '{_consumer}' is store-less (UseMessageStore is false): it opens no store transaction, so there is none to write through. Keep this handler's effects outside Sinew's store, or set UseMessageStore to true for this consumer.");

    /// <summary>Whether <see cref="Transaction"/> is available: <see langword="false"/> for a store-less consumer.</summary>
    public bool HasTransaction => _transaction is not null;

    /// <summary>The validated envelope of the message being handled.</summary>
    public EnvelopeHeader Header { get; }

    /// <summary>How many times the broker delivered this message, starting at 1.</summary>
    public int DeliveryCount { get; }

    /// <summary>The business key of the message being handled, or <see langword="null"/>. Messages this handler stages inherit it.</summary>
    public BusinessKey? BusinessKey => Header.BusinessKey;

    /// <summary>A key that is the same on every delivery of this message to this consumer. Use it for external idempotency (an upsert key, a payment provider key).</summary>
    public string IdempotencyKey { get; }

    /// <summary>Stages a message in this transaction. Causation is the handled message, correlation and tenant carry over unless <paramref name="options"/> sets them.</summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="message">The message.</param>
    /// <param name="options">Per-message context, or <see langword="null"/>.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The staged message ID.</returns>
    /// <exception cref="InvalidOperationException">The consumer is store-less and cannot stage.</exception>
    public ValueTask<string> StageAsync<T>(T message, StageOptions? options = null, CancellationToken ct = default)
        where T : notnull
    {
        if (_transaction is null)
        {
            throw new InvalidOperationException(
                $"Consumer '{_consumer}' is store-less (UseMessageStore is false) and cannot stage messages: staging writes an outbox row in a store transaction, and this consumer has none. Set UseMessageStore to true for this consumer, or send the message some other way.");
        }

        var effective = (options ?? new StageOptions()) with
        {
            CausationId = options?.CausationId ?? Header.Id,
            CorrelationId = options?.CorrelationId ?? Header.CorrelationId,
            InheritedBusinessKey = Header.BusinessKey,
            Tenant = options?.Tenant ?? Header.Tenant,
            OriginSubject = options?.OriginSubject ?? Header.OriginSubject,
        };
        return _stager.StageAsync(_transaction, message, effective, ct);
    }
}

/// <summary>
/// Handles delivered messages in a fixed order: validate the envelope and decode against the allowlist, deduplicate, run the handler
/// in one store transaction with the dedupe record and any staged messages, commit, run <see cref="MessageConsumerOptions.OnSucceeded"/>,
/// and return the settlement decision. The transport settles after this returns, so no user code runs after settlement. A failure at
/// the handler or the hook goes to the <see cref="IFailurePolicy"/>, and <see cref="MessageConsumerOptions.OnFailed"/> runs before the
/// message is abandoned or rejected. Register as the <see cref="IMessageSink"/> of a subscription.
/// </summary>
public sealed partial class MessageConsumer : IMessageSink
{
    private readonly IMessageStore? _store;
    private readonly MessageSerializer _serializer;
    private readonly MessageStager _stager;
    private readonly TimeProvider _time;
    private readonly MessageConsumerOptions _options;
    private readonly IFailurePolicy _policy;
    private readonly MessagingTelemetry _telemetry;
    private readonly ILogger? _logger;
    private readonly Dictionary<Type, Func<object, ConsumeContext, CancellationToken, ValueTask>> _handlers = [];

    /// <summary>Creates a consumer.</summary>
    /// <param name="store">The message store. May be <see langword="null"/> only when <see cref="MessageConsumerOptions.UseMessageStore"/> is <see langword="false"/>.</param>
    /// <param name="serializer">Decodes messages.</param>
    /// <param name="stager">Stages messages the handlers send.</param>
    /// <param name="time">The clock.</param>
    /// <param name="options">Settings.</param>
    /// <param name="meterFactory">Creates the <c>Sinew</c> meter. Optional.</param>
    /// <param name="logger">Receives warnings about refused and failed messages. Optional.</param>
    /// <exception cref="ArgumentNullException">The consumer uses the store and <paramref name="store"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The consumer is store-less and <see cref="MessageConsumerOptions.Dedupe"/> needs a store.</exception>
    public MessageConsumer(IMessageStore? store, MessageSerializer serializer, MessageStager stager, TimeProvider time, MessageConsumerOptions options, IMeterFactory? meterFactory = null, ILogger<MessageConsumer>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentNullException.ThrowIfNull(stager);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.Name);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxDeliveryAttempts, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.HookLeaseRenewInterval, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.RetryBaseDelay, TimeSpan.Zero, nameof(options.RetryBaseDelay));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.RetryMaxDelay, TimeSpan.Zero, nameof(options.RetryMaxDelay));
        if (options.UseMessageStore)
        {
            ArgumentNullException.ThrowIfNull(store);
        }
        else if (!ReferenceEquals(options.Dedupe, DedupeStrategies.Inbox) && !ReferenceEquals(options.Dedupe, DedupeStrategies.HandlerIsIdempotent))
        {
            // The inbox and any custom strategy write through the handler's transaction, which this consumer does not open. Failing here
            // keeps "no store" from quietly turning into "no duplicate protection" for a strategy that promised some.
            throw new ArgumentException(
                $"Consumer '{options.Name}' has no message store (UseMessageStore is false), so its Dedupe strategy cannot write a record. Leave Dedupe at its default or use DedupeStrategies.HandlerIsIdempotent, and make the handler idempotent.",
                nameof(options));
        }

        if (options.QuarantineRejected && !options.UseMessageStore)
        {
            throw new ArgumentException(
                $"Consumer '{options.Name}' has no message store (UseMessageStore is false), so it cannot write quarantine records. Turn QuarantineRejected off or use a message store.",
                nameof(options));
        }

        _store = options.UseMessageStore ? store : null;
        _serializer = serializer;
        _stager = stager;
        _time = time;
        _options = options;
        _policy = options.FailurePolicy
            ?? new FailurePolicies.ExponentialRetryPolicy(options.MaxDeliveryAttempts, options.RetryBaseDelay, options.RetryMaxDelay);
        _logger = logger;
        _telemetry = new MessagingTelemetry(meterFactory);
    }

    /// <summary>Registers the handler of a message type. Register every handler before the receiver starts.</summary>
    /// <typeparam name="T">The message type; it must be registered in the contract registry.</typeparam>
    /// <param name="handler">The handler. An exception rolls back everything it wrote and the failure policy decides what happens to the message.</param>
    /// <returns>This consumer.</returns>
    /// <exception cref="InvalidOperationException">A handler for the type is already registered.</exception>
    public MessageConsumer Handle<T>(Func<T, ConsumeContext, CancellationToken, ValueTask> handler)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Handle(typeof(T), (message, context, ct) => handler((T)message, context, ct));
    }

    internal bool CanStage(Type messageType) => _serializer.CanSend(messageType);

    // The consumer host knows the CLR type from the contract registry, not as a type argument, so it registers the handler boxed.
    internal MessageConsumer Handle(Type messageType, Func<object, ConsumeContext, CancellationToken, ValueTask> handler)
    {
        if (_batchHandlers.ContainsKey(messageType) || !_handlers.TryAdd(messageType, handler))
        {
            throw new InvalidOperationException($"{messageType.FullName} already has a handler in consumer '{_options.Name}'.");
        }

        return this;
    }

    /// <inheritdoc />
    public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        return await DeliverAsync(envelope, null, ct).ConfigureAwait(false);
    }

    /// <summary>Runs a quarantined message again, claiming its record in the transaction that runs the handler.</summary>
    /// <exception cref="ReplayClaimLostException">The record was no longer active when the transaction claimed it. Nothing was handled.</exception>
    internal ValueTask<SettlementDecision> ReplayAsync(IncomingEnvelope envelope, ReplayClaim claim, CancellationToken ct) =>
        DeliverAsync(envelope, claim, ct);

    private async ValueTask<SettlementDecision> DeliverAsync(IncomingEnvelope envelope, ReplayClaim? claim, CancellationToken ct)
    {
        _telemetry.ConsumerInFlight(_options.Name, 1);
        try
        {
            return await HandleDeliveryAsync(envelope, claim, ct).ConfigureAwait(false);
        }
        finally
        {
            _telemetry.ConsumerInFlight(_options.Name, -1);
        }
    }

    private async ValueTask<SettlementDecision> HandleDeliveryAsync(IncomingEnvelope envelope, ReplayClaim? claim, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        if (ClaimCheck.IsReferenced(envelope))
        {
            (envelope, var settled) = await RestorePayloadAsync(envelope, started, ct).ConfigureAwait(false);
            if (settled is { } decision)
            {
                return decision;
            }
        }

        if (!_options.WireProfile.TryReadChecked(envelope, out var received, out var error))
        {
            return await RefuseAsync(envelope, null, ConsumerStage.Validation, RejectReason.InvalidEnvelope, error, null, started, null, ct).ConfigureAwait(false);
        }

        var header = received.Header;

        // An envelope that cannot be read has no header to trace; every later refusal is inside the span.
        using var activity = MessagingActivities.StartProcess(_options.Name, envelope.Headers, header, envelope.DeliveryCount, _options.PropagateBaggage);
        var decoded = await _serializer.DeserializeAsync(header, received.Payload, ct).ConfigureAwait(false);
        if (!decoded.IsSuccess)
        {
            return await RefuseAsync(envelope, header, ConsumerStage.Validation, decoded.Reason, decoded.Detail ?? decoded.Reason, null, started, activity, ct).ConfigureAwait(false);
        }

        var message = decoded.Message;
        if (!_handlers.TryGetValue(message.GetType(), out var handler))
        {
            if (_batchHandlers.TryGetValue(message.GetType(), out var batchHandler))
            {
                return await RunAsBatchOfOneAsync(envelope, header, message, batchHandler, claim, started, activity, ct).ConfigureAwait(false);
            }

            return await RefuseAsync(envelope, header, ConsumerStage.Validation, RejectReason.NoHandler, $"Consumer '{_options.Name}' has no handler for {message.GetType().Name}.", null, started, activity, ct).ConfigureAwait(false);
        }

        var stage = ConsumerStage.Handler;
        try
        {
            var outcome = await RunHandlerAsync(envelope, header, message, handler, claim, ct).ConfigureAwait(false);
            if (outcome == HandlerOutcome.IdConflict)
            {
                return await RefuseAsync(envelope, header, ConsumerStage.Validation, RejectReason.IdConflict, $"Message {header.Id} was seen before with a different payload.", null, started, activity, ct).ConfigureAwait(false);
            }

            var duplicate = outcome == HandlerOutcome.Duplicate;
            if (duplicate)
            {
                _telemetry.Duplicate("consumer", _options.Name);
            }

            if (_options.OnSucceeded is { } hook)
            {
                stage = ConsumerStage.OnSucceeded;
                await RunSucceededHookAsync(hook, envelope, header, duplicate, ct).ConfigureAwait(false);
            }

            Conclude(duplicate ? "duplicate" : "success", started, activity);
            return SettlementDecision.Complete;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The receiver is stopping. Nothing was committed, so the broker redelivers the message.
            activity?.SetTag("sinew.outcome", "cancelled");
            throw;
        }
        catch (ReplayClaimLostException)
        {
            activity?.SetTag("sinew.outcome", "not-active");
            throw;
        }
        catch (RejectMessageException ex)
        {
            return await RefuseAsync(envelope, header, stage, ex.Reason, ex.Message, ex, started, activity, ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Any handler, hook or store failure goes to the failure policy; the exception is logged, never swallowed silently.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            activity?.AddException(ex);
            return await FailAsync(envelope, header, stage, ex, started, activity, ct).ConfigureAwait(false);
        }
    }

    // Before the wire profile reads the message, because a profile may read the payload too.
    private async ValueTask<(IncomingEnvelope Envelope, SettlementDecision? Settled)> RestorePayloadAsync(IncomingEnvelope envelope, long started, CancellationToken ct)
    {
        RestoredEnvelope restored;
        try
        {
            restored = await ClaimCheck.RestoreAsync(_options.ClaimCheck, envelope, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A store that cannot answer goes to the failure policy, like any failure of a delivery.
        catch (Exception ex) when (HeaderOf(envelope) is not null)
#pragma warning restore CA1031
        {
            return (envelope, await FailAsync(envelope, HeaderOf(envelope)!, ConsumerStage.Validation, ex, started, null, ct).ConfigureAwait(false));
        }

        return restored.Envelope is { } whole
            ? (whole, null)
            : (envelope, await RefuseAsync(envelope, HeaderOf(envelope), ConsumerStage.Validation, restored.Reason!, restored.Detail!, null, started, null, ct).ConfigureAwait(false));
    }

    // Null for a profile that keeps the envelope in the payload. The failure then goes to the receiver, which has the broker redeliver.
    private EnvelopeHeader? HeaderOf(IncomingEnvelope envelope) =>
        _options.WireProfile.TryReadChecked(envelope, out var received, out _) ? received.Header : null;

    private enum HandlerOutcome
    {
        Handled,
        Duplicate,
        IdConflict,
    }

    // The transaction ends before this returns, so the hook never runs with a database transaction open.
    private async ValueTask<HandlerOutcome> RunHandlerAsync(
        IncomingEnvelope envelope, EnvelopeHeader header, object message, Func<object, ConsumeContext, CancellationToken, ValueTask> handler, ReplayClaim? claim, CancellationToken ct)
    {
        if (_store is null)
        {
            // Store-less: no transaction and no dedupe record. The handler runs on every delivery.
            await handler(message, new ConsumeContext(_stager, null, header, _options.Name, envelope.DeliveryCount), ct).ConfigureAwait(false);
            return HandlerOutcome.Handled;
        }

        var transaction = await _store.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var _ = transaction.ConfigureAwait(false);
        if (claim is not null)
        {
            await claim.TakeAsync(transaction, ct).ConfigureAwait(false);
        }

        var hash = PayloadHash.Compute(envelope.Payload.Span);
        switch (await _options.Dedupe.BeginAsync(transaction, _options.Name, header, hash, ct).ConfigureAwait(false))
        {
            case DedupeDecision.Duplicate:
                // An earlier replay or delivery handled it; the claim is the only write, and committing it resolves the record.
                await CommitClaimOnlyAsync(transaction, claim, ct).ConfigureAwait(false);
                return HandlerOutcome.Duplicate;
            case DedupeDecision.IdConflict:
                return HandlerOutcome.IdConflict;
        }

        var context = new ConsumeContext(_stager, transaction, header, _options.Name, envelope.DeliveryCount);
        await handler(message, context, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        claim?.Committed();
        return HandlerOutcome.Handled;
    }

    private static async ValueTask CommitClaimOnlyAsync(IStoreTransaction transaction, ReplayClaim? claim, CancellationToken ct)
    {
        if (claim is null)
        {
            return;
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        claim.Committed();
    }

    private async ValueTask RunSucceededHookAsync(
        Func<ConsumerSucceededContext, CancellationToken, ValueTask> hook, IncomingEnvelope envelope, EnvelopeHeader header, bool duplicate, CancellationToken ct)
    {
        var renewal = LeaseRenewal.Start(envelope.Received, _time, _options.HookLeaseRenewInterval, _logger, _options.Name);
        await using (renewal.ConfigureAwait(false))
        {
            try
            {
                await hook(new ConsumerSucceededContext(_options.Name, header, envelope.DeliveryCount, duplicate), ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                _telemetry.HookFailed("on-succeeded");
                throw;
            }
        }
    }

    // A failing OnFailed hook must not change what happens to the message: the failure it reports is already decided.
    private async ValueTask RunFailedHookAsync(IncomingEnvelope envelope, EnvelopeHeader? header, ConsumerStage stage, Exception? exception, SettlementDecision decision, CancellationToken ct)
    {
        if (_options.OnFailed is not { } hook)
        {
            return;
        }

        var renewal = LeaseRenewal.Start(envelope.Received, _time, _options.HookLeaseRenewInterval, _logger, _options.Name);
        await using (renewal.ConfigureAwait(false))
        {
            try
            {
                await hook(new ConsumerFailedContext(_options.Name, header, envelope.DeliveryCount, stage, exception, decision), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // The hook's failure is logged and counted; the consumer's decision stands.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _telemetry.HookFailed("on-failed");
                if (_logger is not null)
                {
                    ConsumerLog.FailedHookThrew(_logger, ex, _options.Name);
                }
            }
        }
    }

    // One place records the outcome on the counter, the duration histogram and the span, so the three cannot disagree.
    private void Conclude(string outcome, long started, Activity? activity)
    {
        if (outcome == "success")
        {
            _options.Breaker?.RecordSuccess();
        }

        _telemetry.ConsumerHandled(_options.Name, outcome);
        _telemetry.ConsumerDuration(_options.Name, outcome, _time.GetElapsedTime(started).TotalSeconds);
        activity?.SetTag("sinew.outcome", outcome);
    }

    private async ValueTask<SettlementDecision> FailAsync(
        IncomingEnvelope envelope, EnvelopeHeader header, ConsumerStage stage, Exception ex, long started, Activity? activity, CancellationToken ct)
    {
        if (_logger is not null)
        {
            ConsumerLog.HandlerFailed(_logger, ex, _options.Name, stage.ToString(), header.Id, envelope.DeliveryCount);
        }

        _options.Breaker?.RecordFailure(ex);
        var chosen = await _policy.DecideAsync(new FailureContext(_options.Name, header, envelope.DeliveryCount, stage, ex), ct).ConfigureAwait(false);

        // Only the type of the exception travels to the broker: its message can quote payload content.
        var properties = ExceptionProperties(ex);
        SettlementDecision decision;
        if (chosen.Action == FailureAction.Reject)
        {
            Conclude("rejected", started, activity);
            decision = SettlementDecision.Reject(chosen.Reason ?? "Rejected", chosen.Description, properties);
            if (_logger is not null)
            {
                ConsumerLog.Rejected(_logger, _options.Name, decision.Reason!, chosen.Description ?? string.Empty);
            }
        }
        else
        {
            Conclude("retry", started, activity);
            decision = SettlementDecision.RetryLater(chosen.Delay, chosen.Description, properties);
        }

        await RunFailedHookAsync(envelope, header, stage, ex, decision, ct).ConfigureAwait(false);
        if (decision.Kind == SettlementKind.Reject)
        {
            await QuarantineAsync(envelope, header, decision, ct).ConfigureAwait(false);
        }

        return decision;
    }

    private async ValueTask<SettlementDecision> RefuseAsync(
        IncomingEnvelope envelope, EnvelopeHeader? header, ConsumerStage stage, string reason, string detail, Exception? exception, long started, Activity? activity, CancellationToken ct)
    {
        Conclude("rejected", started, activity);
        if (_logger is not null)
        {
            ConsumerLog.Rejected(_logger, _options.Name, reason, detail);
        }

        var decision = SettlementDecision.Reject(reason, detail, exception is null ? null : ExceptionProperties(exception));
        await RunFailedHookAsync(envelope, header, stage, exception, decision, ct).ConfigureAwait(false);
        await QuarantineAsync(envelope, header, decision, ct).ConfigureAwait(false);
        return decision;
    }

    // Last step before the transport settles. A failure here is not caught: a reject can delete the message, so with no record
    // written the only safe outcome is that the receiver sees an error and the broker redelivers it.
    private async ValueTask QuarantineAsync(IncomingEnvelope envelope, EnvelopeHeader? header, SettlementDecision decision, CancellationToken ct)
    {
        if (!_options.QuarantineRejected)
        {
            return;
        }

        var transaction = await _store!.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var _ = transaction.ConfigureAwait(false);
        if (transaction is not IQuarantineTransaction quarantine)
        {
            throw new InvalidOperationException(
                $"The message store of consumer '{_options.Name}' does not support quarantine (its transactions do not implement IQuarantineTransaction). Use a store that does, or set QuarantineRejected to false.");
        }

        var entry = new QuarantineEntry
        {
            QuarantineId = "q-" + Guid.CreateVersion7(_time.GetUtcNow()).ToString("N"),
            Tenant = header?.Tenant,
            Consumer = _options.Name,
            MessageId = header?.Id,
            Reason = decision.Reason ?? "Rejected",
            Description = decision.Description,
            DeliveryCount = envelope.DeliveryCount,
            Envelope = QuarantineEnvelope.Write(envelope),

            // The receive limit is there so a sender cannot make this service hold large payloads, and a replay would refuse the payload
            // again; the description keeps its size.
            Payload = decision.Reason == RejectReason.Oversize ? ReadOnlyMemory<byte>.Empty : envelope.Payload.ToArray(),
        };
        var added = await quarantine.AddQuarantineAsync(entry, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        if (added)
        {
            _telemetry.QuarantineAdded(entry.Reason);
        }
        else if (_logger is not null)
        {
            ConsumerLog.AlreadyQuarantined(_logger, _options.Name, entry.Reason);
        }
    }

    private static Dictionary<string, string> ExceptionProperties(Exception exception) =>
        new(StringComparer.Ordinal) { ["exception.type"] = exception.GetType().FullName ?? exception.GetType().Name };

    /// <summary>
    /// Asks the transport to extend the message lease at the start of a hook and then on a timer until the hook ends. A failed request is
    /// logged and does not fail the hook: the transport's own lease handling still applies, and losing the lease is counted there.
    /// </summary>
    private sealed class LeaseRenewal : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private Task _loop = Task.CompletedTask;

        public static LeaseRenewal Start(IReceivedMessage received, TimeProvider time, TimeSpan interval, ILogger? logger, string consumer)
        {
            var renewal = new LeaseRenewal();
            renewal._loop = renewal.RunAsync(received, time, interval, logger, consumer);
            return renewal;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await _loop.ConfigureAwait(false);
            _stop.Dispose();
        }

        private async Task RunAsync(IReceivedMessage received, TimeProvider time, TimeSpan interval, ILogger? logger, string consumer)
        {
            try
            {
                await RenewAsync(received, logger, consumer).ConfigureAwait(false);
                using var timer = new PeriodicTimer(interval, time);
                while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
                {
                    await RenewAsync(received, logger, consumer).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // The hook ended.
            }
        }

        private async Task RenewAsync(IReceivedMessage received, ILogger? logger, string consumer)
        {
            try
            {
                await received.RenewLeaseAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // A failed renewal must not fail the hook; it is logged and the next tick tries again.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                if (logger is not null)
                {
                    ConsumerLog.LeaseRenewalFailed(logger, ex, consumer);
                }
            }
        }
    }
}
