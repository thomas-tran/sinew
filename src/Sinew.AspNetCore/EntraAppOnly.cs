using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Security.Claims;
using Microsoft.Extensions.Logging;

namespace Sinew.AspNetCore;

/// <summary>
/// Settings for mapping Microsoft Entra app-only tokens to service callers. Set with
/// <see cref="AspNetCoreServiceCollectionExtensions.AddSinewEntraAppOnly"/>.
/// </summary>
/// <remarks>
/// A token is app-only when it has no <c>scp</c> claim (the claim of a delegated, signed-in-user token) and does not say it is a user
/// token. This option reads claims only. It does not validate the signature, issuer or audience, which JWT bearer authentication must do
/// before a request reaches Sinew, and it does not look at the tenant: an application of another tenant that is on the allowlist by
/// application ID is accepted. Use it with Entra tokens only: another issuer's token without <c>scp</c> would be treated as app-only.
/// </remarks>
public sealed class EntraAppOnlyOptions
{
    /// <summary>
    /// The application (client) IDs that may call as a service, compared with the <c>azp</c> claim and, for v1 tokens, the <c>appid</c>
    /// claim, ignoring case. An app-only token from any other application is denied.
    /// </summary>
    public IList<string> AllowedApplications { get; } = [];

    /// <summary>
    /// Logs and counts a denial but lets the call through as a service caller named by the application ID, so an allowlist can be
    /// checked against real traffic before it is enforced. Default <see langword="false"/>. While it is on, the allowlist protects nothing.
    /// </summary>
    public bool ReportOnly { get; set; }
}

/// <summary>Maps an app-only token to a service caller, or decides to deny it. One per service; holds the counter and logger.</summary>
internal sealed class EntraAppOnlyPolicy
{
    private const string Scope = "scp";

    // The JWT bearer handler renames scp to this URI unless MapInboundClaims is off, so either spelling means "delegated".
    private const string MappedScope = "http://schemas.microsoft.com/identity/claims/scope";
    private const string IdentityType = "idtyp";
    private const string Subject = "sub";
    private const string NotAllowed = "not_allowed";
    private const string NoClientId = "no_client_id";

    private static readonly string[] ApplicationClaims = ["azp", "appid"];

    private readonly HashSet<string> _allowed;
    private readonly bool _reportOnly;
    private readonly Counter<long> _denied;
    private readonly ILogger? _logger;

    public EntraAppOnlyPolicy(EntraAppOnlyOptions options, IMeterFactory? meterFactory, ILogger? logger)
    {
        _allowed = new HashSet<string>(options.AllowedApplications, StringComparer.OrdinalIgnoreCase);
        _reportOnly = options.ReportOnly;
        _logger = logger;
        var meter = meterFactory?.Create("Sinew") ?? new Meter("Sinew");
        _denied = meter.CreateCounter<long>(
            "sinew.entra.app_only.denied",
            "{request}",
            "App-only tokens that were denied (sinew.mode enforced) or would have been (report_only), per reason: not_allowed, or no_client_id when the token has neither azp nor appid.");
    }

    /// <summary>
    /// Decides for an app-only token. Returns <see langword="false"/> for any other token, which keeps its ordinary mapping. Returns
    /// <see langword="true"/> with a null <paramref name="caller"/> when the token is app-only and denied.
    /// </summary>
    public bool TryMap(List<Claim> claims, string routeId, DateTimeOffset? deadline, out CallerContext? caller)
    {
        caller = null;
        if (!IsAppOnly(claims))
        {
            return false;
        }

        var applications = Values(claims, ApplicationClaims);
        foreach (var application in applications)
        {
            if (_allowed.Contains(application))
            {
                caller = ServiceCaller(application, claims, deadline);
                return true;
            }
        }

        var reason = applications.Count == 0 ? NoClientId : NotAllowed;

        // Without a client claim the subject (the service principal) is the only name the call can have, as for other service tokens.
        var name = applications.Count > 0 ? applications[0] : Values(claims, [Subject]).FirstOrDefault();
        Record(reason, name, routeId);
        if (_reportOnly && name is not null)
        {
            caller = ServiceCaller(name, claims, deadline);
        }

        return true;
    }

    private void Record(string reason, string? application, string routeId)
    {
        var mode = _reportOnly ? "report_only" : "enforced";
        _denied.Add(1, new KeyValuePair<string, object?>("sinew.mode", mode), new KeyValuePair<string, object?>("sinew.reason", reason));
        if (_logger is null)
        {
            return;
        }

        if (_reportOnly)
        {
            _logger.AppOnlyWouldBeDenied(application ?? "(none)", routeId, reason);
        }
        else
        {
            _logger.AppOnlyDenied(application ?? "(none)", routeId, reason);
        }
    }

    private static bool IsAppOnly(List<Claim> claims)
    {
        foreach (var claim in claims)
        {
            if (claim.Type is Scope or MappedScope)
            {
                return false;
            }
        }

        // idtyp is an optional claim. When present and not "app", the token says it was issued for a person.
        var identityType = Values(claims, [IdentityType]).FirstOrDefault();
        return identityType is null || string.Equals(identityType, "app", StringComparison.OrdinalIgnoreCase);
    }

    private static CallerContext ServiceCaller(string application, List<Claim> claims, DateTimeOffset? deadline) =>
        CallerContext.Create(CallerKind.Service, "http", serviceId: application, deadline: deadline, claims: claims);

    private static List<string> Values(List<Claim> claims, string[] types)
    {
        var values = new List<string>(2);
        foreach (var type in types)
        {
            foreach (var claim in claims)
            {
                if (claim.Type == type && claim.Value.Length > 0)
                {
                    values.Add(claim.Value);
                }
            }
        }

        return values;
    }
}
