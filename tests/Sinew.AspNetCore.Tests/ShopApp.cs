using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Sinew.AspNetCore.Tests;

/// <summary>An in-memory web host with the shop's messages, real ASP.NET Core authentication and authorization, and a fake clock.</summary>
internal sealed class ShopApp : IAsyncDisposable
{
    public const string Shopper = "sub=alice;scope=orders.write";
    public const string ShopperWithoutScope = "sub=alice";
    public const string BillingService = "client_id=billing-service;scope=orders.write";

    private readonly WebApplication _app;

    private ShopApp(WebApplication app, FakeTimeProvider time, Handshake handshake)
    {
        _app = app;
        Time = time;
        Handshake = handshake;
        Client = app.GetTestClient();
    }

    public HttpClient Client { get; }

    public FakeTimeProvider Time { get; }

    public Handshake Handshake { get; }

    public IServiceProvider Services => _app.Services;

    public static async Task<ShopApp> StartAsync(
        Action<WebApplication> map,
        Action<IServiceCollection>? services = null,
        string environment = "Production",
        bool addSinewAspNetCore = true,
        bool addProblemDetails = true,
        Action<WebApplication>? first = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();

        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero));
        var handshake = new Handshake();
        builder.Services.AddSingleton<TimeProvider>(time);
        builder.Services.AddSingleton(handshake);
        builder.Services.AddAuthentication(TestAuthHandler.SchemeName).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, null);
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy("Orders.Place", p => p.RequireAuthenticatedUser().RequireClaim("scope", "orders.write"));
        if (addProblemDetails)
        {
            builder.Services.AddProblemDetails();
        }

        builder.Services.AddSingleton<RunCounter>();
        builder.Services.AddSinew().AddTestsModule();
        if (addSinewAspNetCore)
        {
            builder.Services.AddSinewAspNetCore();
        }

        services?.Invoke(builder.Services);

        var app = builder.Build();
        first?.Invoke(app);
        app.UseAuthentication();
        app.UseAuthorization();
        map(app);
        await app.StartAsync();
        return new ShopApp(app, time, handshake);
    }

    /// <summary>The endpoint that was mapped with this route pattern.</summary>
    public RouteEndpoint Endpoint(string pattern) =>
        _app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().Single(e => e.RoutePattern.RawText == pattern);

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? claims = null, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (claims is not null)
        {
            request.Headers.Add(TestAuthHandler.Header, claims);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    public Task<HttpResponseMessage> GetAsync(string path, string? claims = null) => SendAsync(HttpMethod.Get, path, claims);

    public Task<HttpResponseMessage> PostAsync(string path, object? body, string? claims = null) => SendAsync(HttpMethod.Post, path, claims, body);

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
    }
}
