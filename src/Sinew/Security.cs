using System.Threading;
using System.Threading.Tasks;

namespace Sinew;

/// <summary>The result of evaluating an access policy.</summary>
public readonly struct AccessDecision
{
    private AccessDecision(bool allowed, string? reason)
    {
        Allowed = allowed;
        Reason = reason;
    }

    /// <summary><see langword="true"/> if the caller satisfies the policy.</summary>
    public bool Allowed { get; }

    /// <summary>Why access was denied, for audit and diagnostics. Never shown to callers verbatim.</summary>
    public string? Reason { get; }

    /// <summary>The caller satisfies the policy.</summary>
    public static AccessDecision Allow => new(true, null);

    /// <summary>The caller does not satisfy the policy.</summary>
    /// <param name="reason">A short reason for audit.</param>
    public static AccessDecision Deny(string reason) => new(false, reason);
}

/// <summary>
/// Evaluates the named policy of an <see cref="AccessAttribute"/>. Register one implementation; the ASP.NET Core
/// package supplies an adapter over <c>IAuthorizationService</c>. Without one, every route that names a policy denies:
/// a missing evaluator never allows.
/// </summary>
public interface IAccessPolicyEvaluator
{
    /// <summary>Evaluates <paramref name="policy"/> for <paramref name="caller"/>.</summary>
    /// <param name="policy">The policy name from <see cref="AccessAttribute.Policy"/>.</param>
    /// <param name="caller">The caller.</param>
    /// <param name="ct">Cancellation.</param>
    ValueTask<AccessDecision> EvaluateAsync(string policy, ICallerContext caller, CancellationToken ct);
}

/// <summary>The outcome of a resource authorization check.</summary>
public enum AuthorizationOutcome
{
    /// <summary>The caller may not use the resource. Maps to <see cref="FailureKind.Denied"/>. It is the zero value so that an uninitialised outcome fails closed.</summary>
    Deny = 0,

    /// <summary>The caller may use the resource.</summary>
    Allow = 1,

    /// <summary>The resource does not exist for this caller. Maps to <see cref="FailureKind.NotFound"/>; use it for "own resource" checks so the response does not reveal that the resource exists.</summary>
    NotFound = 2,
}

/// <summary>Data-dependent authorization, such as ownership. Runs after validation, so it sees a valid message.</summary>
/// <typeparam name="TMessage">The message type.</typeparam>
public interface IResourceAuthorizer<in TMessage>
    where TMessage : IMessage
{
    /// <summary>Decides whether <paramref name="caller"/> may use the resource that <paramref name="message"/> refers to.</summary>
    /// <param name="message">The validated message.</param>
    /// <param name="caller">The caller.</param>
    /// <param name="ct">Cancellation.</param>
    ValueTask<AuthorizationOutcome> AuthorizeAsync(TMessage message, ICallerContext caller, CancellationToken ct);
}
