using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew;

/// <summary>Why a dispatch did not produce a result. These are expected outcomes, not bugs.</summary>
public enum FailureKind
{
    /// <summary>The work was refused before it started, for example because the caller's deadline had passed.</summary>
    Shed = 0,

    /// <summary>The caller is not allowed to run this route or touch this resource.</summary>
    Denied = 1,

    /// <summary>The message failed validation.</summary>
    Invalid = 2,

    /// <summary>The route or the resource does not exist, or the caller may not know that it does.</summary>
    NotFound = 3,

    /// <summary>The call conflicts with current state.</summary>
    Conflict = 4,

    /// <summary>An unexpected error. <see cref="DispatchProblem.Code"/> says which.</summary>
    Error = 5,
}

/// <summary>A failure description shaped like RFC 9457 problem details, without a dependency on ASP.NET Core.</summary>
public sealed class DispatchProblem
{
    /// <summary>Creates a problem.</summary>
    /// <param name="kind">The kind of failure.</param>
    /// <param name="code">A stable, machine-readable code such as <c>no-caller-context</c>.</param>
    /// <param name="detail">A human-readable explanation that does not contain secrets or personal data.</param>
    /// <param name="errors">Per-field validation errors, for <see cref="FailureKind.Invalid"/>.</param>
    public DispatchProblem(FailureKind kind, string code, string? detail = null, IReadOnlyDictionary<string, string[]>? errors = null)
    {
        Kind = kind;
        Code = code ?? throw new ArgumentNullException(nameof(code));
        Detail = detail;
        Errors = errors;
    }

    /// <summary>The kind of failure.</summary>
    public FailureKind Kind { get; }

    /// <summary>The HTTP status code that best matches <see cref="Kind"/>.</summary>
    public int Status => Kind switch
    {
        FailureKind.Shed => 429,
        FailureKind.Denied => 403,
        FailureKind.Invalid => 400,
        FailureKind.NotFound => 404,
        FailureKind.Conflict => 409,
        _ => 500,
    };

    /// <summary>A stable, machine-readable code.</summary>
    public string Code { get; }

    /// <summary>A human-readable explanation, or <see langword="null"/>.</summary>
    public string? Detail { get; }

    /// <summary>Per-field validation errors, or <see langword="null"/>.</summary>
    public IReadOnlyDictionary<string, string[]>? Errors { get; }
}

/// <summary>The outcome of <c>TrySendAsync</c>: a value, or an expected failure.</summary>
/// <typeparam name="T">The result type.</typeparam>
public readonly struct DispatchResult<T>
{
    private readonly T? _value;
    private readonly FailureKind? _failure;
    private readonly string? _code;
    private readonly string? _detail;
    private readonly IReadOnlyDictionary<string, string[]>? _errors;

    internal DispatchResult(T? value)
    {
        _value = value;
        _failure = null;
        _code = null;
        _detail = null;
        _errors = null;
    }

    internal DispatchResult(FailureKind failure, string code, string? detail, IReadOnlyDictionary<string, string[]>? errors)
    {
        _value = default;
        _failure = failure;
        _code = code;
        _detail = detail;
        _errors = errors;
    }

    /// <summary><see langword="true"/> when the call produced a value.</summary>
    public bool IsSuccess => _failure is null;

    /// <summary>The value. Only meaningful when <see cref="IsSuccess"/> is <see langword="true"/>.</summary>
    public T? Value => _value;

    /// <summary>Why the call failed, or <see langword="null"/> on success.</summary>
    public FailureKind? Failure => _failure;

    /// <summary>
    /// The problem, or <see langword="null"/> on success. Built on each access, so a caller that only reads
    /// <see cref="Failure"/> allocates nothing.
    /// </summary>
    public DispatchProblem? Problem => _failure is { } kind ? new DispatchProblem(kind, _code!, _detail, _errors) : null;
}

/// <summary>Thrown by <c>SendAsync</c> for an expected failure. <c>TrySendAsync</c> returns the same information as a value.</summary>
public sealed class DispatchFailedException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="problem">The failure.</param>
    public DispatchFailedException(DispatchProblem problem)
        : base(CreateMessage(problem))
    {
        Problem = problem;
    }

    /// <summary>The kind of failure.</summary>
    public FailureKind Kind => Problem.Kind;

    /// <summary>The failure description.</summary>
    public DispatchProblem Problem { get; }

    private static string CreateMessage(DispatchProblem problem)
    {
        if (problem is null)
        {
            throw new ArgumentNullException(nameof(problem));
        }

        return problem.Detail is null
            ? $"Dispatch failed: {problem.Kind} ({problem.Code})."
            : $"Dispatch failed: {problem.Kind} ({problem.Code}): {problem.Detail}";
    }
}

/// <summary>
/// Dispatches messages to their handlers. One instance per DI scope; every dispatch carries the scope's caller
/// context, and a dispatch in a scope with no caller is denied.
/// </summary>
public interface IDispatcher
{
    /// <summary>Sends a command and returns its result. Throws <see cref="DispatchFailedException"/> for expected failures.</summary>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="command">The command.</param>
    /// <param name="ct">Cancellation.</param>
    ValueTask<TResult> SendAsync<TResult>(ICommand<TResult> command, CancellationToken ct = default);

    /// <summary>Sends a command that returns nothing. Throws <see cref="DispatchFailedException"/> for expected failures.</summary>
    /// <param name="command">The command.</param>
    /// <param name="ct">Cancellation.</param>
    ValueTask SendAsync(ICommand command, CancellationToken ct = default);

    /// <summary>Sends a query and returns its result. Throws <see cref="DispatchFailedException"/> for expected failures.</summary>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="query">The query.</param>
    /// <param name="ct">Cancellation.</param>
    ValueTask<TResult> SendAsync<TResult>(IQuery<TResult> query, CancellationToken ct = default);

    /// <summary>Sends a command and returns expected failures as a value. Handler exceptions become <see cref="FailureKind.Error"/>.</summary>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="command">The command.</param>
    /// <param name="ct">Cancellation. Cancellation is never mapped to a failure.</param>
    ValueTask<DispatchResult<TResult>> TrySendAsync<TResult>(ICommand<TResult> command, CancellationToken ct = default);

    /// <summary>Sends a command that returns nothing and returns expected failures as a value.</summary>
    /// <param name="command">The command.</param>
    /// <param name="ct">Cancellation. Cancellation is never mapped to a failure.</param>
    ValueTask<DispatchResult<Unit>> TrySendAsync(ICommand command, CancellationToken ct = default);

    /// <summary>Sends a query and returns expected failures as a value.</summary>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="query">The query.</param>
    /// <param name="ct">Cancellation. Cancellation is never mapped to a failure.</param>
    ValueTask<DispatchResult<TResult>> TrySendAsync<TResult>(IQuery<TResult> query, CancellationToken ct = default);

    /// <summary>
    /// Sends a stream query and returns its items. Returns at once; nothing runs until the caller enumerates. Admission, access,
    /// validation, resource authorization and before hooks run once before the first item and throw <see cref="DispatchFailedException"/>
    /// from the first <c>MoveNextAsync</c> when they refuse.
    /// </summary>
    /// <typeparam name="TItem">The item type.</typeparam>
    /// <param name="query">The stream query.</param>
    /// <param name="ct">Cancellation. Combine with <c>WithCancellation</c> on the enumerator.</param>
    IAsyncEnumerable<TItem> StreamAsync<TItem>(IStreamQuery<TItem> query, CancellationToken ct = default);

    /// <summary>Publishes an event to its in-process handlers. An event with no handlers completes without running anything, but a dispatch still needs a caller and is denied without one.</summary>
    /// <typeparam name="TEvent">The event type.</typeparam>
    /// <param name="evt">The event.</param>
    /// <param name="ct">Cancellation.</param>
    ValueTask PublishAsync<TEvent>(TEvent evt, CancellationToken ct = default)
        where TEvent : IEvent;
}
