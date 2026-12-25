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

    /// <summary>The access steps of a dispatch without validation, behaviors or the handler. Null means the caller may go on.</summary>
    internal abstract ValueTask<Failure?> CheckAccessAsync(IMessage message, DispatchScope scope, CancellationToken ct);
}

/// <summary>
/// What every route that checks preconditions has in common: validation and resource authorization, generated only when
/// validators or authorizers exist. Shared by <see cref="Route{TMessage, TResult}"/> and <see cref="StreamRoute{TQuery, TItem}"/>
/// so the order and the failures of those checks are written once.
/// </summary>
/// <typeparam name="TMessage">The message type.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class Route<TMessage> : Route
    where TMessage : IMessage
{
    /// <summary>Creates the route. Called by generated code.</summary>
    /// <param name="descriptor">The static facts about the route.</param>
    protected Route(RouteDescriptor descriptor)
        : base(descriptor, typeof(TMessage))
    {
    }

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

    internal override async ValueTask<Failure?> CheckAccessAsync(IMessage message, DispatchScope scope, CancellationToken ct)
    {
        var verdict = Gate.Evaluate(Descriptor, scope, ct);
        if (!verdict.Permits())
        {
            return Gate.FailureFor(verdict, Descriptor, scope);
        }

        try
        {
            return await CheckPolicyAsync(verdict, scope, ct).ConfigureAwait(false)
                ?? await CheckResourceAsync((TMessage)message, scope, ct).ConfigureAwait(false);
        }
        catch (DispatchFailedException ex)
        {
            return Failure.From(ex.Problem);
        }
    }

    // A policy evaluator, validator or authorizer may dispatch nested work, and an expected failure of that work is the failure of this
    // dispatch, as it is when the handler throws it.
    private protected async ValueTask<Failure?> CheckPreconditionsAsync(Verdict verdict, TMessage message, DispatchScope scope, CancellationToken ct)
    {
        try
        {
            if (await CheckPolicyAsync(verdict, scope, ct).ConfigureAwait(false) is { } denied)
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

            return await CheckResourceAsync(message, scope, ct).ConfigureAwait(false);
        }
        catch (DispatchFailedException ex)
        {
            return Failure.From(ex.Problem);
        }
    }

    private async ValueTask<Failure?> CheckPolicyAsync(Verdict verdict, DispatchScope scope, CancellationToken ct) =>
        verdict == Verdict.PolicyRequired ? await Gate.EvaluatePolicyAsync(Descriptor, scope, ct).ConfigureAwait(false) : null;

    private async ValueTask<Failure?> CheckResourceAsync(TMessage message, DispatchScope scope, CancellationToken ct)
    {
        if (!Descriptor.HasResourceAuthorizer)
        {
            return null;
        }

        var authorization = await AuthorizeResourceAsync(message, scope.Accessor.Current, scope, ct).ConfigureAwait(false);
        return authorization switch
        {
            AuthorizationOutcome.Allow => null,
            AuthorizationOutcome.NotFound => new Failure(FailureKind.NotFound, "resource-not-found", "The resource does not exist."),
            _ => Gate.Reported(new Failure(FailureKind.Denied, "resource-denied", "The caller may not use this resource."), Descriptor.Id, scope),
        };
    }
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
public abstract class Route<TMessage, TResult> : Route<TMessage>, IPipeline<TMessage, TResult>, IRouteInvoker<TResult>
    where TMessage : IMessage
{
    /// <summary>Creates the route. Called by generated code.</summary>
    /// <param name="descriptor">The static facts about the route.</param>
    protected Route(RouteDescriptor descriptor)
        : base(descriptor)
    {
    }

    /// <inheritdoc />
    public abstract ValueTask<TResult> InvokeStage(int stage, TMessage message, DispatchScope scope, CancellationToken ct);

    ValueTask<Outcome<TResult>> IRouteInvoker<TResult>.RunAsync(IMessage message, DispatchScope scope, CancellationToken ct) =>
        RunAsync((TMessage)message, scope, ct);

    // Not async: a dispatch that completes synchronously, which is the common case, never enters a state machine.
    // Every path ends in Finish exactly once (here, in the catch, or in AwaitAsync). A synchronous exception is returned as a
    // faulted ValueTask, as an async method would, so TrySendAsync can map it instead of throwing from the call.
    private ValueTask<Outcome<TResult>> RunAsync(TMessage message, DispatchScope scope, CancellationToken ct)
    {
        var observation = scope.Telemetry.Begin(Descriptor);
        var entered = false;
        ValueTask<Outcome<TResult>> pending;
        try
        {
            pending = GateAndExecute(message, scope, ct, ref entered);
        }
        catch (Exception ex)
        {
            Finish(scope, observation, entered, Outcomes.ForThrown(ex, ct));
            return ValueTask.FromException<Outcome<TResult>>(ex);
        }

        if (!pending.IsCompletedSuccessfully)
        {
            return AwaitAsync(pending, scope, observation, entered, ct);
        }

        var outcome = pending.Result;
        Finish(scope, observation, entered, Outcomes.For(outcome.Failure?.Kind));
        return new(outcome);
    }

    private async ValueTask<Outcome<TResult>> AwaitAsync(
        ValueTask<Outcome<TResult>> pending,
        DispatchScope scope,
        SinewTelemetry.Observation observation,
        bool entered,
        CancellationToken ct)
    {
        var outcomeTag = Outcomes.Error;
        try
        {
            var outcome = await pending.ConfigureAwait(false);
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
            Finish(scope, observation, entered, outcomeTag);
        }
    }

    private void Finish(DispatchScope scope, in SinewTelemetry.Observation observation, bool entered, string outcomeTag)
    {
        if (entered)
        {
            scope.ExitDispatch();
        }

        scope.Telemetry.End(observation, Descriptor, outcomeTag);
    }

    private ValueTask<Outcome<TResult>> GateAndExecute(TMessage message, DispatchScope scope, CancellationToken ct, ref bool entered)
    {
        var verdict = Gate.Evaluate(Descriptor, scope, ct);
        if (verdict.IsAdmissionRejection())
        {
            return new(Outcome<TResult>.Fail(Gate.FailureFor(verdict, Descriptor, scope)));
        }

        scope.EnterDispatch();
        entered = true;

        if (!verdict.Permits())
        {
            return new(Outcome<TResult>.Fail(Gate.FailureFor(verdict, Descriptor, scope)));
        }

        return verdict == Verdict.Allowed && !Descriptor.HasValidation && !Descriptor.HasResourceAuthorizer
            ? ExecuteAsync(message, scope, ct)
            : CheckAndExecuteAsync(verdict, message, scope, ct);
    }

    private async ValueTask<Outcome<TResult>> CheckAndExecuteAsync(Verdict verdict, TMessage message, DispatchScope scope, CancellationToken ct) =>
        await CheckPreconditionsAsync(verdict, message, scope, ct).ConfigureAwait(false) is { } failure
            ? Outcome<TResult>.Fail(failure)
            : await ExecuteAsync(message, scope, ct).ConfigureAwait(false);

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
