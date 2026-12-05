using System.Collections.Generic;

namespace Sinew.Infrastructure;

/// <summary>An expected failure, carried as a value through the pipeline stages.</summary>
internal readonly record struct Failure(
    FailureKind Kind,
    string Code,
    string? Detail = null,
    IReadOnlyDictionary<string, string[]>? Errors = null)
{
    public static Failure From(DispatchProblem problem) => new(problem.Kind, problem.Code, problem.Detail, problem.Errors);

    public DispatchProblem ToProblem() => new(Kind, Code, Detail, Errors);

    public DispatchFailedException ToException() => new(ToProblem());
}

/// <summary>The result of running a route: a value or a <see cref="Failure"/>. A struct, so success allocates nothing.</summary>
internal readonly struct Outcome<T>
{
    private Outcome(T? value, Failure? failure)
    {
        Value = value;
        Failure = failure;
    }

    public T? Value { get; }

    public Failure? Failure { get; }

    public static Outcome<T> Success(T value) => new(value, null);

    public static Outcome<T> Fail(Failure failure) => new(default, failure);

    public T Unwrap() => Failure is { } failure ? throw failure.ToException() : Value!;

    public DispatchResult<T> ToResult() =>
        Failure is { } failure
            ? new DispatchResult<T>(failure.Kind, failure.Code, failure.Detail, failure.Errors)
            : new DispatchResult<T>(Value);
}
