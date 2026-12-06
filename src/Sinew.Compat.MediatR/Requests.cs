using System.Threading;
using System.Threading.Tasks;
using Sinew;

namespace MediatR;

/// <summary>Marker for every MediatR request. Present because migrated code sometimes constrains on it.</summary>
public interface IBaseRequest
{
}

/// <summary>
/// A request with a response. Maps onto <see cref="ICommand{TResult}"/>: Sinew routes it to the one handler of
/// <typeparamref name="TResponse"/>, and every request is a command, never a query.
/// </summary>
/// <typeparam name="TResponse">The response type. Invariant, unlike MediatR's, because <see cref="ICommand{TResult}"/> is.</typeparam>
public interface IRequest<TResponse> : IBaseRequest, ICommand<TResponse>
{
}

/// <summary>A request with no response. It is an <see cref="IRequest{TResponse}"/> of <see cref="Unit"/>, as in MediatR.</summary>
public interface IRequest : IRequest<Unit>
{
}

/// <summary>The response of a request that returns nothing. Not the same type as <see cref="Sinew.Unit"/>.</summary>
public readonly struct Unit : System.IEquatable<Unit>
{
    /// <summary>The only value.</summary>
    public static Unit Value => default;

    /// <summary>A completed task that holds <see cref="Value"/>.</summary>
    public static Task<Unit> Task { get; } = System.Threading.Tasks.Task.FromResult(default(Unit));

    /// <inheritdoc />
    public bool Equals(Unit other) => true;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Unit;

    /// <inheritdoc />
    public override int GetHashCode() => 0;

    /// <summary>Returns <c>()</c>.</summary>
    public override string ToString() => "()";

    /// <summary>All values are equal.</summary>
    public static bool operator ==(Unit left, Unit right) => true;

    /// <summary>All values are equal.</summary>
    public static bool operator !=(Unit left, Unit right) => false;
}

/// <summary>
/// Handles a request. Maps onto <see cref="ICommandHandler{TCommand, TResult}"/>: Sinew finds the handler at build time,
/// and there must be exactly one per request type.
/// </summary>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TResponse">The response type.</typeparam>
public interface IRequestHandler<in TRequest, TResponse> : ICommandHandler<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    /// <summary>Handles <paramref name="request"/>.</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancellation from the caller.</param>
    Task<TResponse> Handle(TRequest request, CancellationToken cancellationToken);

    // Sinew's generated route calls this; it forwards to the MediatR-shaped method. Explicit, so migrated handlers see only Handle.
    ValueTask<TResponse> ICommandHandler<TRequest, TResponse>.HandleAsync(TRequest command, CancellationToken ct) =>
        new(Handle(command, ct));
}

/// <summary>Handles a request that returns nothing.</summary>
/// <typeparam name="TRequest">The request type.</typeparam>
public interface IRequestHandler<in TRequest> : IRequestHandler<TRequest, Unit>
    where TRequest : IRequest
{
    /// <summary>Handles <paramref name="request"/>.</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancellation from the caller.</param>
    new Task Handle(TRequest request, CancellationToken cancellationToken);

    async Task<Unit> IRequestHandler<TRequest, Unit>.Handle(TRequest request, CancellationToken cancellationToken)
    {
        await Handle(request, cancellationToken).ConfigureAwait(false);
        return Unit.Value;
    }
}
