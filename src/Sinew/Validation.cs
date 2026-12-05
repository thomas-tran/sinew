using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew;

/// <summary>The result of validating a message.</summary>
public readonly struct ValidationResult
{
    private ValidationResult(IReadOnlyDictionary<string, string[]>? errors) => Errors = errors;

    /// <summary><see langword="true"/> when the message passed validation.</summary>
    public bool IsValid => Errors is null;

    /// <summary>Errors by field name, or <see langword="null"/> when valid. Use an empty key for errors that belong to the message as a whole.</summary>
    public IReadOnlyDictionary<string, string[]>? Errors { get; }

    /// <summary>The message is valid.</summary>
    public static ValidationResult Valid => default;

    /// <summary>The message is invalid.</summary>
    /// <param name="field">The field the error belongs to, or an empty string for the whole message.</param>
    /// <param name="error">What is wrong and how to fix it.</param>
    public static ValidationResult Invalid(string field, string error)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(error);
        return new(new Dictionary<string, string[]> { [field] = [error] });
    }

    /// <summary>The message is invalid.</summary>
    /// <param name="errors">Errors by field name. Must not be empty.</param>
    public static ValidationResult Invalid(IReadOnlyDictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (errors.Count == 0)
        {
            throw new ArgumentException("An invalid result needs at least one error.", nameof(errors));
        }

        return new(errors);
    }
}

/// <summary>Validates a message before any behavior or handler runs. All validators of a message run in a stable order until one fails.</summary>
/// <typeparam name="TMessage">The message type.</typeparam>
public interface IValidator<in TMessage>
    where TMessage : IMessage
{
    /// <summary>Validates <paramref name="message"/>.</summary>
    /// <param name="message">The message.</param>
    /// <param name="ct">Cancellation.</param>
    ValueTask<ValidationResult> ValidateAsync(TMessage message, CancellationToken ct);
}
