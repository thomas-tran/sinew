using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;

namespace Sinew.AspNetCore;

/// <summary>
/// Evaluates the policy of <see cref="AccessAttribute"/> with <see cref="IAuthorizationService"/>, so the policy
/// handlers and requirements an application already has keep working.
/// </summary>
internal sealed class AuthorizationPolicyEvaluator(
    IAuthorizationService authorization, ILogger<AuthorizationPolicyEvaluator> logger, PolicySchemeWarning? schemes = null)
    : IAccessPolicyEvaluator
{
    private const string AuthenticationType = "Sinew";

    public async ValueTask<AccessDecision> EvaluateAsync(string policy, ICallerContext caller, CancellationToken ct)
    {
        try
        {
            if (schemes is not null)
            {
                await schemes.CheckAsync(policy).ConfigureAwait(false);
            }

            // The principal is rebuilt from the caller's claims, not taken from HttpContext.User, so a policy sees
            // the same identity whichever entry adapter created the caller.
            var principal = new ClaimsPrincipal(Identity(caller));
            var result = await authorization.AuthorizeAsync(principal, resource: null, policy).ConfigureAwait(false);
            return result.Succeeded ? AccessDecision.Allow : AccessDecision.Deny(DenyReason(result));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A broken policy store or an unknown policy name must deny, never allow and never become a 500.
            logger.PolicyEvaluationFailed(policy, ex);
            return AccessDecision.Deny("policy-error");
        }
    }

    private static ClaimsIdentity Identity(ICallerContext caller) => caller.Claims is VerifiedClaims verified
        ? new ClaimsIdentity(verified, AuthenticationType, verified.NameClaimType, verified.RoleClaimType)
        : new ClaimsIdentity(caller.Claims, AuthenticationType);

    private static string DenyReason(AuthorizationResult result) =>
        result.Failure?.FailureReasons.FirstOrDefault()?.Message ?? "policy-denied";
}
