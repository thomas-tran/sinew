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
    /// <summary>The consumer name. A message is handled once per name, so two services (or two handlers of one event) use different names.</summary>
    public required string Name { get; set; }

    /// <summary>How duplicates are detected. Defaults to <see cref="DedupeStrategies.Inbox"/>.</summary>
    public IDedupeStrategy Dedupe { get; set; } = DedupeStrategies.Inbox;

    /// <summary>How a received message is mapped to an envelope and payload. Defaults to <see cref="CloudEventsWireProfile"/>.</summary>
    public IWireProfile WireProfile { get; set; } = CloudEventsWireProfile.Instance;

    /// <summary>The delivery count at which a failing message is rejected as <see cref="RejectReason.RetriesExhausted"/>.</summary>
    public int MaxDeliveryAttempts { get; set; } = 5;

    /// <summary>The redelivery delay after the first failure. Doubles with each delivery.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest redelivery delay.</summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>What a handler sees: the message envelope, the transaction its effects commit in, and a way to stage follow-up messages.</summary>
public sealed class ConsumeContext
{
    private readonly MessageStager _stager;

    internal ConsumeContext(MessageStager stager, IStoreTransaction transaction, EnvelopeHeader header, string consumer, int deliveryCount)
    {
        _stager = stager;
        Transaction = transaction;
        Header = header;
        DeliveryCount = deliveryCount;
        IdempotencyKey = consumer + ":" + header.Id;
    }

    /// <summary>The transaction. Write business data through it so it commits with the dedupe record and staged messages.</summary>
    public IStoreTransaction Transaction { get; }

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
    public ValueTask<string> StageAsync<T>(T message, StageOptions? options = null, CancellationToken ct = default)
        where T : notnull
    {
        var effective = (options ?? new StageOptions()) with
        {
            CausationId = options?.CausationId ?? Header.Id,
            CorrelationId = options?.CorrelationId ?? Header.CorrelationId,
            InheritedBusinessKey = Header.BusinessKey,
            Tenant = options?.Tenant ?? Header.Tenant,
            OriginSubject = options?.OriginSubject ?? Header.OriginSubject,
        };
        return _stager.StageAsync(Transaction, message, effective, ct);
    }
}

/// <summary>
/// Handles delivered messages: validates the envelope, decodes against the allowlist, deduplicates, runs the handler in one store
/// transaction with the dedupe record and any staged messages, and tells the transport how to settle. Register as the
/// <see cref="IMessageSink"/> of a subscription.
/// </summary>
public sealed class MessageConsumer : IMessageSink
{
    private readonly IMessageStore _store;
    private readonly MessageSerializer _serializer;
    private readonly MessageStager _stager;
    private readonly TimeProvider _time;
    private readonly MessageConsumerOptions _options;
    private readonly MessagingTelemetry _telemetry;
    private readonly ILogger? _logger;
    private readonly Dictionary<Type, Func<object, ConsumeContext, CancellationToken, ValueTask>> _handlers = [];

    /// <summary>Creates a consumer.</summary>
    /// <param name="store">The message store.</param>
    /// <param name="serializer">Decodes messages.</param>
    /// <param name="stager">Stages messages the handlers send.</param>
    /// <param name="time">The clock.</param>
    /// <param name="options">Settings.</param>
    /// <param name="meterFactory">Creates the <c>Sinew</c> meter. Optional.</param>
    /// <param name="logger">Receives warnings about refused and failed messages. Optional.</param>
    public MessageConsumer(IMessageStore store, MessageSerializer serializer, MessageStager stager, TimeProvider time, MessageConsumerOptions options, IMeterFactory? meterFactory = null, ILogger<MessageConsumer>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentNullException.ThrowIfNull(stager);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.Name);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxDeliveryAttempts, 1, nameof(options));
        _store = store;
        _serializer = serializer;
        _stager = stager;
        _time = time;
        _options = options;
        _logger = logger;
        _telemetry = new MessagingTelemetry(meterFactory);
    }

    /// <summary>Registers the handler of a message type. Register every handler before the receiver starts.</summary>
    /// <typeparam name="T">The message type; it must be registered in the contract registry.</typeparam>
    /// <param name="handler">The handler. An exception rolls back everything it wrote and the message is redelivered.</param>
    /// <returns>This consumer.</returns>
    /// <exception cref="InvalidOperationException">A handler for the type is already registered.</exception>
    public MessageConsumer Handle<T>(Func<T, ConsumeContext, CancellationToken, ValueTask> handler)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Handle(typeof(T), (message, context, ct) => handler((T)message, context, ct));
    }

    // The consumer host knows the CLR type from the contract registry, not as a type argument, so it registers the handler boxed.
    internal MessageConsumer Handle(Type messageType, Func<object, ConsumeContext, CancellationToken, ValueTask> handler)
    {
        if (!_handlers.TryAdd(messageType, handler))
        {
            throw new InvalidOperationException($"{messageType.FullName} already has a handler in consumer '{_options.Name}'.");
        }

        return this;
    }

    /// <inheritdoc />
    public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        var started = _time.GetTimestamp();
        if (!_options.WireProfile.TryRead(envelope, out var received, out var error))
        {
            return Refuse(RejectReason.InvalidEnvelope, error, started, null);
        }

        var header = received.Header;

        // The span starts before any check that can refuse, so a refused message is visible in the trace too.
        using var activity = MessagingActivities.StartProcess(_options.Name, envelope.Headers, header, envelope.DeliveryCount);
        var decoded = await _serializer.DeserializeAsync(header, received.Payload, ct).ConfigureAwait(false);
        if (!decoded.IsSuccess)
        {
            return Refuse(decoded.Reason, decoded.Detail ?? decoded.Reason, started, activity);
        }

        var message = decoded.Message;
        if (!_handlers.TryGetValue(message.GetType(), out var handler))
        {
            return Refuse(RejectReason.NoHandler, $"Consumer '{_options.Name}' has no handler for {message.GetType().Name}.", started, activity);
        }

        try
        {
            return await HandleAsync(envelope, header, message, handler, started, activity, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The receiver is stopping. Nothing was committed, so the broker redelivers the message.
            activity?.SetTag("sinew.outcome", "cancelled");
            throw;
        }
        catch (RejectMessageException ex)
        {
            return Refuse(ex.Reason, ex.Message, started, activity);
        }
#pragma warning disable CA1031 // Any handler or store failure is retried; the exception is logged, never swallowed silently.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            activity?.AddException(ex);
            return Failed(envelope, header, ex, started, activity);
        }
    }

    private async ValueTask<SettlementDecision> HandleAsync(
        IncomingEnvelope envelope, EnvelopeHeader header, object message, Func<object, ConsumeContext, CancellationToken, ValueTask> handler, long started, Activity? activity, CancellationToken ct)
    {
        var transaction = await _store.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var _ = transaction.ConfigureAwait(false);
        var hash = PayloadHash.Compute(envelope.Payload.Span);
        switch (await _options.Dedupe.BeginAsync(transaction, _options.Name, header, hash, ct).ConfigureAwait(false))
        {
            case DedupeDecision.Duplicate:
                _telemetry.Duplicate("consumer", _options.Name);
                Conclude("duplicate", started, activity);
                return SettlementDecision.Complete;
            case DedupeDecision.IdConflict:
                return Refuse(RejectReason.IdConflict, $"Message {header.Id} was seen before with a different payload.", started, activity);
        }

        var context = new ConsumeContext(_stager, transaction, header, _options.Name, envelope.DeliveryCount);
        await handler(message, context, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        Conclude("success", started, activity);
        return SettlementDecision.Complete;
    }

    // One place records the outcome on the counter, the duration histogram and the span, so the three cannot disagree.
    private void Conclude(string outcome, long started, Activity? activity)
    {
        _telemetry.ConsumerHandled(_options.Name, outcome);
        _telemetry.ConsumerDuration(_options.Name, outcome, _time.GetElapsedTime(started).TotalSeconds);
        activity?.SetTag("sinew.outcome", outcome);
    }

    private SettlementDecision Failed(IncomingEnvelope envelope, EnvelopeHeader header, Exception ex, long started, Activity? activity)
    {
        if (_logger is not null)
        {
            ConsumerLog.HandlerFailed(_logger, ex, _options.Name, header.Id, envelope.DeliveryCount);
        }

        if (envelope.DeliveryCount >= _options.MaxDeliveryAttempts)
        {
            return Refuse(RejectReason.RetriesExhausted, $"The handler failed on {envelope.DeliveryCount} deliveries.", started, activity);
        }

        Conclude("retry", started, activity);
        return SettlementDecision.RetryLater(RetryDelay(envelope.DeliveryCount));
    }

    private TimeSpan RetryDelay(int deliveryCount)
    {
        var exponent = Math.Clamp(deliveryCount - 1, 0, 30);
        var ticks = Math.Min(_options.RetryBaseDelay.Ticks * (double)(1L << exponent), _options.RetryMaxDelay.Ticks);
        return TimeSpan.FromTicks((long)ticks);
    }

    private SettlementDecision Refuse(string reason, string detail, long started, Activity? activity)
    {
        Conclude("rejected", started, activity);
        if (_logger is not null)
        {
            ConsumerLog.Rejected(_logger, _options.Name, reason, detail);
        }

        return SettlementDecision.Reject(reason);
    }
}
