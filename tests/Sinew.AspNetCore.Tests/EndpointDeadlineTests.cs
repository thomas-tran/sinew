using System;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.AspNetCore.Tests;

public class EndpointDeadlineTests
{
    private static Task<ShopApp> StartAsync(bool useRequestTimeouts = true) => ShopApp.StartAsync(
        app =>
        {
            if (useRequestTimeouts)
            {
                app.UseRequestTimeouts();
            }

            app.MapQuery<WhoAmI, CallerDto>("/me/explicit").WithRequestTimeout(TimeSpan.FromSeconds(5));
            app.MapQuery<WhoAmI, CallerDto>("/me/named").WithRequestTimeout("short");
            app.MapQuery<WhoAmI, CallerDto>("/me/default");
            app.MapQuery<WhoAmI, CallerDto>("/me/none").DisableRequestTimeout();
        },
        services: s => s.AddRequestTimeouts(o =>
        {
            o.DefaultPolicy = new RequestTimeoutPolicy { Timeout = TimeSpan.FromSeconds(30) };
            o.AddPolicy("short", TimeSpan.FromSeconds(2));
        }));

    private static async Task<DateTimeOffset?> DeadlineAsync(ShopApp app, string path)
    {
        var response = await app.GetAsync(path, ShopApp.Shopper);
        return (await response.Content.ReadFromJsonAsync<CallerDto>(TestContext.Current.CancellationToken))!.Deadline;
    }

    [Fact]
    public async Task Request_timeout_of_the_endpoint_becomes_the_deadline_of_the_caller()
    {
        await using var app = await StartAsync();

        Assert.Equal(app.Time.GetUtcNow().AddSeconds(5), await DeadlineAsync(app, "/me/explicit"));
    }

    [Fact]
    public async Task Named_request_timeout_policy_becomes_the_deadline_of_the_caller()
    {
        await using var app = await StartAsync();

        Assert.Equal(app.Time.GetUtcNow().AddSeconds(2), await DeadlineAsync(app, "/me/named"));
    }

    [Fact]
    public async Task Default_request_timeout_policy_applies_to_an_endpoint_without_its_own()
    {
        await using var app = await StartAsync();

        Assert.Equal(app.Time.GetUtcNow().AddSeconds(30), await DeadlineAsync(app, "/me/default"));
    }

    [Fact]
    public async Task Endpoint_with_timeouts_disabled_has_no_deadline()
    {
        await using var app = await StartAsync();

        Assert.Null(await DeadlineAsync(app, "/me/none"));
    }

    [Fact]
    public async Task Without_the_request_timeout_middleware_there_is_no_deadline()
    {
        await using var app = await StartAsync(useRequestTimeouts: false);

        Assert.Null(await DeadlineAsync(app, "/me/explicit"));
    }
}
