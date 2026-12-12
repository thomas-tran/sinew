using System.Collections.Generic;
using System.Security.Claims;

namespace Sinew.AspNetCore;

/// <summary>
/// The claims of the verified identities of a request, with the claim types that identity uses for its name and its roles.
/// A policy evaluated later sees the same <c>Identity.Name</c> and <c>IsInRole</c> as the application's own authentication
/// produced, which differ from the defaults when the JWT handler does not map inbound claims.
/// </summary>
internal sealed class VerifiedClaims(string nameClaimType, string roleClaimType) : List<Claim>
{
    public string NameClaimType { get; } = nameClaimType;

    public string RoleClaimType { get; } = roleClaimType;
}
