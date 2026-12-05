using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Infrastructure;

namespace Sinew;

/// <summary>Wraps the handler of a command or query. Call <see cref="Next{TMessage, TResult}.InvokeAsync"/> to continue.</summary>
/// <typeparam name="TMessage">The message type.</typeparam>
/// <typeparam name="TResult">The result type.</typeparam>
public interface IBehavior<TMessage, TResult>
    where TMessage : IMessage
{
    /// <summary>Handles <paramref name="message"/>, usually by calling <paramref name="next"/> once.</summary>
    /// <param name="message">The message.</param>
    /// <param name="next">The rest of the pipeline.</param>
    /// <param name="ct">Cancellation.</param>
    ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct);
}

/// <summary>Wraps the handler of a stream query. Applies to stream queries only, as <see cref="IBehavior{TMessage, TResult}"/> applies to commands and queries only.</summary>
/// <typeparam name="TQuery">The stream query type.</typeparam>
/// <typeparam name="TItem">The item type.</typeparam>
/// <remarks>
/// A behavior returns a sequence, so it may drop, add or change items. It runs when the caller starts enumerating, after
/// admission, access, validation and resource authorization. <c>next</c> allocates a delegate per stage; streams are long-lived
/// enough that this does not matter, which is why they do not use the allocation-free <see cref="Next{TMessage, TResult}"/>.
/// </remarks>
public interface IStreamBehavior<TQuery, TItem>
    where TQuery : IStreamQuery<TItem>
{
    /// <summary>Wraps the rest of the stream.</summary>
    /// <param name="query">The query; behaviors may substitute a different one.</param>
    /// <param name="next">The rest of the pipeline.</param>
    /// <param name="ct">Cancellation. Mark it <c>[EnumeratorCancellation]</c> in an iterator.</param>
    IAsyncEnumerable<TItem> HandleAsync(TQuery query, Func<TQuery, CancellationToken, IAsyncEnumerable<TItem>> next, CancellationToken ct);
}

/// <summary>The rest of a route's pipeline as seen by a behavior.</summary>
/// <typeparam name="TMessage">The message type.</typeparam>
/// <typeparam name="TResult">The result type.</typeparam>
/// <remarks>A struct over objects that already exist, so continuing the pipeline allocates nothing.</remarks>
public readonly struct Next<TMessage, TResult>
    where TMessage : IMessage
{
    private readonly IPipeline<TMessage, TResult>? _pipeline;
    private readonly DispatchScope? _scope;
    private readonly int _stage;

    /// <summary>Created by generated code.</summary>
    /// <param name="pipeline">The route.</param>
    /// <param name="scope">The dispatch scope.</param>
    /// <param name="stage">Index of the stage to run next.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Next(IPipeline<TMessage, TResult> pipeline, DispatchScope scope, int stage)
    {
        _pipeline = pipeline;
        _scope = scope;
        _stage = stage;
    }

    /// <summary>Runs the remaining behaviors and the handler.</summary>
    /// <param name="message">The message to pass on; behaviors may substitute a different one.</param>
    /// <param name="ct">Cancellation.</param>
    public ValueTask<TResult> InvokeAsync(TMessage message, CancellationToken ct) =>
        _pipeline is null
            ? throw new InvalidOperationException("Next was not created by Sinew. Only call Next that a behavior received.")
            : _pipeline.InvokeStage(_stage, message, _scope!, ct);
}

/// <summary>Runs the behavior chain of a route one stage at a time. Implemented by generated routes.</summary>
/// <typeparam name="TMessage">The message type.</typeparam>
/// <typeparam name="TResult">The result type.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IPipeline<TMessage, TResult>
    where TMessage : IMessage
{
    /// <summary>Runs behavior <paramref name="stage"/>, or the handler when the stages are exhausted.</summary>
    /// <param name="stage">The stage index.</param>
    /// <param name="message">The message.</param>
    /// <param name="scope">The dispatch scope.</param>
    /// <param name="ct">Cancellation.</param>
    ValueTask<TResult> InvokeStage(int stage, TMessage message, DispatchScope scope, CancellationToken ct);
}

/// <summary>What a before hook decided.</summary>
public readonly struct HookResult
{
    internal HookResult(HookKind kind, object? result, string? detail, IReadOnlyDictionary<string, string[]>? errors)
    {
        Kind = kind;
        Result = result;
        Detail = detail;
        Errors = errors;
    }

    internal HookKind Kind { get; }

    internal object? Result { get; }

    internal string? Detail { get; }

    internal IReadOnlyDictionary<string, string[]>? Errors { get; }

    /// <summary>Run the handler.</summary>
    public static HookResult Continue => default;

    /// <summary>Skip the handler and return <paramref name="result"/>, which must be of the route's result type.</summary>
    /// <param name="result">The result to return. Pass <see langword="null"/> for a command that returns nothing.</param>
    public static HookResult Stop(object? result) => new(HookKind.Stop, result, null, null);

    /// <summary>Fail with <see cref="FailureKind.NotFound"/>.</summary>
    /// <param name="detail">What was not found.</param>
    public static HookResult NotFound(string detail) => new(HookKind.NotFound, null, detail, null);

    /// <summary>Fail with <see cref="FailureKind.Invalid"/>.</summary>
    /// <param name="detail">What is invalid.</param>
    public static HookResult Invalid(string detail) => new(HookKind.Invalid, null, detail, null);

    /// <summary>Fail with <see cref="FailureKind.Invalid"/> and per-field errors.</summary>
    /// <param name="errors">Errors by field name.</param>
    public static HookResult Invalid(IReadOnlyDictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        return new(HookKind.Invalid, null, null, errors);
    }

    /// <summary>Fail with <see cref="FailureKind.Denied"/>.</summary>
    /// <param name="detail">Why the caller may not proceed.</param>
    public static HookResult Forbidden(string detail) => new(HookKind.Forbidden, null, detail, null);
}

internal enum HookKind
{
    Continue = 0,
    Stop,
    NotFound,
    Invalid,
    Forbidden,
}

/// <summary>Runs before the handler of a command or query, inside the behaviors.</summary>
/// <typeparam name="TMessage">The message type.</typeparam>
public interface IBeforeHandler<in TMessage>
    where TMessage : IMessage
{
    /// <summary>Decides whether the handler runs.</summary>
    /// <param name="message">The message.</param>
    /// <param name="ct">Cancellation.</param>
    ValueTask<HookResult> BeforeAsync(TMessage message, CancellationToken ct);
}

/// <summary>Runs after the handler succeeded. An exception fails the dispatch.</summary>
/// <typeparam name="TMessage">The message type.</typeparam>
/// <typeparam name="TResult">The result type.</typeparam>
public interface IAfterHandler<in TMessage, in TResult>
    where TMessage : IMessage
{
    /// <summary>Observes the handler's result.</summary>
    /// <param name="message">The message.</param>
    /// <param name="result">The handler's result.</param>
    /// <param name="ct">Cancellation.</param>
    ValueTask AfterAsync(TMessage message, TResult result, CancellationToken ct);
}

/// <summary>Always runs last, with the exception that ended the dispatch or <see langword="null"/>. Its own failures are logged, never rethrown.</summary>
/// <typeparam name="TMessage">The message type.</typeparam>
public interface IFinallyHandler<in TMessage>
    where TMessage : IMessage
{
    /// <summary>Cleans up after a dispatch.</summary>
    /// <param name="message">The message.</param>
    /// <param name="exception">The exception that ended the dispatch, or <see langword="null"/>.</param>
    /// <param name="ct">Never cancelled, even when the caller cancelled the dispatch, because cleanup must still run. Bound long cleanup with your own timeout.</param>
    ValueTask FinallyAsync(TMessage message, Exception? exception, CancellationToken ct);
}
