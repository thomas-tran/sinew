using System;
using System.Net;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Sinew.AspNetCore.Tests;

[ApiController]
[Route("controller")]
public sealed class CallerController(IDispatcher dispatcher) : ControllerBase
{
    [HttpGet("me")]
    public async Task<ActionResult<CallerDto>> Me(CancellationToken ct) => Answer(await dispatcher.TrySendAsync<CallerDto>(new WhoAmI(), ct));

    [HttpGet("me/timeout")]
    [RequestTimeout(5000)]
    public Task<ActionResult<CallerDto>> MeWithTimeout(CancellationToken ct) => Me(ct);

    [HttpGet("me/other-scheme")]
    [Authorize(AuthenticationSchemes = SinewCallerTests.OtherScheme)]
    public Task<ActionResult<CallerDto>> MeWithOtherScheme(CancellationToken ct) => Me(ct);

    private ActionResult<CallerDto> Answer(DispatchResult<CallerDto> result) =>
        result.Problem is { } problem ? StatusCode(StatusCodes.Status403Forbidden, problem.Code) : result.Value!;
}

/// <summary>An endpoint that Sinew did not map (a controller, a hand-written handler) gets the caller a mapped route would get.</summary>
public class SinewCallerTests
{
    public const string OtherScheme = "Other";

    private const string Billing = "11111111-1111-1111-1111-111111111111";
    private const string Stranger = "99999999-9999-9999-9999-999999999999";
    private const string NoCaller = "no-caller-context";

    private static Task<ShopApp> StartAsync(Action<WebApplication>? pipeline = null, Action<IServiceCollection>? services = null, Action<WebApplication>? first = null) =>
        ShopApp.StartAsync(
            app =>
            {
                pipeline?.Invoke(app);
                app.MapQuery<WhoAmI, CallerDto>("/mapped/me");
                app.MapControllers();
                app.MapGet("/handler/me", HandlerAsync);
            },
            s =>
            {
                s.AddControllers().AddApplicationPart(typeof(CallerController).Assembly);
                s.AddAuthentication().AddScheme<AuthenticationSchemeOptions, OtherSchemeHandler>(OtherScheme, null);
                services?.Invoke(s);
            },
            first: first);

    private static async Task<IResult> HandlerAsync(IDispatcher dispatcher, CancellationToken ct)
    {
        var result = await dispatcher.TrySendAsync<CallerDto>(new WhoAmI(), ct);
        return result.Problem is { } problem ? Results.Json(problem.Code, statusCode: StatusCodes.Status403Forbidden) : Results.Ok(result.Value);
    }

    private static async Task<CallerDto> CallerAsync(ShopApp app, string path, string claims)
    {
        var response = await app.GetAsync(path, claims);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CallerDto>(TestContext.Current.CancellationToken))!;
    }

    private static async Task AssertDeniedAsync(ShopApp app, string path, string? claims = null)
    {
        var response = await app.GetAsync(path, claims);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(NoCaller, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_the_opt_in_a_controller_has_no_caller()
    {
        await using var app = await StartAsync();

        await AssertDeniedAsync(app, "/controller/me", ShopApp.Shopper);
    }

    [Theory]
    [InlineData("sub=alice")]
    [InlineData("client_id=billing-service")]
    [InlineData("sub=service-principal;azp=" + Stranger + ";idtyp=app")]
    [InlineData("sub=service-principal;azp=" + Billing)]
    [InlineData("sub=alice;scp=orders.read;azp=" + Stranger)]
    public async Task An_endpoint_gets_the_same_caller_as_a_mapped_route(string claims)
    {
        await using var app = await StartAsync(
            a => a.UseSinewCaller(),
            s => s.AddSinewEntraAppOnly(o =>
            {
                o.ReportOnly = true;
                o.AllowedApplications.Add(Billing);
            }));

        var mapped = await CallerAsync(app, "/mapped/me", claims);

        Assert.Equal(mapped, await CallerAsync(app, "/controller/me", claims));
        Assert.Equal(mapped, await CallerAsync(app, "/handler/me", claims));
    }

    [Theory]
    [InlineData("/controller/me")]
    [InlineData("/handler/me")]
    public async Task An_unauthenticated_request_has_no_caller(string path)
    {
        await using var app = await StartAsync(a => a.UseSinewCaller());

        await AssertDeniedAsync(app, path);
    }

    [Theory]
    [InlineData("roles=Orders.Read")]
    [InlineData("sub=service-principal;azp=" + Stranger)]
    public async Task A_token_that_a_mapped_route_refuses_gives_no_caller(string claims)
    {
        await using var app = await StartAsync(a => a.UseSinewCaller(), s => s.AddSinewEntraAppOnly(o => o.AllowedApplications.Add(Billing)));

        Assert.Equal(HttpStatusCode.Forbidden, (await app.GetAsync("/mapped/me", claims)).StatusCode);
        await AssertDeniedAsync(app, "/controller/me", claims);
    }

    [Fact]
    public async Task The_request_timeout_of_the_action_becomes_the_deadline_of_the_caller()
    {
        await using var app = await StartAsync(
            a =>
            {
                a.UseRequestTimeouts();
                a.UseSinewCaller();
            },
            s => s.AddRequestTimeouts());

        Assert.Equal(app.Time.GetUtcNow().AddSeconds(5), (await CallerAsync(app, "/controller/me/timeout", ShopApp.Shopper)).Deadline);
    }

    [Fact]
    public async Task A_caller_that_is_already_set_is_kept()
    {
        await using var app = await StartAsync(a =>
        {
            a.Use((context, next) =>
            {
                context.RequestServices.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.Create(CallerKind.Service, "test", serviceId: "gateway"));
                return next(context);
            });
            a.UseSinewCaller();
        });

        Assert.Equal("gateway", (await CallerAsync(app, "/controller/me", ShopApp.Shopper)).ServiceId);
    }

    [Fact]
    public async Task The_caller_is_the_principal_that_authorization_established_even_when_registered_before_authentication()
    {
        await using var app = await StartAsync(first: a => a.UseSinewCaller());

        Assert.Equal("alice", (await CallerAsync(app, "/controller/me", ShopApp.Shopper)).UserId);
        Assert.Equal("other-user", (await CallerAsync(app, "/controller/me/other-scheme", ShopApp.Shopper)).UserId);
    }

    [Fact]
    public async Task Registered_before_routing_it_gives_no_caller()
    {
        await using var app = await StartAsync(first: a =>
        {
            a.UseSinewCaller();
            a.UseRouting();
        });

        await AssertDeniedAsync(app, "/controller/me", ShopApp.Shopper);
    }

    [Fact]
    public async Task A_mapped_route_keeps_computing_its_own_caller_once()
    {
        var log = new LogCapture();
        await using var app = await StartAsync(
            a =>
            {
                a.UseRequestTimeouts();
                a.UseSinewCaller();
            },
            s =>
            {
                s.AddRequestTimeouts(o => o.DefaultPolicy = new RequestTimeoutPolicy { Timeout = TimeSpan.FromSeconds(30) });
                s.AddSinewEntraAppOnly(o => o.AllowedApplications.Add(Billing));
                s.AddLogging(b => b.AddProvider(log));
            });

        Assert.Equal(app.Time.GetUtcNow().AddSeconds(30), (await CallerAsync(app, "/mapped/me", ShopApp.Shopper)).Deadline);

        await app.GetAsync("/mapped/me", $"sub=oid;azp={Stranger}");
        Assert.Single(log.Entries, e => e.Message.Contains(Stranger, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_endpoint_keeps_its_route_and_metadata()
    {
        await using var app = await StartAsync(a =>
        {
            a.UseSinewCaller();
            a.MapGet("/orders/{id}", (HttpContext context) =>
                ((RouteEndpoint)context.GetEndpoint()!).RoutePattern.RawText + "|" + context.GetEndpoint()!.Metadata.GetMetadata<IEndpointNameMetadata>()!.EndpointName).WithName("get-order");
        });

        var response = await app.GetAsync("/orders/7", ShopApp.Shopper);

        Assert.Equal("/orders/{id}|get-order", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_request_that_matches_no_endpoint_still_answers_404()
    {
        await using var app = await StartAsync(a => a.UseSinewCaller());

        Assert.Equal(HttpStatusCode.NotFound, (await app.GetAsync("/nowhere", ShopApp.Shopper)).StatusCode);
    }

    [Fact]
    public void Without_AddSinew_it_is_refused_at_startup()
    {
        var app = WebApplication.CreateBuilder().Build();

        var failure = Assert.Throws<InvalidOperationException>(() => app.UseSinewCaller());

        Assert.Contains("AddSinew()", failure.Message, StringComparison.Ordinal);
    }
}
