using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;
using Sinew.Transport.InMemory;

namespace Sinew.AspNetCore.Tests;

/// <summary>The operator endpoints over the quarantine: who may call them, what they list, and how a replay or a discard is recorded.</summary>
public class QuarantineEndpointTests
{
    private const string Policy = "Quarantine.Admin";
    private const string Operator = "sub=ops-1;role=quarantine-admin";
    private const string OperatorWithoutSubject = "role=quarantine-admin";
    private const string NotAnOperator = "sub=alice";

    private static readonly string[] ItemProperties =
    [
        "quarantineId", "consumer", "tenant", "messageId", "reason", "description", "deliveryCount",
        "status", "quarantinedAt", "resolvedAt", "resolvedBy", "resolutionNote",
    ];

    private static Task<ShopApp> StartAsync() => ShopApp.StartAsync(
        app => app.MapSinewQuarantine(Policy),
        services =>
        {
            services.AddAuthorizationBuilder().AddPolicy(Policy, p => p.RequireAuthenticatedUser().RequireClaim("role", "quarantine-admin"));
            services.AddSinewMessaging(m =>
            {
                m.ServiceName = "shop";
                m.UseInMemoryStore();
                m.UseInMemoryTransport();
            });
        });

    private static async Task AddAsync(ShopApp app, string id, string consumer = "inventory", string? tenant = null, string reason = "bad-sku")
    {
        var ct = TestContext.Current.CancellationToken;
        await using var transaction = await app.Services.GetRequiredService<IMessageStore>().BeginTransactionAsync(ct);
        var added = await ((IQuarantineTransaction)transaction).AddQuarantineAsync(
            new QuarantineEntry
            {
                QuarantineId = id,
                Consumer = consumer,
                Tenant = tenant,
                MessageId = $"message-{id}",
                Reason = reason,
                Description = "The SKU is not in the catalogue.",
                DeliveryCount = 3,
                Envelope = new byte[] { 1, 2, 3 },
                Payload = Encoding.UTF8.GetBytes("card=4111111111111111"),
            },
            ct);
        await transaction.CommitAsync(ct);
        Assert.True(added);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);

    private static string[] Ids(JsonElement list) => [.. list.EnumerateArray().Select(item => item.GetProperty("quarantineId").GetString()!)];

    [Fact]
    public async Task Mapping_the_endpoints_without_a_policy_name_fails_at_startup()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => ShopApp.StartAsync(app => app.MapSinewQuarantine(" ")));
    }

    [Fact]
    public async Task Mapping_the_endpoints_without_messaging_fails_at_startup_and_says_what_to_call()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ShopApp.StartAsync(app => app.MapSinewQuarantine(Policy)));

        Assert.Contains("AddSinewMessaging", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GET", "/sinew/quarantine")]
    [InlineData("GET", "/sinew/quarantine/q-1")]
    [InlineData("POST", "/sinew/quarantine/q-1/replay")]
    [InlineData("POST", "/sinew/quarantine/q-1/discard")]
    public async Task Every_endpoint_refuses_an_anonymous_caller(string method, string path)
    {
        await using var app = await StartAsync();
        await AddAsync(app, "q-1");

        var response = await app.SendAsync(new HttpMethod(method), path);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // Under AllowAnonymous the authorization middleware steps aside, so the refusal is the endpoints' own and must read like the rest of Sinew.
    private static Task<ShopApp> StartUnderAllowAnonymousAsync() => ShopApp.StartAsync(
        map => map.MapGroup("/ops").AllowAnonymous().MapSinewQuarantine(Policy),
        services =>
        {
            services.AddAuthorizationBuilder().AddPolicy(Policy, p => p.RequireAuthenticatedUser().RequireClaim("role", "quarantine-admin"));
            services.AddSinewMessaging(m =>
            {
                m.ServiceName = "shop";
                m.UseInMemoryStore();
                m.UseInMemoryTransport();
            });
        });

    [Fact]
    public async Task The_endpoints_own_401_carries_the_challenge_of_the_authentication_handler_and_a_problem_body()
    {
        await using var app = await StartUnderAllowAnonymousAsync();

        var response = await app.GetAsync("/ops/sinew/quarantine");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Test", Assert.Single(response.Headers.WwwAuthenticate).Scheme);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task The_endpoints_own_403_carries_a_problem_body_that_does_not_name_the_policy()
    {
        await using var app = await StartUnderAllowAnonymousAsync();

        var response = await app.GetAsync("/ops/sinew/quarantine", NotAnOperator);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain(Policy, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("active,replayed")]
    public async Task A_status_given_as_a_number_or_a_list_is_refused(string status)
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync($"/sinew/quarantine?status={Uri.EscapeDataString(status)}", Operator);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("/sinew/quarantine/q-1/discard")]
    [InlineData("/sinew/quarantine/q-1/replay")]
    public async Task A_subject_on_an_identity_that_was_not_verified_is_not_recorded_as_the_actor(string path)
    {
        await using var app = await ShopApp.StartAsync(
            app =>
            {
                app.Use((context, next) =>
                {
                    context.User.AddIdentity(new ClaimsIdentity([new Claim("sub", "mallory")]));
                    return next(context);
                });
                app.MapSinewQuarantine(Policy);
            },
            services =>
            {
                services.AddAuthorizationBuilder().AddPolicy(Policy, p => p.RequireClaim("role", "quarantine-admin"));
                services.AddSinewMessaging(m =>
                {
                    m.ServiceName = "shop";
                    m.UseInMemoryStore();
                    m.UseInMemoryTransport();
                });
            });
        await AddAsync(app, "q-1");

        var response = await app.PostAsync(path, new { }, OperatorWithoutSubject);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("active", (await JsonAsync(await app.GetAsync("/sinew/quarantine/q-1", OperatorWithoutSubject))).GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("GET", "/sinew/quarantine")]
    [InlineData("GET", "/sinew/quarantine/q-1")]
    [InlineData("POST", "/sinew/quarantine/q-1/replay")]
    [InlineData("POST", "/sinew/quarantine/q-1/discard")]
    public async Task Every_endpoint_refuses_a_caller_the_policy_does_not_admit_and_changes_nothing(string method, string path)
    {
        await using var app = await StartAsync();
        await AddAsync(app, "q-1");

        var response = await app.SendAsync(new HttpMethod(method), path, NotAnOperator);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var still = await JsonAsync(await app.GetAsync("/sinew/quarantine/q-1", Operator));
        Assert.Equal("active", still.GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_listing_shows_each_record_without_its_payload_or_envelope()
    {
        await using var app = await StartAsync();
        await AddAsync(app, "q-1");

        var response = await app.GetAsync("/sinew/quarantine", Operator);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("4111", body, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes("card=4111111111111111")), body, StringComparison.Ordinal);
        var item = Assert.Single((await JsonAsync(response)).EnumerateArray());
        Assert.Equal(ItemProperties.Order(StringComparer.Ordinal), item.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("q-1", item.GetProperty("quarantineId").GetString());
        Assert.Equal("inventory", item.GetProperty("consumer").GetString());
        Assert.Equal("bad-sku", item.GetProperty("reason").GetString());
        Assert.Equal(3, item.GetProperty("deliveryCount").GetInt32());
        Assert.Equal("active", item.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("resolvedBy").ValueKind);
    }

    [Fact]
    public async Task A_listing_shows_active_records_unless_another_status_is_asked_for()
    {
        await using var app = await StartAsync();
        await AddAsync(app, "q-1");
        await AddAsync(app, "q-2");
        await app.PostAsync("/sinew/quarantine/q-2/discard", new { note = "duplicate" }, Operator);

        var active = await JsonAsync(await app.GetAsync("/sinew/quarantine", Operator));
        var discarded = await JsonAsync(await app.GetAsync("/sinew/quarantine?status=discarded", Operator));
        var all = await JsonAsync(await app.GetAsync("/sinew/quarantine?status=all", Operator));

        Assert.Equal(["q-1"], Ids(active));
        Assert.Equal(["q-2"], Ids(discarded));
        Assert.Equal(["q-1", "q-2"], Ids(all));
    }

    [Fact]
    public async Task A_listing_narrows_by_consumer_reason_and_tenant()
    {
        await using var app = await StartAsync();
        await AddAsync(app, "q-1", consumer: "inventory", tenant: "acme", reason: "bad-sku");
        await AddAsync(app, "q-2", consumer: "payments", tenant: "acme", reason: "bad-card");
        await AddAsync(app, "q-3", consumer: "inventory", tenant: "globex", reason: "bad-card");

        Assert.Equal(["q-1", "q-3"], Ids(await JsonAsync(await app.GetAsync("/sinew/quarantine?consumer=inventory", Operator))));
        Assert.Equal(["q-2", "q-3"], Ids(await JsonAsync(await app.GetAsync("/sinew/quarantine?reason=bad-card", Operator))));
        Assert.Equal(["q-1", "q-2"], Ids(await JsonAsync(await app.GetAsync("/sinew/quarantine?tenant=acme", Operator))));
        Assert.Equal(["q-3"], Ids(await JsonAsync(await app.GetAsync("/sinew/quarantine?consumer=inventory&tenant=globex", Operator))));
    }

    [Fact]
    public async Task A_listing_returns_at_most_the_requested_number_of_records_oldest_first()
    {
        await using var app = await StartAsync();
        await AddAsync(app, "q-1");
        await AddAsync(app, "q-2");
        await AddAsync(app, "q-3");

        var list = await JsonAsync(await app.GetAsync("/sinew/quarantine?max=2", Operator));

        Assert.Equal(["q-1", "q-2"], Ids(list));
    }

    [Theory]
    [InlineData("status=archived")]
    [InlineData("max=0")]
    [InlineData("max=1001")]
    [InlineData("max=many")]
    public async Task A_listing_with_a_bad_filter_is_a_400_that_names_the_filter(string query)
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync($"/sinew/quarantine?{query}", Operator);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains(query.Split('=')[0], problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_record_is_returned_by_its_ID_and_an_unknown_ID_is_a_404()
    {
        await using var app = await StartAsync();
        await AddAsync(app, "q-1");

        var found = await app.GetAsync("/sinew/quarantine/q-1", Operator);
        var missing = await app.GetAsync("/sinew/quarantine/q-9", Operator);

        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        Assert.Equal("q-1", (await JsonAsync(found)).GetProperty("quarantineId").GetString());
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task A_404_for_a_missing_record_carries_a_problem_body_so_a_client_can_tell_it_from_a_wrong_URL()
    {
        await using var app = await StartAsync();

        var show = await app.GetAsync("/sinew/quarantine/q-9", Operator);
        var discard = await app.PostAsync("/sinew/quarantine/q-9/discard", new { }, Operator);
        var wrongUrl = await app.GetAsync("/sinew/quarantin/q-9", Operator);

        Assert.Equal("application/problem+json", show.Content.Headers.ContentType?.MediaType);
        Assert.Contains("q-9", (await JsonAsync(show)).GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal("application/problem+json", discard.Content.Headers.ContentType?.MediaType);
        Assert.Contains("already resolved", (await JsonAsync(discard)).GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Null(wrongUrl.Content.Headers.ContentType);
    }

    [Fact]
    public async Task A_discard_records_the_operators_subject_and_the_note_and_a_second_discard_is_a_404()
    {
        await using var app = await StartAsync();
        await AddAsync(app, "q-1");

        var first = await app.PostAsync("/sinew/quarantine/q-1/discard", new { note = "customer cancelled" }, Operator);
        var second = await app.PostAsync("/sinew/quarantine/q-1/discard", new { note = "again" }, Operator);

        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
        var record = await JsonAsync(await app.GetAsync("/sinew/quarantine/q-1", Operator));
        Assert.Equal("discarded", record.GetProperty("status").GetString());
        Assert.Equal("ops-1", record.GetProperty("resolvedBy").GetString());
        Assert.Equal("customer cancelled", record.GetProperty("resolutionNote").GetString());
        Assert.NotEqual(JsonValueKind.Null, record.GetProperty("resolvedAt").ValueKind);
    }

    [Fact]
    public async Task A_discard_without_a_body_records_no_note()
    {
        await using var app = await StartAsync();
        await AddAsync(app, "q-1");

        var response = await app.SendAsync(HttpMethod.Post, "/sinew/quarantine/q-1/discard", Operator);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var record = await JsonAsync(await app.GetAsync("/sinew/quarantine/q-1", Operator));
        Assert.Equal(JsonValueKind.Null, record.GetProperty("resolutionNote").ValueKind);
    }

    [Fact]
    public async Task A_discard_with_an_unreadable_or_oversized_body_is_a_400_and_changes_nothing()
    {
        await using var app = await StartAsync();
        await AddAsync(app, "q-1");

        var request = new HttpRequestMessage(HttpMethod.Post, "/sinew/quarantine/q-1/discard") { Content = new StringContent("{ not json", Encoding.UTF8, "application/json") };
        request.Headers.Add(TestAuthHandler.Header, Operator);
        var unreadable = await app.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var oversized = await app.PostAsync("/sinew/quarantine/q-1/discard", new { note = new string('x', 1001) }, Operator);

        Assert.Equal(HttpStatusCode.BadRequest, unreadable.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);
        Assert.Equal("active", (await JsonAsync(await app.GetAsync("/sinew/quarantine/q-1", Operator))).GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("/sinew/quarantine/q-1/discard")]
    [InlineData("/sinew/quarantine/q-1/replay")]
    public async Task An_operator_with_no_subject_claim_cannot_replay_or_discard_because_nobody_could_be_recorded(string path)
    {
        await using var app = await StartAsync();
        await AddAsync(app, "q-1");

        var response = await app.PostAsync(path, new { }, OperatorWithoutSubject);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("active", (await JsonAsync(await app.GetAsync("/sinew/quarantine/q-1", Operator))).GetProperty("status").GetString());
    }

    [Fact]
    public async Task An_operator_with_no_subject_claim_can_still_list_and_read()
    {
        await using var app = await StartAsync();
        await AddAsync(app, "q-1");

        Assert.Equal(HttpStatusCode.OK, (await app.GetAsync("/sinew/quarantine", OperatorWithoutSubject)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.GetAsync("/sinew/quarantine/q-1", OperatorWithoutSubject)).StatusCode);
    }

    [Fact]
    public async Task A_replay_of_a_record_whose_consumer_this_service_does_not_run_says_so_and_leaves_it_active()
    {
        await using var app = await StartAsync();
        await AddAsync(app, "q-1", consumer: "ghost");

        var response = await app.PostAsync("/sinew/quarantine/q-1/replay", new { }, Operator);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("UnknownConsumer", (await JsonAsync(response)).GetProperty("outcome").GetString());
        Assert.Equal("active", (await JsonAsync(await app.GetAsync("/sinew/quarantine/q-1", Operator))).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_replay_of_an_unknown_ID_is_a_404_with_the_outcome()
    {
        await using var app = await StartAsync();

        var response = await app.PostAsync("/sinew/quarantine/q-9/replay", new { }, Operator);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("NotFound", (await JsonAsync(response)).GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task A_replay_of_a_record_that_was_already_resolved_is_a_409_with_the_outcome()
    {
        await using var app = await StartAsync();
        await AddAsync(app, "q-1");
        await app.PostAsync("/sinew/quarantine/q-1/discard", new { }, Operator);

        var response = await app.PostAsync("/sinew/quarantine/q-1/replay", new { }, Operator);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("NotActive", (await JsonAsync(response)).GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData(ReplayOutcome.Handled, 200)]
    [InlineData(ReplayOutcome.StillFailing, 200)]
    [InlineData(ReplayOutcome.NotFound, 404)]
    [InlineData(ReplayOutcome.NotActive, 409)]
    [InlineData(ReplayOutcome.UnknownConsumer, 409)]
    [InlineData(ReplayOutcome.Unreadable, 409)]
    [InlineData(ReplayOutcome.Released, 200)]
    [InlineData(ReplayOutcome.AlreadyInOutbox, 409)]
    public void Every_replay_outcome_has_a_status_code(ReplayOutcome outcome, int status)
    {
        Assert.Equal(status, QuarantineEndpoints.StatusOf(outcome));
    }

    [Fact]
    public void No_replay_outcome_is_left_without_a_status_code()
    {
        foreach (var outcome in Enum.GetValues<ReplayOutcome>())
        {
            Assert.InRange(QuarantineEndpoints.StatusOf(outcome), 200, 499);
        }
    }

    [Theory]
    [InlineData("GET", "/ops/sinew/quarantine", null, HttpStatusCode.Unauthorized)]
    [InlineData("POST", "/ops/sinew/quarantine/q-1/discard", null, HttpStatusCode.Unauthorized)]
    [InlineData("POST", "/ops/sinew/quarantine/q-1/replay", NotAnOperator, HttpStatusCode.Forbidden)]
    public async Task AllowAnonymous_on_an_enclosing_group_does_not_open_the_endpoints(string method, string path, string? caller, HttpStatusCode expected)
    {
        await using var app = await ShopApp.StartAsync(
            map => map.MapGroup("/ops").AllowAnonymous().MapSinewQuarantine(Policy),
            services =>
            {
                services.AddAuthorizationBuilder().AddPolicy(Policy, p => p.RequireAuthenticatedUser().RequireClaim("role", "quarantine-admin"));
                services.AddSinewMessaging(m =>
                {
                    m.ServiceName = "shop";
                    m.UseInMemoryStore();
                    m.UseInMemoryTransport();
                });
            });
        await AddAsync(app, "q-1");

        var response = await app.SendAsync(new HttpMethod(method), path, caller);

        Assert.Equal(expected, response.StatusCode);
        var still = await JsonAsync(await app.GetAsync("/ops/sinew/quarantine/q-1", Operator));
        Assert.Equal("active", still.GetProperty("status").GetString());
    }

    [Fact]
    public async Task The_endpoints_can_be_mapped_under_another_pattern()
    {
        await using var app = await ShopApp.StartAsync(
            map => map.MapSinewQuarantine(Policy, "/ops/parked"),
            services =>
            {
                services.AddAuthorizationBuilder().AddPolicy(Policy, p => p.RequireAuthenticatedUser());
                services.AddSinewMessaging(m =>
                {
                    m.ServiceName = "shop";
                    m.UseInMemoryStore();
                    m.UseInMemoryTransport();
                });
            });

        var response = await app.GetAsync("/ops/parked", Operator);
        var original = await app.GetAsync("/sinew/quarantine", Operator);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, original.StatusCode);
    }
}
