using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Sinew.AspNetCore.Tests;

public class PolicyEvaluatorTests
{
    private static CallerContext Caller(params (string Type, string Value)[] claims)
    {
        var identity = new ClaimsIdentity(Array.ConvertAll(claims, c => new Claim(c.Type, c.Value)), "Test");
        return HttpCaller.From(new ClaimsPrincipal(identity), deadline: null)!;
    }

    private static bool ThrowPolicyStoreDown(AuthorizationHandlerContext context) => throw new InvalidOperationException("policy store is down");

    private static (AuthorizationPolicyEvaluator Evaluator, CapturingLogger Log) Create()
    {
        var provider = new ServiceCollection()
            .AddAuthorization(o =>
            {
                o.AddPolicy("Orders.Place", p => p.RequireAuthenticatedUser().RequireClaim("scope", "orders.write"));
                o.AddPolicy("Broken", p => p.RequireAssertion(ThrowPolicyStoreDown));
                o.AddPolicy("Admins", p => p.RequireRole("Admin"));
                o.AddPolicy("Alice", p => p.RequireAssertion(context => context.User.Identity?.Name == "alice"));
            })
            .AddLogging()
            .BuildServiceProvider();
        var log = new CapturingLogger();
        return (new AuthorizationPolicyEvaluator(provider.GetRequiredService<IAuthorizationService>(), log), log);
    }

    [Fact]
    public async Task Caller_that_satisfies_the_policy_is_allowed()
    {
        var (evaluator, _) = Create();

        var decision = await evaluator.EvaluateAsync("Orders.Place", Caller(("sub", "alice"), ("scope", "orders.write")), TestContext.Current.CancellationToken);

        Assert.True(decision.Allowed);
    }

    [Fact]
    public async Task Role_policy_uses_the_role_claim_type_of_the_identity_the_caller_came_from()
    {
        var (evaluator, _) = Create();
        var identity = new ClaimsIdentity([new Claim("sub", "alice"), new Claim("roles", "Admin")], "Test", nameType: "name", roleType: "roles");
        var caller = HttpCaller.From(new ClaimsPrincipal(identity), deadline: null)!;

        var decision = await evaluator.EvaluateAsync("Admins", caller, TestContext.Current.CancellationToken);

        Assert.True(decision.Allowed);
    }

    [Fact]
    public async Task Policy_sees_the_name_claim_type_of_the_identity_the_caller_came_from()
    {
        var (evaluator, _) = Create();
        var identity = new ClaimsIdentity([new Claim("sub", "u-1"), new Claim("name", "alice")], "Test", nameType: "name", roleType: "roles");
        var caller = HttpCaller.From(new ClaimsPrincipal(identity), deadline: null)!;

        var decision = await evaluator.EvaluateAsync("Alice", caller, TestContext.Current.CancellationToken);

        Assert.True(decision.Allowed);
    }

    [Fact]
    public async Task Role_policy_still_denies_when_the_role_is_under_a_claim_type_the_identity_does_not_use_for_roles()
    {
        var (evaluator, _) = Create();
        var identity = new ClaimsIdentity([new Claim("sub", "alice"), new Claim("roles", "Admin")], "Test", nameType: "name", roleType: "role");
        var caller = HttpCaller.From(new ClaimsPrincipal(identity), deadline: null)!;

        var decision = await evaluator.EvaluateAsync("Admins", caller, TestContext.Current.CancellationToken);

        Assert.False(decision.Allowed);
    }

    [Fact]
    public async Task Caller_that_fails_the_policy_is_denied()
    {
        var (evaluator, _) = Create();

        var decision = await evaluator.EvaluateAsync("Orders.Place", Caller(("sub", "alice")), TestContext.Current.CancellationToken);

        Assert.False(decision.Allowed);
    }

    [Fact]
    public async Task Unknown_policy_is_denied_and_logged()
    {
        var (evaluator, log) = Create();

        var decision = await evaluator.EvaluateAsync("Orders.Typo", Caller(("sub", "alice")), TestContext.Current.CancellationToken);

        Assert.False(decision.Allowed);
        Assert.Equal("policy-error", decision.Reason);
        Assert.Contains("Orders.Typo", Assert.Single(log.Errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Policy_that_throws_is_denied_and_never_allowed_or_rethrown()
    {
        var (evaluator, log) = Create();

        var decision = await evaluator.EvaluateAsync("Broken", Caller(("sub", "alice")), TestContext.Current.CancellationToken);

        Assert.False(decision.Allowed);
        Assert.Single(log.Errors);
    }

    [Fact]
    public async Task Policy_sees_the_claims_of_the_caller_as_an_authenticated_principal()
    {
        var (evaluator, _) = Create();

        // RequireAuthenticatedUser is part of Orders.Place, so allowing proves the rebuilt principal is authenticated.
        var decision = await evaluator.EvaluateAsync("Orders.Place", Caller(("client_id", "billing"), ("scope", "orders.write")), TestContext.Current.CancellationToken);

        Assert.True(decision.Allowed);
    }

    [Fact]
    public void AddSinewAspNetCore_keeps_an_evaluator_the_application_registered_first()
    {
        var services = new ServiceCollection().AddSingleton<IAccessPolicyEvaluator, NoPolicyEvaluator>().AddSinewAspNetCore();

        using var provider = services.BuildServiceProvider();

        Assert.IsType<NoPolicyEvaluator>(provider.GetRequiredService<IAccessPolicyEvaluator>());
    }

    private sealed class NoPolicyEvaluator : IAccessPolicyEvaluator
    {
        public ValueTask<AccessDecision> EvaluateAsync(string policy, ICallerContext caller, System.Threading.CancellationToken ct) =>
            new(AccessDecision.Deny("none"));
    }

    private sealed class CapturingLogger : ILogger<AuthorizationPolicyEvaluator>
    {
        public List<string> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
            {
                Errors.Add(formatter(state, exception));
            }
        }
    }
}
