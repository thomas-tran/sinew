using System.Threading;
using System.Threading.Tasks;
using Sinew;

namespace MediatR;

/// <summary>A notification published to any number of handlers. Maps onto <see cref="IEvent"/>.</summary>
public interface INotification : IEvent
{
}

/// <summary>
/// Handles a notification. Maps onto <see cref="IEventHandler{TEvent}"/>. A handler of a base type or of
/// <see cref="INotification"/> also receives the notifications derived from it.
/// </summary>
/// <typeparam name="TNotification">The notification type.</typeparam>
public interface INotificationHandler<in TNotification> : IEventHandler<TNotification>
    where TNotification : INotification
{
    /// <summary>Handles <paramref name="notification"/>.</summary>
    /// <param name="notification">The notification.</param>
    /// <param name="cancellationToken">Cancellation from the publisher.</param>
    Task Handle(TNotification notification, CancellationToken cancellationToken);

    // Sinew's generated event route calls this; it forwards to the MediatR-shaped method.
    ValueTask IEventHandler<TNotification>.HandleAsync(TNotification evt, CancellationToken ct) =>
        new(Handle(evt, ct));
}
