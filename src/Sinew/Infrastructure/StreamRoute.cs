using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Infrastructure;

/// <summary>Lets the dispatcher run a stream route knowing only its item type.</summary>
internal interface IStreamRouteInvoker<TItem>
{
    IAsyncEnumerable<TItem> Stream(IMessage message, DispatchScope scope, CancellationToken ct);
}

/// <summary>
/// The fixed pipeline of a stream query route: admission, access, validation and resource authorization once before the
/// first item, then the behaviors, before hooks, handler and finally hooks that the generator emits.
/// </summary>
/// <typeparam name="TQuery">The stream query type.</typeparam>
/// <typeparam name="TItem">The item type.</typeparam>
/// <remarks>
/// Every failure surfaces from the first <c>MoveNextAsync</c>, never from <c>StreamAsync</c> itself, because nothing runs until
/// the caller enumerates. The dispatch counts as in flight, and its activity stays open, until the stream ends, fails or is disposed.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class StreamRoute<TQuery, TItem> : Route<TQuery>, IStreamRouteInvoker<TItem>
    where TQuery : IStreamQuery<TItem>
{
    /// <summary>Creates the route. Called by generated code.</summary>
    /// <param name="descriptor">The static facts about the route.</param>
    protected StreamRoute(RouteDescriptor descriptor)
        : base(descriptor)
    {
    }

    /// <summary>Runs behavior <paramref name="stage"/>, or the before hooks, handler and finally hooks when the stages are exhausted.</summary>
    /// <param name="stage">The stage index.</param>
    /// <param name="query">The query.</param>
    /// <param name="scope">The dispatch scope.</param>
    /// <param name="ct">Cancellation.</param>
    public abstract IAsyncEnumerable<TItem> InvokeStage(int stage, TQuery query, DispatchScope scope, CancellationToken ct);

    IAsyncEnumerable<TItem> IStreamRouteInvoker<TItem>.Stream(IMessage message, DispatchScope scope, CancellationToken ct) =>
        RunAsync((TQuery)message, scope, ct);

    // An iterator cannot yield inside a try that has a catch, so the two places that can throw (setup and MoveNextAsync) each
    // catch on their own to record the outcome, and the yield sits between them. The finally block runs on normal end, on
    // failure and when the caller disposes early, so the depth and the telemetry are released exactly once on every path.
    private async IAsyncEnumerable<TItem> RunAsync(TQuery query, DispatchScope scope, [EnumeratorCancellation] CancellationToken ct)
    {
        var observation = scope.Telemetry.Begin(Descriptor);
        var entered = false;
        var outcome = Outcomes.Error;
        IAsyncEnumerator<TItem>? items = null;
        try
        {
            try
            {
                var verdict = Gate.Evaluate(Descriptor, scope, ct);
                if (verdict.IsAdmissionRejection())
                {
                    throw Gate.FailureFor(verdict, Descriptor, scope).ToException();
                }

                scope.EnterDispatch();
                entered = true;

                if (!verdict.Permits())
                {
                    throw Gate.FailureFor(verdict, Descriptor, scope).ToException();
                }

                if ((verdict == Verdict.PolicyRequired || Descriptor.HasValidation || Descriptor.HasResourceAuthorizer)
                    && await CheckPreconditionsAsync(verdict, query, scope, ct).ConfigureAwait(false) is { } failure)
                {
                    throw failure.ToException();
                }

                items = InvokeStage(0, query, scope, ct).GetAsyncEnumerator(ct);
            }
            catch (Exception ex)
            {
                outcome = Outcomes.ForThrown(ex, ct);
                throw;
            }

            while (true)
            {
                bool more;
                try
                {
                    more = await items.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    outcome = Outcomes.ForThrown(ex, ct);
                    throw;
                }

                if (!more)
                {
                    outcome = Outcomes.Success;
                    yield break;
                }

                yield return items.Current;
            }
        }
        finally
        {
            try
            {
                if (items is not null)
                {
                    await items.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                if (entered)
                {
                    scope.ExitDispatch();
                }

                // An enumerator abandoned before its end is neither a failure nor a success of the stream itself.
                scope.Telemetry.End(observation, Descriptor, outcome == Outcomes.Error && items is not null && ct.IsCancellationRequested ? Outcomes.Cancelled : outcome);
            }
        }
    }
}
