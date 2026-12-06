using System;
using System.Threading;
using System.Threading.Tasks;
using Sinew;

namespace MediatR;

/// <summary>Sends requests to their handlers. Maps onto <see cref="IDispatcher"/>.</summary>
public interface ISender
{
    /// <summary>Sends a request and returns its response.</summary>
    /// <typeparam name="TResponse">The response type.</typeparam>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default);

    /// <summary>Sends a request that returns nothing.</summary>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default)
        where TRequest : IRequest;
}

/// <summary>Publishes notifications to their handlers. Maps onto <see cref="IDispatcher"/>.</summary>
public interface IPublisher
{
    /// <summary>Publishes a notification to every handler registered for it, or for a base type of it.</summary>
    /// <typeparam name="TNotification">The notification type.</typeparam>
    /// <param name="notification">The notification.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : INotification;
}

/// <summary>The MediatR entry point. Maps onto <see cref="IDispatcher"/>, so it is scoped and needs a caller in the scope.</summary>
public interface IMediator : ISender, IPublisher
{
}

internal sealed class Mediator(IDispatcher dispatcher) : IMediator
{
    public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
        dispatcher.SendAsync<TResponse>(request, cancellationToken).AsTask();

    public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default)
        where TRequest : IRequest =>
        dispatcher.SendAsync<Unit>(request, cancellationToken).AsTask();

    public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : INotification =>
        dispatcher.PublishAsync(notification, cancellationToken).AsTask();
}
