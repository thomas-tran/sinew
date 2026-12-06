namespace MediatR;

/// <summary>
/// Selects sequential publishing: handlers run one after another in the caller scope and the first failure stops the
/// loop. Only a value for <see cref="MediatRServiceConfiguration.NotificationPublisherType"/>; it is not an
/// <c>INotificationPublisher</c>, because custom publishers are not supported.
/// </summary>
public sealed class ForeachAwaitPublisher
{
}

/// <summary>
/// Selects concurrent publishing: handlers run at the same time, each in its own scope. Differs from MediatR in how failures
/// surface (every handler still runs to completion). Only a value for
/// <see cref="MediatRServiceConfiguration.NotificationPublisherType"/>; it is not an <c>INotificationPublisher</c>.
/// </summary>
public sealed class TaskWhenAllPublisher
{
}
