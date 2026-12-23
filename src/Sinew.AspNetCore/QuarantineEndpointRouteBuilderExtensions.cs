using System;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;

namespace Sinew.AspNetCore;

/// <summary>Maps the operator endpoints over the message quarantine, which <c>dotnet sinew quarantine</c> calls.</summary>
public static class SinewQuarantineEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps endpoints that list, read, replay and discard the messages consumers parked in the quarantine
    /// (<see cref="SubscriptionOptions.QuarantineRejected"/>) and the damaged outbox rows the relay parked
    /// (<see cref="UnreadableRowPolicy.Quarantine"/>), which a replay puts back in the outbox. They are an operator API for operators of the whole service: one policy
    /// covers every consumer and every tenant, and the <c>tenant</c> filter narrows a listing but grants nothing. Every endpoint requires
    /// the named authorization policy and checks it again itself, so <c>AllowAnonymous</c> on an enclosing group does not open them. A
    /// replay or a discard is recorded against the caller's <c>sub</c> claim; a caller with no subject can list and read but is refused a
    /// replay or a discard.
    /// </summary>
    /// <remarks>
    /// The endpoints are <c>GET {pattern}</c> (query <c>consumer</c>, <c>reason</c>, <c>tenant</c>, <c>status</c> = active, replayed,
    /// discarded or all, default active, and <c>max</c> = 1 to 1000, default 100), <c>GET {pattern}/{id}</c>,
    /// <c>POST {pattern}/{id}/replay</c> and <c>POST {pattern}/{id}/discard</c> with an optional body <c>{"note":"why"}</c>. Listings
    /// carry no payload and no envelope. The application must call <c>UseAuthentication</c> and <c>UseAuthorization</c>. Needs
    /// <c>AddSinewMessaging()</c> and a store that supports quarantine.
    /// </remarks>
    /// <param name="endpoints">The endpoint route builder, or a route group.</param>
    /// <param name="authorizationPolicy">The name of the policy every endpoint requires. There is no default: the endpoints change and read production messages, so the caller decides who may reach them.</param>
    /// <param name="pattern">Where to map them. Default <c>/sinew/quarantine</c>.</param>
    /// <returns>The route group, so the application can add conventions such as rate limiting.</returns>
    /// <exception cref="ArgumentException"><paramref name="authorizationPolicy"/> or <paramref name="pattern"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">Messaging or authorization is not registered.</exception>
    public static RouteGroupBuilder MapSinewQuarantine(this IEndpointRouteBuilder endpoints, string authorizationPolicy, string pattern = "/sinew/quarantine")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationPolicy);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);

        if (endpoints.ServiceProvider.GetService<IServiceProviderIsService>()?.IsService(typeof(QuarantineService)) != true)
        {
            throw new InvalidOperationException(
                $"Cannot map the quarantine endpoints at '{pattern}': messaging is not registered. Call services.AddSinewMessaging(...) before building the application.");
        }

        if (endpoints.ServiceProvider.GetService<IServiceProviderIsService>()?.IsService(typeof(IAuthorizationService)) != true)
        {
            throw new InvalidOperationException(
                $"Cannot map the quarantine endpoints at '{pattern}': authorization is not registered, so policy '{authorizationPolicy}' could not be checked. Call services.AddAuthorization(...) and define the policy.");
        }

        var group = endpoints.MapGroup(pattern).RequireAuthorization(authorizationPolicy);
        QuarantineEndpoints.Map(group, authorizationPolicy);
        return group;
    }
}
