using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Sinew.AspNetCore.Tests;

/// <summary>SG-14: an Entra app-only token (no <c>scp</c>, <c>azp</c> or <c>appid</c> on an allowlist) becomes a service caller.</summary>
public class EntraAppOnlyTests
{
    private const string Billing = "11111111-1111-1111-1111-111111111111";
    private const string Stranger = "99999999-9999-9999-9999-999999999999";
    private const string ScopeUri = "http://schemas.microsoft.com/identity/claims/scope";

    private sealed class Capture : ILoggerProvider
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(Capture owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.Entries)
                {
                    owner.Entries.Add((logLevel, formatter(state, exception)));
                }
            }
        }
    }

    /// <summary>A meter factory that counts what the policy records, by the tags it sets.</summary>
    private sealed class Meters : IMeterFactory, IDisposable
    {
        private readonly List<Meter> _meters = [];
        private readonly MeterListener _listener = new();

        public Meters()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, this))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                lock (Counts)
                {
                    Counts.Add((instrument.Name, value, tags.ToArray()));
                }
            });
            _listener.Start();
        }

        public List<(string Name, long Value, KeyValuePair<string, object?>[] Tags)> Counts { get; } = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version, options.Tags, scope: this);
            _meters.Add(meter);
            return meter;
        }

        public long Denied(string mode, string reason)
        {
            lock (Counts)
            {
                return Counts
                    .Where(c => c.Name == "sinew.entra.app_only.denied"
                        && c.Tags.Any(t => t.Key == "sinew.mode" && Equals(t.Value, mode))
                        && c.Tags.Any(t => t.Key == "sinew.reason" && Equals(t.Value, reason)))
                    .Sum(c => c.Value);
            }
        }

        public long AllDenied()
        {
            lock (Counts)
            {
                return Counts.Where(c => c.Name == "sinew.entra.app_only.denied").Sum(c => c.Value);
            }
        }

        public void Dispose()
        {
            _listener.Dispose();
            _meters.ForEach(m => m.Dispose());
        }
    }

    private static ClaimsPrincipal Token(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), authenticationType: "Test"));

    private static EntraAppOnlyPolicy Policy(Meters meters, Capture log, bool reportOnly = false, params string[] allowed)
    {
        var options = new EntraAppOnlyOptions { ReportOnly = reportOnly };
        foreach (var id in allowed)
        {
            options.AllowedApplications.Add(id);
        }

        return new EntraAppOnlyPolicy(options, meters, log.CreateLogger("test"));
    }

    private static CallerContext? From(ClaimsPrincipal principal, EntraAppOnlyPolicy policy) =>
        HttpCaller.From(principal, deadline: null, policy, routeId: "orders.who-am-i");

    [Fact]
    public void Allowlisted_app_only_token_becomes_a_Service_caller_named_by_azp_even_though_it_has_a_subject()
    {
        using var meters = new Meters();
        var caller = From(Token(("sub", "service-principal-oid"), ("azp", Billing), ("roles", "Orders.Read")), Policy(meters, new Capture(), allowed: Billing));

        Assert.Equal(CallerKind.Service, caller!.Kind);
        Assert.Equal(Billing, caller.ServiceId);
        Assert.Null(caller.UserId);
        Assert.Equal("http", caller.Entry);
        Assert.Equal(0, meters.AllDenied());
    }

    [Fact]
    public void Allowlisted_v1_token_is_matched_by_appid()
    {
        using var meters = new Meters();
        var caller = From(Token(("sub", "service-principal-oid"), ("appid", Billing)), Policy(meters, new Capture(), allowed: Billing));

        Assert.Equal(Billing, caller!.ServiceId);
    }

    [Fact]
    public void The_allowlist_ignores_the_case_of_a_GUID()
    {
        using var meters = new Meters();
        var caller = From(Token(("azp", Billing.ToUpperInvariant())), Policy(meters, new Capture(), allowed: Billing));

        Assert.Equal(CallerKind.Service, caller!.Kind);
    }

    [Fact]
    public void App_only_token_of_an_application_outside_the_allowlist_has_no_caller_and_is_counted_and_logged()
    {
        using var meters = new Meters();
        var log = new Capture();

        var caller = From(Token(("sub", "oid"), ("azp", Stranger)), Policy(meters, log, allowed: Billing));

        Assert.Null(caller);
        Assert.Equal(1, meters.Denied("enforced", "not_allowed"));
        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains(Stranger, entry.Message, StringComparison.Ordinal);
        Assert.Contains("orders.who-am-i", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_token_without_azp_or_appid_is_not_an_access_token_and_keeps_the_ordinary_mapping()
    {
        using var meters = new Meters();
        var log = new Capture();

        var caller = From(Token(("sub", "oid")), Policy(meters, log, allowed: Billing));

        Assert.Equal(CallerKind.User, caller!.Kind);
        Assert.Equal(0, meters.AllDenied());
        Assert.Empty(log.Entries);
    }

    [Fact]
    public void The_ID_token_of_a_user_signed_in_through_a_cookie_is_a_user_and_is_not_denied()
    {
        using var meters = new Meters();
        var log = new Capture();
        var idToken = Token(
            ("sub", "pairwise-subject"), ("oid", "user-object-id"), ("tid", "tenant"), ("name", "Alice"),
            ("preferred_username", "alice@example.com"), ("roles", "Orders.Approver"), ("ver", "2.0"));

        var caller = From(idToken, Policy(meters, log, allowed: Billing));

        Assert.Equal(CallerKind.User, caller!.Kind);
        Assert.Equal("pairwise-subject", caller.UserId);
        Assert.Equal(0, meters.AllDenied());
        Assert.Empty(log.Entries);
    }

    [Fact]
    public void Report_only_lets_a_denied_application_through_as_a_Service_caller_and_still_counts_and_logs_it()
    {
        using var meters = new Meters();
        var log = new Capture();

        var caller = From(Token(("sub", "oid"), ("azp", Stranger)), Policy(meters, log, reportOnly: true, allowed: Billing));

        Assert.Equal(CallerKind.Service, caller!.Kind);
        Assert.Equal(Stranger, caller.ServiceId);
        Assert.Equal(1, meters.Denied("report_only", "not_allowed"));
        Assert.Contains("report-only", Assert.Single(log.Entries).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Report_only_does_not_count_a_token_without_a_client_claim_because_it_is_not_app_only()
    {
        using var meters = new Meters();

        var caller = From(Token(("sub", "oid")), Policy(meters, new Capture(), reportOnly: true));

        Assert.Equal(CallerKind.User, caller!.Kind);
        Assert.Equal(0, meters.AllDenied());
    }

    [Fact]
    public void A_token_with_neither_a_client_claim_nor_a_subject_has_no_caller_and_is_not_counted()
    {
        using var meters = new Meters();

        var caller = From(Token(("roles", "Orders.Read")), Policy(meters, new Capture(), allowed: Billing));

        Assert.Null(caller);
        Assert.Equal(0, meters.AllDenied());
    }

    [Theory]
    [InlineData("scp")]
    [InlineData(ScopeUri)]
    public void A_token_with_a_delegated_scope_is_not_app_only_and_keeps_the_ordinary_mapping(string scopeClaim)
    {
        using var meters = new Meters();

        var caller = From(Token(("sub", "alice"), ("azp", Stranger), (scopeClaim, "orders.read")), Policy(meters, new Capture(), allowed: Billing));

        Assert.Equal(CallerKind.User, caller!.Kind);
        Assert.Equal("alice", caller.UserId);
        Assert.Equal(0, meters.AllDenied());
    }

    [Fact]
    public void A_token_that_says_it_is_a_user_token_is_not_app_only_even_without_a_scope()
    {
        using var meters = new Meters();

        var caller = From(Token(("sub", "alice"), ("idtyp", "user"), ("azp", Stranger)), Policy(meters, new Capture(), allowed: Billing));

        Assert.Equal(CallerKind.User, caller!.Kind);
    }

    [Fact]
    public void An_unauthenticated_principal_has_no_caller_and_is_not_counted()
    {
        using var meters = new Meters();
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity([new Claim("azp", Billing)]));

        Assert.Null(From(anonymous, Policy(meters, new Capture(), allowed: Billing)));
        Assert.Equal(0, meters.AllDenied());
    }

    [Fact]
    public void Enforcing_with_an_empty_allowlist_is_refused_at_registration()
    {
        var failure = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddSinewEntraAppOnly(_ => { }));

        Assert.Contains("ReportOnly", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Report_only_with_an_empty_allowlist_is_allowed_so_a_rollout_can_start_by_listing_callers()
    {
        var services = new ServiceCollection().AddSinewEntraAppOnly(o => o.ReportOnly = true);

        Assert.Contains(services, d => d.ServiceType == typeof(EntraAppOnlyPolicy));
    }

    [Fact]
    public void A_blank_allowlist_entry_is_refused_at_registration()
    {
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddSinewEntraAppOnly(o => o.AllowedApplications.Add(" ")));
    }

    [Fact]
    public void Registering_the_option_twice_is_refused()
    {
        var services = new ServiceCollection().AddSinewEntraAppOnly(o => o.AllowedApplications.Add(Billing));

        Assert.Throws<InvalidOperationException>(() => services.AddSinewEntraAppOnly(o => o.AllowedApplications.Add(Billing)));
    }

    private static Task<ShopApp> StartAsync(Capture log, bool reportOnly = false) => ShopApp.StartAsync(
        app => app.MapQuery<WhoAmI, CallerDto>("/me"),
        services =>
        {
            services.AddLogging(b => b.AddProvider(log));
            services.AddSinewEntraAppOnly(o =>
            {
                o.ReportOnly = reportOnly;
                o.AllowedApplications.Add(Billing);
            });
        });

    [Fact]
    public async Task An_allowlisted_application_reaches_a_route_as_a_Service_caller()
    {
        await using var app = await StartAsync(new Capture());

        var response = await app.GetAsync("/me", $"sub=oid;azp={Billing};roles=Orders.Read");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var caller = await response.Content.ReadFromJsonAsync<CallerDto>(TestContext.Current.CancellationToken);
        Assert.Equal("Service", caller!.Kind);
        Assert.Equal(Billing, caller.ServiceId);
    }

    [Fact]
    public async Task An_application_outside_the_allowlist_gets_403_and_the_handler_never_runs()
    {
        await using var app = await StartAsync(new Capture());

        var response = await app.GetAsync("/me", $"sub=oid;azp={Stranger}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Report_only_lets_an_application_outside_the_allowlist_through_and_counts_it()
    {
        var log = new Capture();
        await using var app = await StartAsync(log, reportOnly: true);

        var response = await app.GetAsync("/me", $"sub=oid;azp={Stranger}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(log.Entries, e => e.Message.Contains("report-only", StringComparison.Ordinal) && e.Message.Contains(Stranger, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_user_token_is_not_affected_by_the_option()
    {
        await using var app = await StartAsync(new Capture());

        var response = await app.GetAsync("/me", "sub=alice;scp=orders.read;azp=" + Stranger);

        var caller = await response.Content.ReadFromJsonAsync<CallerDto>(TestContext.Current.CancellationToken);
        Assert.Equal("User", caller!.Kind);
        Assert.Equal("alice", caller.UserId);
    }

    [Fact]
    public async Task A_signed_in_user_whose_principal_comes_from_an_ID_token_reaches_the_route_as_a_User()
    {
        await using var app = await StartAsync(new Capture());

        var response = await app.GetAsync("/me", "sub=pairwise-subject;oid=user-object-id;name=Alice;tid=tenant");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var caller = await response.Content.ReadFromJsonAsync<CallerDto>(TestContext.Current.CancellationToken);
        Assert.Equal("User", caller!.Kind);
        Assert.Equal("pairwise-subject", caller.UserId);
    }

    [Fact]
    public async Task Without_the_option_an_app_only_token_keeps_the_old_mapping()
    {
        await using var app = await ShopApp.StartAsync(a => a.MapQuery<WhoAmI, CallerDto>("/me"));

        var response = await app.GetAsync("/me", $"sub=oid;azp={Stranger}");

        var caller = await response.Content.ReadFromJsonAsync<CallerDto>(TestContext.Current.CancellationToken);
        Assert.Equal("User", caller!.Kind);
    }
}
