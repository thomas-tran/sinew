using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediatR;

namespace MediatR
{
    /// <summary>The rest of the pipeline, as a behavior sees it. Call it once to run the next behavior and then the handler.</summary>
    /// <typeparam name="TResponse">The response type.</typeparam>
    /// <param name="cancellationToken">
    /// The token to continue with. When it is left out (<c>next()</c>) the caller's token is passed on, so both the
    /// MediatR 12 call <c>next()</c> and the MediatR 13 call <c>next(cancellationToken)</c> compile.
    /// </param>
    public delegate Task<TResponse> RequestHandlerDelegate<TResponse>(CancellationToken cancellationToken = default);

    /// <summary>
    /// Wraps the handler of a request. Register it with <see cref="MediatRServiceConfiguration.AddOpenBehavior"/>; the
    /// first one registered is the outermost. Behaviors run for MediatR-shaped requests only, not for native Sinew messages.
    /// </summary>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResponse">The response type.</typeparam>
    public interface IPipelineBehavior<in TRequest, TResponse>
        where TRequest : notnull
    {
        /// <summary>Handles <paramref name="request"/>, usually by calling <paramref name="next"/> once.</summary>
        /// <param name="request">The request.</param>
        /// <param name="next">The rest of the pipeline.</param>
        /// <param name="cancellationToken">Cancellation from the caller.</param>
        Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken);
    }
}

namespace Sinew.Infrastructure
{
    /// <summary>
    /// Runs the registered <see cref="IPipelineBehavior{TRequest, TResponse}"/> chain of a MediatR-shaped request as one
    /// Sinew behavior. Applied to every such request by <c>buildTransitive/ApplyMediatRPipeline.cs</c>. Not for direct use.
    /// </summary>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResponse">The response type.</typeparam>
    /// <remarks>
    /// Public and hidden because generated code in the consuming assembly names it. MediatR's behavior interface cannot
    /// derive from <see cref="IBehavior{TMessage, TResult}"/>: its <c>notnull</c> constraint is weaker than <c>IMessage</c>,
    /// so migrated behaviors written with <c>where TRequest : notnull</c> would stop compiling. This adapter bridges the two.
    /// </remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class MediatRPipeline<TRequest, TResponse> : IBehavior<TRequest, TResponse>
        where TRequest : IRequest<TResponse>
    {
        private readonly IPipelineBehavior<TRequest, TResponse>[] _behaviors;

        /// <summary>Creates the adapter. The container supplies the behaviors in registration order.</summary>
        /// <param name="behaviors">The behaviors that apply to this request type.</param>
        public MediatRPipeline(IEnumerable<IPipelineBehavior<TRequest, TResponse>> behaviors) =>
            _behaviors = behaviors.ToArray();

        /// <inheritdoc />
        public ValueTask<TResponse> HandleAsync(TRequest message, Next<TRequest, TResponse> next, CancellationToken ct) =>
            _behaviors.Length == 0
                ? next.InvokeAsync(message, ct)
                : new(RunAsync(0, message, next, ct));

        private Task<TResponse> RunAsync(int index, TRequest request, Next<TRequest, TResponse> next, CancellationToken ct)
        {
            if (index == _behaviors.Length)
            {
                return next.InvokeAsync(request, ct).AsTask();
            }

            // A default token means "not given": MediatR 12 behaviors call next() and expect the caller's token to carry on.
            return _behaviors[index].Handle(request, token => RunAsync(index + 1, request, next, token == default ? ct : token), ct);
        }
    }
}
