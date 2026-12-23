using System;
using System.Collections.Generic;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.AspNetCore;

/// <summary>
/// Builds the <see cref="ICallerContext"/> for an HTTP request from the principal that ASP.NET Core authentication
/// verified. Nothing else about the request (headers, body, route values) can establish identity.
/// </summary>
internal static class HttpCaller
{
    // Order matters: client_id is the OAuth claim, azp the OpenID Connect and Entra v2 one, appid Entra v1.
    private static readonly string[] ClientIdClaims = ["client_id", "azp", "appid"];

    /// <summary><see langword="true"/> when authentication verified at least one identity of the principal.</summary>
    public static bool IsAuthenticated(ClaimsPrincipal user)
    {
        foreach (var identity in user.Identities)
        {
            if (identity.IsAuthenticated)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The caller of a request, for every endpoint: one that Sinew mapped and one covered by <c>UseSinewCaller</c>.</summary>
    public static CallerContext? From(HttpContext context, string routeId) => From(
        context.User,
        RequestDeadline.From(context, context.RequestServices.GetRequiredService<TimeProvider>()),
        context.RequestServices.GetService<EntraAppOnlyPolicy>(),
        routeId);

    /// <summary>
    /// Returns <see langword="null"/> when the request has no caller: not authenticated, or authenticated with a token
    /// that names neither a user nor a client. Fails closed, so the dispatcher denies the route.
    /// </summary>
    public static CallerContext? From(ClaimsPrincipal user, DateTimeOffset? deadline, EntraAppOnlyPolicy? entra = null, string routeId = "")
    {
        var claims = VerifiedClaimsOf(user);
        if (claims.Count == 0)
        {
            return null;
        }

        // Before the ordinary mapping: an Entra app-only token usually has a subject, which would otherwise make it a user.
        if (entra is not null && entra.TryMap(claims, routeId, deadline, out var appOnly))
        {
            return appOnly;
        }

        var subject = First(claims, ClaimNames.Subject, ClaimTypes.NameIdentifier);
        return subject is not null && !IsApplicationToken(claims)
            ? UserCaller(claims, subject, deadline)
            : ServiceCaller(claims, subject, deadline);
    }

    // A token with a user subject is a user token, unless it says it is an application token: Entra gives application
    // tokens a subject too (the service principal), which must not be mistaken for a person.
    private static bool IsApplicationToken(List<Claim> claims) =>
        string.Equals(First(claims, ClaimNames.IdentityType), ClaimNames.ApplicationToken, StringComparison.OrdinalIgnoreCase);

    private static CallerContext UserCaller(List<Claim> claims, string subject, DateTimeOffset? deadline) =>
        CallerContext.Create(CallerKind.User, "http", userId: subject, deadline: deadline, claims: claims);

    private static CallerContext? ServiceCaller(List<Claim> claims, string? subject, DateTimeOffset? deadline)
    {
        var clientId = First(claims, ClientIdClaims) ?? subject;
        return clientId is null
            ? null
            : CallerContext.Create(CallerKind.Service, "http", serviceId: clientId, deadline: deadline, claims: claims);
    }

    // Claims are copied: a Claim keeps a reference to its identity, and the caller must not change when the principal does.
    // The first verified identity decides the name and role claim types when several differ.
    private static List<Claim> VerifiedClaimsOf(ClaimsPrincipal user)
    {
        VerifiedClaims? claims = null;
        foreach (var identity in user.Identities)
        {
            if (!identity.IsAuthenticated)
            {
                continue;
            }

            claims ??= new VerifiedClaims(identity.NameClaimType, identity.RoleClaimType);
            foreach (var claim in identity.Claims)
            {
                claims.Add(new Claim(claim.Type, claim.Value, claim.ValueType, claim.Issuer));
            }
        }

        return claims ?? new List<Claim>();
    }

    private static string? First(List<Claim> claims, params string[] types)
    {
        foreach (var type in types)
        {
            foreach (var claim in claims)
            {
                if (claim.Type == type)
                {
                    return claim.Value;
                }
            }
        }

        return null;
    }
}
