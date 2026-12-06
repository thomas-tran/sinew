using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>
/// Sends a message later, and takes it back until the relay has claimed it. A scheduled message is an outbox row with a due time,
/// so it is staged through the same transaction path as <c>PublishAsync</c>: in the scope's current store transaction
/// (<see cref="StoreTransactionAccessor.Use"/>) when there is one, otherwise in a short transaction of its own.
/// </summary>
/// <remarks>
/// Not part of <c>IDispatcher</c>: adding a member there would break every implementer, and the dispatcher has no store.
/// Resolve this service from the scope instead. Any type registered with <c>AddContract</c> can be scheduled.
/// </remarks>
public interface IMessageScheduler
{
    /// <summary>Stages a message that the relay may send from <paramref name="at"/>. A time in the past is sent as soon as possible.</summary>
    /// <typeparam name="T">The message type; it must be registered with <c>AddContract</c>.</typeparam>
    /// <param name="message">The message.</param>
    /// <param name="at">The earliest time to send it, compared with the store's <see cref="TimeProvider"/>.</param>
    /// <param name="ct">Cancels the call. Once an own-transaction commit has started it is not cancelled.</param>
    /// <returns>The ID to pass to <see cref="CancelScheduledAsync"/>.</returns>
    /// <exception cref="InvalidOperationException">The message type has no registered contract.</exception>
    ValueTask<ScheduledMessageId> ScheduleAsync<T>(T message, DateTimeOffset at, CancellationToken ct = default)
        where T : notnull;

    /// <summary>Stages a message that the relay may send after <paramref name="delay"/>, measured from the <see cref="TimeProvider"/> now.</summary>
    /// <typeparam name="T">The message type; it must be registered with <c>AddContract</c>.</typeparam>
    /// <param name="message">The message.</param>
    /// <param name="delay">The wait. Zero sends as soon as possible.</param>
    /// <param name="ct">Cancels the call. Once an own-transaction commit has started it is not cancelled.</param>
    /// <returns>The ID to pass to <see cref="CancelScheduledAsync"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="delay"/> is negative.</exception>
    /// <exception cref="InvalidOperationException">The message type has no registered contract.</exception>
    ValueTask<ScheduledMessageId> ScheduleAsync<T>(T message, TimeSpan delay, CancellationToken ct = default)
        where T : notnull;

    /// <summary>
    /// Takes a scheduled message back if the relay has not claimed it. The cancel commits or rolls back with the current
    /// transaction. It matches only messages of the caller's tenant.
    /// </summary>
    /// <param name="id">The ID <c>ScheduleAsync</c> returned.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>
    /// <see langword="true"/> when the message was removed and will not be sent. <see langword="false"/> when it is unknown, already
    /// cancelled, or already claimed: a claimed message is delivered, so its handler must check that it is still wanted.
    /// </returns>
    ValueTask<bool> CancelScheduledAsync(ScheduledMessageId id, CancellationToken ct = default);
}
