using System.Collections.Concurrent;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;

namespace Sinew.AspNetCore;

/// <summary>
/// Says once per policy that its authentication schemes are not applied. A handler is reached from queues and jobs too, where there is
/// no request to authenticate, so the policy only sees the caller that already exists; the endpoint has to demand the scheme.
/// </summary>
internal sealed class PolicySchemeWarning(IAuthorizationPolicyProvider policies, ILogger<PolicySchemeWarning> logger)
{
    private readonly ConcurrentDictionary<string, bool> _checked = new();

    public async ValueTask CheckAsync(string policy)
    {
        if (!_checked.TryAdd(policy, true))
        {
            return;
        }

        if (await policies.GetPolicyAsync(policy).ConfigureAwait(false) is { AuthenticationSchemes.Count: > 0 })
        {
            logger.PolicySchemesIgnored(policy);
        }
    }
}
