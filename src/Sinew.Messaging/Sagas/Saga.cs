using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>The base of a saga's state document. The framework owns <see cref="Id"/> and <see cref="Version"/> (handlers cannot assign them); the rest is yours.</summary>
public abstract class SagaState
{
    /// <summary>The instance ID, assigned when the instance starts.</summary>
    public Guid Id { get; internal set; }

    /// <summary>The stored version this state was loaded at. Zero for a new instance.</summary>
    public int Version { get; internal set; }
}

/// <summary>The message a saga schedules to itself when its timeout is due. Register it with <see cref="SagaContracts.AddSagaTimeouts"/>.</summary>
/// <remarks>
/// Internal: callers never construct or handle it. Its wire shape is still frozen by <see cref="SagaContracts.TimeoutWireName"/> and
/// the golden wire tests, whether or not the C# type is public.
/// </remarks>
/// <param name="SagaType">The saga name.</param>
/// <param name="CorrelationId">The instance's correlation value.</param>
/// <param name="SagaId">The instance ID, so a timeout never acts on a later instance with the same correlation value.</param>
/// <param name="Generation">The timeout generation, so a timeout that was superseded is discarded.</param>
internal sealed record SagaTimeout(string SagaType, string CorrelationId, Guid SagaId, int Generation);

[JsonSerializable(typeof(SagaTimeout))]
internal sealed partial class SagaJsonContext : JsonSerializerContext
{
}

/// <summary>Contract registration for the saga runtime.</summary>
public static class SagaContracts
{
    /// <summary>The wire name of the saga timeout message. Frozen: queued timeouts from an older version must still be readable.</summary>
    public const string TimeoutWireName = "sinew.saga-timeout";

    /// <summary>Registers the saga timeout message so sagas can schedule timeouts. The destination must be one the saga's consumer listens on.</summary>
    /// <param name="builder">The registry builder.</param>
    /// <param name="destination">The destination the timeout messages are sent to.</param>
    /// <returns>The builder.</returns>
    public static ContractRegistryBuilder AddSagaTimeouts(this ContractRegistryBuilder builder, string destination)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Add(TimeoutWireName, 1, SagaJsonContext.Default.SagaTimeout, destination, static t => t.CorrelationId);
    }
}

/// <summary>
/// A lightweight saga: a short business process that reacts to messages, keeps a small state and sends commands. Handlers are
/// plain synchronous methods that do no I/O. <see cref="Send{T}"/>, <see cref="Publish{T}"/>, <see cref="Schedule{T}"/> and
/// <see cref="Complete()"/> only record an effect; the runtime applies the effects after the handler returns, in the same
/// transaction as the state, so running a handler again after a conflict has no side effects.
/// </summary>
/// <typeparam name="TState">The state type.</typeparam>
public abstract class Saga<TState>
    where TState : SagaState, new()
{
    private readonly List<Func<SagaEffectContext, CancellationToken, ValueTask>> _effects = [];
    private TState? _state;

    /// <summary>The saga's state. Change it in handlers; the runtime saves it.</summary>
    protected TState State => _state ?? throw new InvalidOperationException("State is available inside a handler only.");

    internal IReadOnlyList<Func<SagaEffectContext, CancellationToken, ValueTask>> Effects => _effects;

    internal bool IsCompleteRequested { get; private set; }

    internal void Attach(TState state) => _state = state;

    /// <summary>Records a command to send when the handler returns.</summary>
    /// <typeparam name="T">The message type; it must be registered in the contract registry.</typeparam>
    /// <param name="command">The command.</param>
    protected void Send<T>(T command)
        where T : notnull =>
        _effects.Add((context, ct) => context.Stage(command, null, ct));

    /// <summary>Records an event to publish when the handler returns.</summary>
    /// <typeparam name="T">The message type; it must be registered in the contract registry.</typeparam>
    /// <param name="message">The event.</param>
    protected void Publish<T>(T message)
        where T : notnull =>
        _effects.Add((context, ct) => context.Stage(message, null, ct));

    /// <summary>Records a message to deliver after <paramref name="delay"/>, for example a payment status check.</summary>
    /// <typeparam name="T">The message type; it must be registered in the contract registry.</typeparam>
    /// <param name="message">The message.</param>
    /// <param name="delay">How long to wait.</param>
    protected void Schedule<T>(T message, TimeSpan delay)
        where T : notnull =>
        _effects.Add((context, ct) => context.Stage(message, new StageOptions { DeliverAt = context.Now + delay }, ct));

    /// <summary>Completes the instance. It stays loadable as a tombstone until its retention ends, so late messages are still handled.</summary>
    protected void Complete() => IsCompleteRequested = true;

    /// <summary>Completes the instance and publishes a final event in the same transaction.</summary>
    /// <typeparam name="T">The message type; it must be registered in the contract registry.</typeparam>
    /// <param name="finalEvent">The event.</param>
    protected void Complete<T>(T finalEvent)
        where T : notnull
    {
        Publish(finalEvent);
        Complete();
    }
}

/// <summary>What a saga's recorded effects need to be applied: the transaction's stager and the clock.</summary>
internal sealed class SagaEffectContext(ConsumeContext consume, TimeProvider time)
{
    public DateTimeOffset Now => time.GetUtcNow();

    public async ValueTask Stage<T>(T message, StageOptions? options, CancellationToken ct)
        where T : notnull =>
        _ = await consume.StageAsync(message, options, ct).ConfigureAwait(false);
}

/// <summary>Passed to a saga's not-found handler: stages messages in the transaction that records the consumer's dedupe entry.</summary>
public sealed class SagaNotFoundContext
{
    private readonly List<Func<SagaEffectContext, CancellationToken, ValueTask>> _effects = [];

    internal SagaNotFoundContext()
    {
    }

    internal IReadOnlyList<Func<SagaEffectContext, CancellationToken, ValueTask>> Effects => _effects;

    /// <summary>Records a command to send when the handler returns.</summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="command">The command.</param>
    public void Send<T>(T command)
        where T : notnull =>
        _effects.Add((context, ct) => context.Stage(command, null, ct));

    /// <summary>Records an event to publish when the handler returns.</summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="message">The event.</param>
    public void Publish<T>(T message)
        where T : notnull =>
        _effects.Add((context, ct) => context.Stage(message, null, ct));
}
