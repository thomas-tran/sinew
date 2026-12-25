using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>Settings shared by every saga in a <see cref="SagaHost"/>.</summary>
public sealed class SagaOptions
{
    /// <summary>How often a handler is re-run inline after an optimistic-concurrency conflict, before the message is retried through the broker. Not negative; 0 retries through the broker at once.</summary>
    public int ConflictRetries { get; set; } = 3;

    /// <summary>How long a non-starter message that finds no instance is retried, measured from the message time, before the not-found handler runs. Not negative.</summary>
    public TimeSpan NotFoundRetryWindow { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How many recent message IDs each instance remembers to drop duplicates. At least 1.</summary>
    public int RecentMessageIds { get; set; } = 32;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ConflictRetries, 0, nameof(ConflictRetries));
        ArgumentOutOfRangeException.ThrowIfLessThan(NotFoundRetryWindow, TimeSpan.Zero, nameof(NotFoundRetryWindow));
        ArgumentOutOfRangeException.ThrowIfLessThan(RecentMessageIds, 1, nameof(RecentMessageIds));
    }
}

/// <summary>Thrown inside a handler when a non-starter message found no saga instance yet; the consumer retries it with backoff.</summary>
public sealed class SagaNotFoundException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="key">The instance that was looked up.</param>
    public SagaNotFoundException(SagaKey key)
        : base($"Saga {key.SagaType} (correlation ID of {key.CorrelationId.Length} characters) has no instance yet.")
    {
        Key = key;
    }

    /// <summary>The instance that was looked up.</summary>
    public SagaKey Key { get; }
}

/// <summary>Everything a saga needs at run time. Created by <see cref="SagaHost"/>.</summary>
internal sealed class SagaRuntime(TimeProvider time, SagaOptions options, MessagingTelemetry telemetry)
{
    public TimeProvider Time { get; } = time;

    public SagaOptions Options { get; } = options;

    public MessagingTelemetry Telemetry { get; } = telemetry;
}

internal interface ISagaDefinition
{
    string Name { get; }

    TimeSpan? Timeout { get; }

    ValueTask HandleTimeoutAsync(SagaRuntime runtime, SagaTimeout timeout, ConsumeContext context, CancellationToken ct);

    void Register(MessageConsumer consumer, SagaHost host);
}

/// <summary>
/// Describes one saga: its name, state codec, correlation and the messages it handles. Everything is explicit, so no reflection or
/// scanning is involved and the definition is trimmable.
/// </summary>
/// <typeparam name="TSaga">The saga class.</typeparam>
/// <typeparam name="TState">The state type.</typeparam>
public sealed class SagaDefinition<TSaga, TState> : ISagaDefinition
    where TSaga : Saga<TState>
    where TState : SagaState, new()
{
    private readonly Func<TSaga> _factory;
    private readonly JsonTypeInfo<TState> _stateInfo;
    private readonly List<Action<MessageConsumer, SagaHost>> _registrations = [];
    private readonly Dictionary<Type, Action<object, SagaNotFoundContext>> _notFound = [];
    private Action<TSaga>? _onTimeout;
    private TimeSpan? _timeout;
    private TimeSpan _retention = TimeSpan.FromDays(7);

    /// <summary>Creates a definition.</summary>
    /// <param name="name">The saga name; part of the storage key and of metric tags. Never rename it once instances exist.</param>
    /// <param name="factory">Creates a saga object per message. The object is stateless; the state is attached by the runtime.</param>
    /// <param name="stateInfo">The source-generated JSON type info of the state.</param>
    public SagaDefinition(string name, Func<TSaga> factory, JsonTypeInfo<TState> stateInfo)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(stateInfo);
        Name = name;
        _factory = factory;
        _stateInfo = stateInfo;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <summary>How long after starting the saga's timeout fires. Needs <see cref="SagaContracts.AddSagaTimeouts"/>. <see langword="null"/> means no timeout; otherwise longer than zero.</summary>
    public TimeSpan? Timeout
    {
        get => _timeout;
        set
        {
            if (value is { } timeout)
            {
                ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero, nameof(Timeout));
            }

            _timeout = value;
        }
    }

    /// <summary>How long a completed instance stays as a tombstone so late messages are handled. Longer than zero. Keep it at least as long as the consumer's dedupe retention.</summary>
    public TimeSpan Retention
    {
        get => _retention;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero, nameof(Retention));
            _retention = value;
        }
    }

    /// <summary>Declares a message that starts an instance when none exists, and handles it on existing ones.</summary>
    /// <typeparam name="TMessage">The message type.</typeparam>
    /// <param name="correlate">Returns the correlation value, as a string.</param>
    /// <param name="handle">The handler. Synchronous and free of I/O.</param>
    /// <returns>This definition.</returns>
    public SagaDefinition<TSaga, TState> StartedBy<TMessage>(Func<TMessage, string> correlate, Action<TSaga, TMessage> handle)
        where TMessage : notnull =>
        Add(correlate, handle, canStart: true);

    /// <summary>Declares a message the saga handles on existing instances.</summary>
    /// <typeparam name="TMessage">The message type.</typeparam>
    /// <param name="correlate">Returns the correlation value, as a string.</param>
    /// <param name="handle">The handler. Synchronous and free of I/O.</param>
    /// <returns>This definition.</returns>
    public SagaDefinition<TSaga, TState> Handles<TMessage>(Func<TMessage, string> correlate, Action<TSaga, TMessage> handle)
        where TMessage : notnull =>
        Add(correlate, handle, canStart: false);

    /// <summary>Declares what happens when the saga's timeout fires.</summary>
    /// <param name="handle">The handler.</param>
    /// <returns>This definition.</returns>
    public SagaDefinition<TSaga, TState> OnTimeout(Action<TSaga> handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        _onTimeout = handle;
        return this;
    }

    /// <summary>
    /// Declares what happens to a message of this type that finds no instance, after the not-found retry window. Without it such a
    /// message is rejected as <c>SagaNotFound</c>. The handler is static in spirit: it has no state and cannot start an instance.
    /// </summary>
    /// <typeparam name="TMessage">The message type.</typeparam>
    /// <param name="handle">The handler.</param>
    /// <returns>This definition.</returns>
    public SagaDefinition<TSaga, TState> NotFound<TMessage>(Action<TMessage, SagaNotFoundContext> handle)
        where TMessage : notnull
    {
        ArgumentNullException.ThrowIfNull(handle);
        _notFound[typeof(TMessage)] = (message, context) => handle((TMessage)message, context);
        return this;
    }

    /// <inheritdoc />
    ValueTask ISagaDefinition.HandleTimeoutAsync(SagaRuntime runtime, SagaTimeout timeout, ConsumeContext context, CancellationToken ct)
    {
        if (_onTimeout is null)
        {
            return default;
        }

        return RunAsync(runtime, context, new SagaKey(context.Header.Tenant, Name, timeout.CorrelationId), canStart: false, _onTimeout, timeout, ct);
    }

    /// <inheritdoc />
    void ISagaDefinition.Register(MessageConsumer consumer, SagaHost host)
    {
        RequireTimeoutSetup(consumer);
        foreach (var registration in _registrations)
        {
            registration(consumer, host);
        }
    }

    // Both mistakes would otherwise show only at run time: the first start of an instance fails to stage its timeout, or the timeout fires and nothing handles it.
    private void RequireTimeoutSetup(MessageConsumer consumer)
    {
        if (Timeout is null)
        {
            return;
        }

        if (_onTimeout is null)
        {
            throw new InvalidOperationException($"Saga '{Name}' has a Timeout but no OnTimeout handler, so its timeout would fire and do nothing. Declare OnTimeout, or remove Timeout.");
        }

        if (!consumer.CanStage(typeof(SagaTimeout)))
        {
            throw new InvalidOperationException($"Saga '{Name}' has a Timeout, but the saga timeout message has no contract, so no instance could start. Register it with AddSagaTimeouts(destination).");
        }
    }

    private SagaDefinition<TSaga, TState> Add<TMessage>(Func<TMessage, string> correlate, Action<TSaga, TMessage> handle, bool canStart)
        where TMessage : notnull
    {
        ArgumentNullException.ThrowIfNull(correlate);
        ArgumentNullException.ThrowIfNull(handle);
        _registrations.Add((consumer, host) => consumer.Handle<TMessage>(async (message, context, ct) =>
        {
            if (host.AccessGuard is { } guard)
            {
                await guard(typeof(TMessage), context, ct).ConfigureAwait(false);
            }

            var key = new SagaKey(context.Header.Tenant, Name, correlate(message));
            await RunAsync(host.Runtime, context, key, canStart, saga => handle(saga, message), message, ct).ConfigureAwait(false);
        }));
        return this;
    }

    private async ValueTask RunAsync(SagaRuntime runtime, ConsumeContext context, SagaKey key, bool canStart, Action<TSaga> invoke, object message, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var span = MessagingActivities.StartSaga(Name, key.CorrelationId, message is SagaTimeout, attempt);
            try
            {
                await RunOnceAsync(runtime, context, key, canStart, invoke, message, span, ct).ConfigureAwait(false);
                return;
            }
            catch (SagaConflictException) when (attempt < runtime.Options.ConflictRetries)
            {
                // The write that conflicted happens before any message is staged, so the transaction is clean and the handler can run again on the new state.
                runtime.Telemetry.SagaConflict(Name);
                span?.SetTag("sinew.saga.outcome", "conflict");
            }
            catch (Exception ex)
            {
                span?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
                span?.AddException(ex);
                throw;
            }
        }
    }

    private async ValueTask RunOnceAsync(SagaRuntime runtime, ConsumeContext context, SagaKey key, bool canStart, Action<TSaga> invoke, object message, Activity? span, CancellationToken ct)
    {
        var transaction = context.Transaction;
        var now = runtime.Time.GetUtcNow();
        var record = await transaction.LoadSagaAsync(key, ct).ConfigureAwait(false);
        var isTimeout = message is SagaTimeout;

        TState state;
        var isNew = record is null;
        if (record is null)
        {
            if (isTimeout)
            {
                runtime.Telemetry.SagaStaleTimeout(Name);
                span?.SetTag("sinew.saga.outcome", "stale-timeout");
                return;
            }

            if (!canStart)
            {
                span?.SetTag("sinew.saga.outcome", "not-found");
                await HandleNotFoundAsync(runtime, context, key, message, ct).ConfigureAwait(false);
                return;
            }

            state = new TState { Id = Guid.CreateVersion7(now), Version = 0 };
        }
        else
        {
            if (record.RecentMessageIds.Contains(context.Header.Id))
            {
                runtime.Telemetry.Duplicate("saga", Name);
                span?.SetTag("sinew.saga.outcome", "duplicate");
                return;
            }

            if (message is SagaTimeout timeout
                && (record.Status != SagaStatus.Active || record.Id != timeout.SagaId || record.TimeoutGeneration != timeout.Generation))
            {
                runtime.Telemetry.SagaStaleTimeout(Name);
                span?.SetTag("sinew.saga.outcome", "stale-timeout");
                return;
            }

            // Replacing a stored null with a fresh state would let the handler run as if the instance had just started.
            state = JsonSerializer.Deserialize(record.State.Span, _stateInfo)
                ?? throw new InvalidOperationException($"The stored state of saga '{Name}' (instance {record.Id}) is the JSON value null. It was not replaced; repair or remove the record.");
            state.Id = record.Id;
            state.Version = record.Version;
        }

        var saga = _factory();
        saga.Attach(state);
        invoke(saga);

        var wasCompleted = record?.Status == SagaStatus.Completed;
        var completing = saga.IsCompleteRequested && !wasCompleted;
        var timeoutId = record?.TimeoutId;
        var generation = record?.TimeoutGeneration ?? 0;
        string? scheduleTimeout = null;
        if (isNew && Timeout is not null)
        {
            scheduleTimeout = Guid.CreateVersion7(now).ToString("D", CultureInfo.InvariantCulture);
            timeoutId = scheduleTimeout;
        }
        else if (isTimeout)
        {
            // The timeout was consumed. It is not rescheduled unless the handler schedules a message of its own.
            timeoutId = null;
            generation++;
        }

        string? cancelTimeout = null;
        if (completing && timeoutId is { } pending)
        {
            cancelTimeout = pending;
            timeoutId = null;
            generation++;
        }

        var recent = (record?.RecentMessageIds ?? []).Append(context.Header.Id).TakeLast(Math.Max(1, runtime.Options.RecentMessageIds)).ToArray();
        var next = new SagaRecord
        {
            Key = key,
            Id = state.Id,
            Version = record?.Version ?? 0,
            Status = completing || wasCompleted ? SagaStatus.Completed : SagaStatus.Active,
            StateSchemaVersion = record?.StateSchemaVersion ?? 1,
            State = JsonSerializer.SerializeToUtf8Bytes(state, _stateInfo),
            RecentMessageIds = recent,
            TimeoutId = timeoutId,
            TimeoutGeneration = generation,
            CompletedAt = completing ? now : record?.CompletedAt,
            PurgeAfter = completing ? now + Retention : record?.PurgeAfter,
        };

        // The saga write comes first: a conflict throws here, before anything else is staged in the transaction.
        if (record is null)
        {
            await transaction.InsertSagaAsync(next, ct).ConfigureAwait(false);
            runtime.Telemetry.SagaStarted(Name);
        }
        else
        {
            await transaction.UpdateSagaAsync(next, record.Version, ct).ConfigureAwait(false);
        }

        // Counted once the write has won, so an inline retry after a conflict does not count the message again.
        if (isTimeout)
        {
            runtime.Telemetry.SagaTimeout(Name);
        }

        if (record?.Status == SagaStatus.Completed)
        {
            runtime.Telemetry.SagaLate(Name);
        }

        var effects = new SagaEffectContext(context, runtime.Time);
        foreach (var effect in saga.Effects)
        {
            await effect(effects, ct).ConfigureAwait(false);
        }

        if (scheduleTimeout is { } id)
        {
            await context.StageAsync(
                new SagaTimeout(Name, key.CorrelationId, state.Id, generation),
                new StageOptions { MessageId = id, DeliverAt = now + Timeout!.Value },
                ct).ConfigureAwait(false);
        }

        if (cancelTimeout is { } cancel)
        {
            // Too late when the relay already claimed the row; the generation check discards the timeout then.
            await transaction.CancelStagedAsync(cancel, key.Tenant, ct).ConfigureAwait(false);
        }

        if (completing)
        {
            runtime.Telemetry.SagaCompleted(Name);
        }

        span?.SetTag("sinew.saga.outcome", completing ? "completed" : isNew ? "started" : isTimeout ? "timeout" : wasCompleted ? "late" : "continued");
    }

    private async ValueTask HandleNotFoundAsync(SagaRuntime runtime, ConsumeContext context, SagaKey key, object message, CancellationToken ct)
    {
        var age = runtime.Time.GetUtcNow() - context.Header.Time;
        if (age < runtime.Options.NotFoundRetryWindow)
        {
            // The starter may still be on its way (it travels on another route). Retry without parking the key.
            runtime.Telemetry.SagaNotFound(Name, "retried");
            throw new SagaNotFoundException(key);
        }

        if (_notFound.TryGetValue(message.GetType(), out var handler))
        {
            var notFound = new SagaNotFoundContext();
            handler(message, notFound);
            var effects = new SagaEffectContext(context, runtime.Time);
            foreach (var effect in notFound.Effects)
            {
                await effect(effects, ct).ConfigureAwait(false);
            }

            runtime.Telemetry.SagaNotFound(Name, "ignored");
            return;
        }

        runtime.Telemetry.SagaNotFound(Name, "quarantined");
        // Only the length: the correlation ID may be a business identifier, and this text becomes a dead-letter reason (threat model F6).
        throw new RejectMessageException("SagaNotFound", $"Saga {key.SagaType} (correlation ID of {key.CorrelationId.Length} characters) does not exist and the message cannot start one.");
    }
}

/// <summary>Registers sagas with a <see cref="MessageConsumer"/> and owns what they share: clock, options and metrics.</summary>
public sealed class SagaHost
{
    private readonly List<ISagaDefinition> _definitions = [];

    /// <summary>Creates a host.</summary>
    /// <param name="time">The clock for tombstone retention and timeouts.</param>
    /// <param name="options">Settings; defaults when <see langword="null"/>.</param>
    /// <param name="meterFactory">Creates the <c>Sinew</c> meter. Optional.</param>
    public SagaHost(TimeProvider time, SagaOptions? options = null, IMeterFactory? meterFactory = null)
    {
        ArgumentNullException.ThrowIfNull(time);
        options ??= new SagaOptions();
        options.Validate();
        Runtime = new SagaRuntime(time, options, new MessagingTelemetry(meterFactory));
    }

    internal SagaRuntime Runtime { get; }

    internal bool HasTimeouts => _definitions.Any(d => d.Timeout is not null);

    /// <summary>Adds a saga. Names must be unique.</summary>
    /// <typeparam name="TSaga">The saga class.</typeparam>
    /// <typeparam name="TState">The state type.</typeparam>
    /// <param name="definition">The definition.</param>
    /// <returns>This host.</returns>
    public SagaHost Add<TSaga, TState>(SagaDefinition<TSaga, TState> definition)
        where TSaga : Saga<TState>
        where TState : SagaState, new()
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (_definitions.Any(d => string.Equals(d.Name, definition.Name, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"A saga named '{definition.Name}' is already added.");
        }

        _definitions.Add(definition);
        return this;
    }

    // Set by the consumer host, which has the services that decide. A saga host built by hand has none and checks nothing, like a consumer built by hand.
    internal Func<Type, ConsumeContext, CancellationToken, ValueTask>? AccessGuard { get; init; }

    /// <summary>Registers every added saga's handlers, and the timeout handler, with a consumer. Call once, before the receiver starts.</summary>
    /// <param name="consumer">The consumer.</param>
    /// <returns>The consumer.</returns>
    public MessageConsumer Register(MessageConsumer consumer)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        foreach (var definition in _definitions)
        {
            definition.Register(consumer, this);
        }

        if (_definitions.Count > 0)
        {
            consumer.Handle<SagaTimeout>(HandleTimeoutAsync);
        }

        return consumer;
    }

    private ValueTask HandleTimeoutAsync(SagaTimeout timeout, ConsumeContext context, CancellationToken ct)
    {
        var definition = _definitions.FirstOrDefault(d => string.Equals(d.Name, timeout.SagaType, StringComparison.Ordinal));
        return definition is null
            ? throw new RejectMessageException("SagaNotFound", $"No saga named '{timeout.SagaType}' is registered in this consumer.")
            : definition.HandleTimeoutAsync(Runtime, timeout, context, ct);
    }
}
