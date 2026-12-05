using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Infrastructure;

/// <summary>A generated route for one message type. Not for direct use.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class Route
{
    internal Route(RouteDescriptor descriptor, Type messageType)
    {
        Descriptor = descriptor;
        MessageType = messageType;
    }

    /// <summary>The static facts about the route.</summary>
    public RouteDescriptor Descriptor { get; }

    internal Type MessageType { get; }
}

/// <summary>Lets the dispatcher run a route knowing only its result type.</summary>
internal interface IRouteInvoker<TResult>
{
    ValueTask<Outcome<TResult>> RunAsync(IMessage message, DispatchScope scope, CancellationToken ct);
}

/// <summary>
/// The fixed pipeline of a command or query route: admission, access, validation, resource authorization, then the
/// behaviors and handler that the generator emits. Developers cannot reorder the stages.
/// </summary>
/// <typeparam name="TMessage">The message type.</typeparam>
/// <typeparam name="TResult">The result type.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class Route<TMessage, TResult> : Route, IPipeline<TMessage, TResult>, IRouteInvoker<TResult>
    where TMessage : IMessage
{
    /// <summary>Creates the route. Called by generated code.</summary>
    /// <param name="descriptor">The static facts about the route.</param>
    protected Route(RouteDescriptor descriptor)
        : base(descriptor, typeof(TMessage))
    {
    }

    /// <inheritdoc />
    public abstract ValueTask<TResult> InvokeStage(int stage, TMessage message, DispatchScope scope, CancellationToken ct);

    /// <summary>Validates the message. Generated only when validators exist.</summary>
    /// <param name="message">The message.</param>
    /// <param name="scope">The dispatch scope.</param>
    /// <param name="ct">Cancellation.</param>
    protected virtual ValueTask<ValidationResult> ValidateAsync(TMessage message, DispatchScope scope, CancellationToken ct) =>
        new(ValidationResult.Valid);

    /// <summary>Authorizes access to the resource. Generated only when authorizers exist.</summary>
    /// <param name="message">The message.</param>
    /// <param name="caller">The caller.</param>
    /// <param name="scope">The dispatch scope.</param>
    /// <param name="ct">Cancellation.</param>
    protected virtual ValueTask<AuthorizationOutcome> AuthorizeResourceAsync(TMessage message, ICallerContext caller, DispatchScope scope, CancellationToken ct) =>
        new(AuthorizationOutcome.Allow);

    ValueTask<Outcome<TResult>> IRouteInvoker<TResult>.RunAsync(IMessage message, DispatchScope scope, CancellationToken ct) =>
        RunAsync((TMessage)message, scope, ct);

    private async ValueTask<Outcome<TResult>> RunAsync(TMessage message, DispatchScope scope, CancellationToken ct)
    {
        var observation = scope.Telemetry.Begin(Descriptor);
        var outcomeTag = Outcomes.Error;
        var entered = false;
        try
        {
            Outcome<TResult> outcome;
            if (Gate.Admit(scope, ct) is { } rejected)
            {
                outcome = Outcome<TResult>.Fail(rejected);
            }
            else
            {
                scope.EnterDispatch();
                entered = true;
                outcome = await CheckPreconditionsAsync(message, scope, ct).ConfigureAwait(false) is { } failure
                    ? Outcome<TResult>.Fail(failure)
                    : await ExecuteAsync(message, scope, ct).ConfigureAwait(false);
            }

            outcomeTag = Outcomes.For(outcome.Failure?.Kind);
            return outcome;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcomeTag = Outcomes.Cancelled;
            throw;
        }
        finally
        {
            if (entered)
            {
                scope.ExitDispatch();
            }

            scope.Telemetry.End(observation, Descriptor, outcomeTag);
        }
    }

    /// <remarks>Completes synchronously when there is nothing to await, which is the common case.</remarks>
    private ValueTask<Failure?> CheckPreconditionsAsync(TMessage message, DispatchScope scope, CancellationToken ct)
    {
        var access = Gate.AuthorizeAsync(Descriptor, scope, ct);
        if (!access.IsCompletedSuccessfully)
        {
            return CheckAllPreconditionsAsync(access, message, scope, ct);
        }

        // A ValueTask may be consumed once: read the result here and hand on a fresh one.
        var denied = access.Result;
        return denied is null && !Descriptor.HasValidation && !Descriptor.HasResourceAuthorizer
            ? default
            : CheckAllPreconditionsAsync(new ValueTask<Failure?>(denied), message, scope, ct);
    }

    private async ValueTask<Failure?> CheckAllPreconditionsAsync(ValueTask<Failure?> access, TMessage message, DispatchScope scope, CancellationToken ct)
    {
        if (await access.ConfigureAwait(false) is { } denied)
        {
            return denied;
        }

        if (Descriptor.HasValidation)
        {
            var validation = await ValidateAsync(message, scope, ct).ConfigureAwait(false);
            if (!validation.IsValid)
            {
                return new Failure(FailureKind.Invalid, "validation-failed", "The message is invalid.", validation.Errors);
            }
        }

        if (Descriptor.HasResourceAuthorizer)
        {
            var authorization = await AuthorizeResourceAsync(message, scope.Accessor.Current, scope, ct).ConfigureAwait(false);
            return authorization switch
            {
                AuthorizationOutcome.Allow => null,
                AuthorizationOutcome.NotFound => new Failure(FailureKind.NotFound, "resource-not-found", "The resource does not exist."),
                _ => new Failure(FailureKind.Denied, "resource-denied", "The caller may not use this resource."),
            };
        }

        return null;
    }

    /// <remarks>Completes synchronously when the stages do, so a synchronous handler costs no state machine.</remarks>
    private ValueTask<Outcome<TResult>> ExecuteAsync(TMessage message, DispatchScope scope, CancellationToken ct)
    {
        try
        {
            var stages = InvokeStage(0, message, scope, ct);
            return stages.IsCompletedSuccessfully
                ? new(Outcome<TResult>.Success(stages.Result))
                : AwaitStagesAsync(stages);
        }
        catch (DispatchFailedException ex)
        {
            return new(FailureOf(ex));
        }
    }

    private static async ValueTask<Outcome<TResult>> AwaitStagesAsync(ValueTask<TResult> stages)
    {
        try
        {
            return Outcome<TResult>.Success(await stages.ConfigureAwait(false));
        }
        catch (DispatchFailedException ex)
        {
            return FailureOf(ex);
        }
    }

    // Hooks and nested dispatches signal expected failures by throwing across the behavior chain.
    private static Outcome<TResult> FailureOf(DispatchFailedException ex) => Outcome<TResult>.Fail(Failure.From(ex.Problem));
}
