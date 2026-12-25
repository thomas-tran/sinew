using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sinew.Messaging;
using Sinew.Transport.InMemory;

namespace Sinew.AspNetCore.Tests;

public sealed class ThrowingSkuConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new KeyNotFoundException("no such sku in the lookup table");

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}

[Access(Callers = CallerKinds.User)]
public sealed record LookUpSku([property: JsonConverter(typeof(ThrowingSkuConverter))] string Sku) : ICommand;

public sealed class LookUpSkuHandler : ICommandHandler<LookUpSku>
{
    public ValueTask HandleAsync(LookUpSku command, CancellationToken ct) => default;
}

/// <summary>Refusals of the HTTP binding and the operator endpoints that an attacker, not a well-behaved client, runs into.</summary>
public class SecurityHardeningTests
{
    private const string Policy = "Quarantine.Admin";
    private const string Operator = "sub=ops-1;role=quarantine-admin";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void AddMessaging(IServiceCollection services) => services.AddSinewMessaging(m =>
    {
        m.ServiceName = "shop";
        m.UseInMemoryStore();
        m.UseInMemoryTransport();
    });

    private static Task<ShopApp> QuarantineAppAsync(LogCapture? log = null) => ShopApp.StartAsync(
        app => app.MapSinewQuarantine(Policy),
        services =>
        {
            services.AddAuthorizationBuilder().AddPolicy(Policy, p => p.RequireAuthenticatedUser().RequireClaim("role", "quarantine-admin"));
            AddMessaging(services);
            if (log is not null)
            {
                services.AddSingleton<ILoggerProvider>(log);
            }
        });

    private static async Task AddRecordAsync(ShopApp app, string id)
    {
        await using var transaction = await app.Services.GetRequiredService<IMessageStore>().BeginTransactionAsync(Ct);
        await ((IQuarantineTransaction)transaction).AddQuarantineAsync(
            new QuarantineEntry
            {
                QuarantineId = id, Consumer = "inventory", MessageId = "m-1", Reason = "bad-sku", Description = "bad", DeliveryCount = 1, Envelope = new byte[] { 1 }, Payload = new byte[] { 1 },
            },
            Ct);
        await transaction.CommitAsync(Ct);
    }

    private static Task<HttpResponseMessage> DiscardAsync(ShopApp app, string? site, string? authorization = null, string claims = Operator)
    {
        // What a form on another site can send with the operator's cookie.
        var request = new HttpRequestMessage(HttpMethod.Post, "/sinew/quarantine/q-1/discard") { Content = new StringContent(string.Empty, Encoding.UTF8, "application/x-www-form-urlencoded") };
        request.Headers.Add(TestAuthHandler.Header, claims);
        if (site is not null)
        {
            request.Headers.Add("Sec-Fetch-Site", site);
        }

        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        return app.Client.SendAsync(request, Ct);
    }

    [Theory]
    [InlineData("cross-site")]
    [InlineData("same-site")]
    public async Task A_page_of_another_origin_cannot_discard_with_the_operators_cookie(string site)
    {
        await using var app = await QuarantineAppAsync();
        await AddRecordAsync(app, "q-1");

        var response = await DiscardAsync(app, site);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var record = await app.Services.GetRequiredService<QuarantineService>().GetAsync("q-1", Ct);
        Assert.Equal(QuarantineStatus.Active, record!.Status);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("same-origin", null)]
    [InlineData("none", null)]
    [InlineData("cross-site", "Bearer token")]
    public async Task A_tool_the_same_origin_or_a_page_that_holds_a_token_can_discard(string? site, string? authorization)
    {
        await using var app = await QuarantineAppAsync();
        await AddRecordAsync(app, "q-1");

        Assert.Equal(HttpStatusCode.NoContent, (await DiscardAsync(app, site, authorization)).StatusCode);
    }

    [Fact]
    public async Task Quarantine_responses_are_not_stored_by_a_cache()
    {
        await using var app = await QuarantineAppAsync();

        var response = await app.GetAsync("/sinew/quarantine", Operator);

        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Theory]
    [InlineData("cross-site", Operator, "cross-site-request")]
    [InlineData(null, "role=quarantine-admin", "no-subject")]
    public async Task A_refused_operator_request_is_logged(string? site, string claims, string reason)
    {
        var log = new LogCapture();
        await using var app = await QuarantineAppAsync(log);
        await AddRecordAsync(app, "q-1");

        await DiscardAsync(app, site, claims: claims);

        Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Sinew.Quarantine", StringComparison.Ordinal) && e.Message.Contains(reason, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_request_without_a_caller_is_logged()
    {
        var log = new LogCapture();
        await using var app = await ShopApp.StartAsync(a => a.MapCommand<LookUpSku>("/skus"), s => s.AddSingleton<ILoggerProvider>(log));

        var response = await app.PostAsync("/skus", new { Sku = "A" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("LookUpSku", StringComparison.Ordinal) && e.Message.Contains("no-caller-context", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("{\"sku\":\"A\"}")]
    [InlineData("{\"\\ud800\":\"A\"}")]
    public async Task A_body_that_makes_a_converter_or_the_reader_throw_is_400_without_the_exception_text(string body)
    {
        await using var app = await ShopApp.StartAsync(a => a.MapCommand<LookUpSku>("/skus"));
        var request = new HttpRequestMessage(HttpMethod.Post, "/skus") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add(TestAuthHandler.Header, ShopApp.Shopper);

        var response = await app.Client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain("lookup table", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Production", false)]
    [InlineData("Development", true)]
    public async Task A_missing_route_names_the_message_type_only_in_development(string environment, bool shown)
    {
        await using var app = await ShopApp.StartAsync(a => a.MapCommand<CallsMissingRoute>("/nested"), environment: environment);

        var response = await app.PostAsync("/nested", new { }, ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(shown, (await response.Content.ReadAsStringAsync(Ct)).Contains("NobodyHandlesThis", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_required_idempotency_key_is_required_when_middleware_set_the_caller()
    {
        await using var app = await ShopApp.StartAsync(
            a =>
            {
                a.Use((context, next) =>
                {
                    context.RequestServices.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.Create(CallerKind.User, "gateway", userId: "u-1"));
                    return next(context);
                });
                a.MapCommand<ReserveStock, Reservation>("/reservations").WithIdempotency(requireKey: true);
            },
            AddMessaging);

        var response = await app.PostAsync("/reservations", new { Sku = "A", Quantity = 1 });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_policy_that_names_authentication_schemes_is_reported_because_Sinew_does_not_run_them()
    {
        var log = new LogCapture();
        await using var app = await ShopApp.StartAsync(
            a => a.MapCommand<PlaceOrder, OrderReceipt>("/orders"),
            services =>
            {
                services.AddSingleton<ILoggerProvider>(log);
                services.AddAuthorizationBuilder().AddPolicy("Orders.Place", p => p.AddAuthenticationSchemes("Certificate").RequireAuthenticatedUser());
            });

        await app.PostAsync("/orders", new { CartId = Guid.NewGuid(), City = "Sydney" }, ShopApp.Shopper);
        await app.PostAsync("/orders", new { CartId = Guid.NewGuid(), City = "Sydney" }, ShopApp.Shopper);

        Assert.Single(log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Orders.Place", StringComparison.Ordinal) && e.Message.Contains("scheme", StringComparison.Ordinal));
    }
}

[Access(Callers = CallerKinds.User)]
public sealed record CallsMissingRoute : ICommand;

public sealed class CallsMissingRouteHandler(IDispatcher dispatcher) : ICommandHandler<CallsMissingRoute>
{
    public async ValueTask HandleAsync(CallsMissingRoute command, CancellationToken ct) => await dispatcher.SendAsync(new NobodyHandlesThis(), ct);

    private sealed record NobodyHandlesThis : ICommand;
}
