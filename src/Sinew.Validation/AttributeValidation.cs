using System;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Validation;

// ASP0029 marks the Microsoft.Extensions.Validation resolver API as experimental on .NET 10. This is the only file in Sinew that
// touches it, so the suppression is scoped to the file; it is not repeated in user code (see buildTransitive/Sinew.Validation.props
// for the one diagnostic a message marked [ValidatableType] needs). On .NET 11 the API is stable and the pragma does nothing.
#pragma warning disable ASP0029

namespace Sinew.Validation;

/// <summary>
/// Runs <c>Microsoft.Extensions.Validation</c> over a message and turns the result into a Sinew <see cref="Sinew.ValidationResult"/>.
/// Used through <see cref="AttributeValidator{TMessage}"/>; it has no members of its own.
/// </summary>
public sealed class AttributeValidationEngine
{
    private readonly ValidationOptions _options;
    private readonly IServiceProvider _services;

    internal AttributeValidationEngine(IOptions<ValidationOptions> options, IServiceProvider services)
    {
        _options = options.Value;
        _services = services;
    }

    internal async ValueTask<Sinew.ValidationResult> ValidateAsync(object message, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // A message without validation metadata fails instead of passing: silently skipping rules is how invalid data reaches a handler.
        if (!_options.TryGetValidatableTypeInfo(message.GetType(), out var info))
        {
            throw new InvalidOperationException(
                $"No validation metadata for {message.GetType().FullName}. Mark the message with [ValidatableType] (namespace Microsoft.Extensions.Validation) and call services.AddValidation() in the project that declares it, so the Microsoft.Extensions.Validation source generator covers it.");
        }

        var context = CreateContext(message);
        await info.ValidateAsync(message, context, ct).ConfigureAwait(false);

        return ToResult(context);
    }

#if NET11_0_OR_GREATER
    // .NET 11 reports a ValidationError per failure; Sinew keeps the messages by field.
    private static Sinew.ValidationResult ToResult(ValidateContext context)
    {
        var errors = context.ValidationErrors;
        return errors is null || errors.Count == 0
            ? Sinew.ValidationResult.Valid
            : Sinew.ValidationResult.Invalid(errors.ToDictionary(pair => pair.Key, pair => pair.Value.Select(e => e.ErrorMessage).ToArray(), StringComparer.Ordinal));
    }
#else
    private static Sinew.ValidationResult ToResult(ValidateContext context)
    {
        var errors = context.ValidationErrors;
        return errors is null || errors.Count == 0 ? Sinew.ValidationResult.Valid : Sinew.ValidationResult.Invalid(errors);
    }
#endif

    // The two target frameworks shape the context differently: .NET 10 takes a DataAnnotations ValidationContext, .NET 11 the service provider.
    private ValidateContext CreateContext(object message) =>
#if NET11_0_OR_GREATER
        new() { ValidationOptions = _options, ServiceProvider = _services };
#else
        new() { ValidationOptions = _options, ValidationContext = new ValidationContext(message, message.GetType().Name, _services, null) };
#endif
}

/// <summary>
/// Validates a message with its DataAnnotations attributes, through <c>Microsoft.Extensions.Validation</c>, before any behavior or
/// handler runs. Derive one class per message type; Sinew finds it like any other <see cref="IValidator{TMessage}"/>.
/// The message type needs <c>[ValidatableType]</c>, and the project that declares it must call <c>services.AddValidation()</c>.
/// </summary>
/// <typeparam name="TMessage">The message type.</typeparam>
public abstract class AttributeValidator<TMessage> : IValidator<TMessage>
    where TMessage : IMessage
{
    private readonly AttributeValidationEngine _engine;

    /// <summary>Creates the validator.</summary>
    /// <param name="engine">The engine, injected by the container.</param>
    protected AttributeValidator(AttributeValidationEngine engine) => _engine = engine ?? throw new ArgumentNullException(nameof(engine));

    /// <inheritdoc />
    public ValueTask<Sinew.ValidationResult> ValidateAsync(TMessage message, CancellationToken ct) => _engine.ValidateAsync(message, ct);
}

/// <summary>Registers attribute validation.</summary>
public static class ValidationServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="AttributeValidationEngine"/>. Call <c>services.AddValidation()</c> from the project that declares the
    /// messages as well: its source generator hooks that call, so it cannot be made on your behalf from this package.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddSinewAttributeValidation(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions();
        // A factory, because the constructor is internal: its parameter types come from the experimental API.
        services.TryAddScoped(static sp => new AttributeValidationEngine(sp.GetRequiredService<IOptions<ValidationOptions>>(), sp));
        return services;
    }
}
