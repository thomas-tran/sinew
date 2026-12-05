using System;
using System.Linq;
using System.Security.Claims;

namespace Sinew.AspNetCore.Tests;

public class HttpCallerTests
{
    private static ClaimsPrincipal Authenticated(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), authenticationType: "Test"));

    [Fact]
    public void User_token_with_a_subject_becomes_a_User_caller()
    {
        var caller = HttpCaller.From(Authenticated(("sub", "alice")), deadline: null);

        Assert.NotNull(caller);
        Assert.Equal(CallerKind.User, caller.Kind);
        Assert.Equal("alice", caller.UserId);
        Assert.Null(caller.ServiceId);
        Assert.Equal("http", caller.Entry);
    }

    [Fact]
    public void Subject_mapped_to_NameIdentifier_by_the_JWT_handler_is_still_the_user_id()
    {
        var caller = HttpCaller.From(Authenticated((ClaimTypes.NameIdentifier, "alice")), deadline: null);

        Assert.Equal(CallerKind.User, caller!.Kind);
        Assert.Equal("alice", caller.UserId);
    }

    [Fact]
    public void Token_without_a_subject_becomes_a_Service_caller_named_by_its_client_id()
    {
        var caller = HttpCaller.From(Authenticated(("client_id", "billing-service")), deadline: null);

        Assert.Equal(CallerKind.Service, caller!.Kind);
        Assert.Equal("billing-service", caller.ServiceId);
        Assert.Null(caller.UserId);
    }

    [Fact]
    public void Entra_application_token_becomes_a_Service_caller_even_though_it_has_a_subject()
    {
        var caller = HttpCaller.From(Authenticated(("idtyp", "app"), ("sub", "service-principal-oid"), ("azp", "billing-app")), deadline: null);

        Assert.Equal(CallerKind.Service, caller!.Kind);
        Assert.Equal("billing-app", caller.ServiceId);
        Assert.Null(caller.UserId);
    }

    [Fact]
    public void Application_token_without_a_client_claim_falls_back_to_its_subject()
    {
        var caller = HttpCaller.From(Authenticated(("idtyp", "app"), ("sub", "service-principal-oid")), deadline: null);

        Assert.Equal("service-principal-oid", caller!.ServiceId);
    }

    [Fact]
    public void Token_with_no_user_subject_and_no_client_id_has_no_caller()
    {
        Assert.Null(HttpCaller.From(Authenticated(("scope", "orders.read")), deadline: null));
    }

    [Fact]
    public void Unauthenticated_principal_has_no_caller()
    {
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "alice")]));

        Assert.Null(HttpCaller.From(anonymous, deadline: null));
    }

    [Fact]
    public void Principal_without_identities_has_no_caller()
    {
        Assert.Null(HttpCaller.From(new ClaimsPrincipal(), deadline: null));
    }

    [Fact]
    public void Deadline_is_carried_into_the_caller()
    {
        var deadline = new DateTimeOffset(2026, 12, 6, 10, 0, 5, TimeSpan.Zero);

        var caller = HttpCaller.From(Authenticated(("sub", "alice")), deadline);

        Assert.Equal(deadline, caller!.Deadline);
    }

    [Fact]
    public void Claims_come_from_authenticated_identities_only()
    {
        var principal = new ClaimsPrincipal(
        [
            new ClaimsIdentity([new Claim("sub", "alice"), new Claim("scope", "orders.read")], "Test"),
            new ClaimsIdentity([new Claim("injected", "admin")]),
        ]);

        var caller = HttpCaller.From(principal, deadline: null);

        Assert.Equal(["sub=alice", "scope=orders.read"], caller!.Claims.Select(c => $"{c.Type}={c.Value}"));
    }

    [Fact]
    public void Claims_are_copies_so_changing_the_principal_later_does_not_change_the_caller()
    {
        var identity = new ClaimsIdentity([new Claim("sub", "alice")], "Test");
        var caller = HttpCaller.From(new ClaimsPrincipal(identity), deadline: null);

        identity.AddClaim(new Claim("scope", "admin"));

        Assert.DoesNotContain(caller!.Claims, c => c.Type == "scope");
        Assert.All(caller.Claims, c => Assert.Null(c.Subject));
    }
}
