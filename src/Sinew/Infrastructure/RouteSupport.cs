using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.ComponentModel;
using System.Threading.Tasks;

namespace Sinew.Infrastructure;

/// <summary>Helpers that generated routes call. Not for direct use.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class RouteSupport
{
    /// <summary>
    /// Applies a before hook's decision: returns <see langword="true"/> to stop with <paramref name="result"/>,
    /// <see langword="false"/> to continue, and throws <see cref="DispatchFailedException"/> for a failure.
    /// </summary>
    /// <typeparam name="TResult">The route result type.</typeparam>
    /// <param name="hook">The hook decision.</param>
    /// <param name="result">The result to return when stopping.</param>
    public static bool ShouldStop<TResult>(HookResult hook, out TResult? result)
    {
        result = default;
        switch (hook.Kind)
        {
            case HookKind.Continue:
                return false;
            case HookKind.Stop:
                result = StopResult<TResult>(hook.Result);
                return true;
            default:
                throw FailureOf(hook).ToException();
        }
    }

    /// <summary>
    /// Applies a before hook's decision on a stream: returns <see langword="true"/> to end the stream with no items,
    /// <see langword="false"/> to continue, and throws <see cref="DispatchFailedException"/> for a failure.
    /// </summary>
    /// <param name="hook">The hook decision.</param>
    /// <remarks>A stream has no single result for <see cref="HookResult.Stop(object?)"/> to return, so stopping ends it empty.</remarks>
    public static bool ShouldEndStream(HookResult hook) => hook.Kind switch
    {
        HookKind.Continue => false,
        HookKind.Stop => true,
        _ => throw FailureOf(hook).ToException(),
    };

    /// <summary>
    /// Runs <paramref name="cleanup"/> when <paramref name="source"/> ends: after the last item, after a failure (which it receives) or
    /// when the caller stops early. Not in the generated iterator itself because an iterator cannot yield inside a try that has a catch.
    /// </summary>
    /// <typeparam name="TItem">The item type.</typeparam>
    /// <param name="source">The sequence to guard.</param>
    /// <param name="cleanup">Runs once, last, with the exception that ended the sequence or <see langword="null"/>.</param>
    /// <param name="ct">Cancellation from the caller.</param>
    public static async IAsyncEnumerable<TItem> WithFinally<TItem>(
        IAsyncEnumerable<TItem> source,
        Func<Exception?, ValueTask> cleanup,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        Exception? failure = null;
        var items = source.GetAsyncEnumerator(ct);
        try
        {
            while (true)
            {
                bool more;
                try
                {
                    more = await items.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failure = ex;
                    throw;
                }

                if (!more)
                {
                    yield break;
                }

                yield return items.Current;
            }
        }
        finally
        {
            try
            {
                await items.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await cleanup(failure).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Converts a handler that returns nothing to the <see cref="Unit"/> result, without allocating when it completes synchronously.</summary>
    /// <param name="task">The handler task.</param>
    public static ValueTask<Unit> ToUnit(ValueTask task) =>
        task.IsCompletedSuccessfully ? default : AwaitAsync(task);

    private static async ValueTask<Unit> AwaitAsync(ValueTask task)
    {
        await task.ConfigureAwait(false);
        return default;
    }

    private static TResult? StopResult<TResult>(object? value) => value switch
    {
        TResult typed => typed,
        null when default(TResult) is null || typeof(TResult) == typeof(Unit) => default,
        _ => throw new InvalidOperationException(
            $"A before hook stopped with {value?.GetType().ToString() ?? "null"}, but the route returns {typeof(TResult)}. Pass a {typeof(TResult)} to HookResult.Stop."),
    };

    private static Failure FailureOf(HookResult hook) => hook.Kind switch
    {
        HookKind.NotFound => new Failure(FailureKind.NotFound, "not-found", hook.Detail),
        HookKind.Invalid => new Failure(FailureKind.Invalid, "invalid", hook.Detail, hook.Errors),
        _ => new Failure(FailureKind.Denied, "forbidden", hook.Detail),
    };
}
