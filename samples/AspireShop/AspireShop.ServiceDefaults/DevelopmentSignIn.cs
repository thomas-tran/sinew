using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AspireShop.ServiceDefaults;

/// <summary>
/// A sign-in for running the sample on a workstation: the caller states its own claims in the <c>X-Demo-Claims</c> header
/// (for example <c>sub=alice;scope=orders.write</c>), or as a bearer token with the same text, which is the only way <c>sinew quarantine</c> can send it. Anyone can claim anything, so it is registered only when the environment is
/// Development. In every other environment no authentication scheme exists, and every protected route answers 401: the sample fails
/// closed instead of trusting a header. A real service validates a token from its identity provider here.
/// </summary>
public static class DevelopmentSignIn
{
    public const string Scheme = "DevelopmentHeader";

    public const string HeaderName = "X-Demo-Claims";

    public static void AddDevelopmentSignIn(this IHostApplicationBuilder builder)
    {
        if (builder.Environment.IsDevelopment())
        {
            builder.Services.AddAuthentication(Scheme).AddScheme<AuthenticationSchemeOptions, HeaderClaimsHandler>(Scheme, null);
        }
        else
        {
            // Authorization still needs an authentication service to answer 401; without a scheme every request is anonymous.
            builder.Services.AddAuthentication();
        }
    }

    public static void UseSignIn(this WebApplication app)
    {
        app.UseAuthentication();
        app.UseAuthorization();
    }

    private const string BearerPrefix = "Bearer ";

    private sealed class HeaderClaimsHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string? text = null;
            if (Request.Headers.TryGetValue(HeaderName, out var header))
            {
                text = header.ToString();
            }
            else if (Request.Headers.Authorization.ToString() is { } authorization && authorization.StartsWith(BearerPrefix, StringComparison.Ordinal))
            {
                text = authorization[BearerPrefix.Length..];
            }

            if (text is null)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new List<Claim>();
            foreach (var pair in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = pair.Split('=', 2);
                if (parts.Length == 2)
                {
                    claims.Add(new Claim(parts[0], parts[1]));
                }
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, DevelopmentSignIn.Scheme));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, DevelopmentSignIn.Scheme)));
        }
    }
}
