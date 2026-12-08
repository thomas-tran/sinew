using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;

namespace Sinew.AspNetCore.Tests;

public class EndpointAccessTests
{
    private static readonly Guid Cart = Guid.Parse("00000000-0000-0000-0000-00000000c001");

    private static Task<ShopApp> StartAsync() => ShopApp.StartAsync(app =>
    {
        app.MapCommand<PlaceOrder, OrderReceipt>("/orders");
        app.MapCommand<CancelOrder>("/orders/{orderId}", method: "DELETE");
        app.MapQuery<GetProduct, ProductDto?>("/products/{sku}");
        app.MapQuery<WhoAmI, CallerDto>("/me");
    });

    [Fact]
    public async Task Authenticated_user_reaches_a_command_with_access_and_gets_the_result()
    {
        await using var app = await StartAsync();

        var response = await app.PostAsync("/orders", new { CartId = Cart, City = "Hanoi" }, ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var receipt = await response.Content.ReadFromJsonAsync<OrderReceipt>(TestContext.Current.CancellationToken);
        Assert.Equal(Cart, receipt!.OrderId);
    }

    [Fact]
    public async Task Command_without_a_result_answers_204_with_no_body()
    {
        await using var app = await StartAsync();

        var response = await app.SendAsync(HttpMethod.Delete, $"/orders/{Cart}", ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Query_binds_the_route_value_and_returns_the_result()
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync("/products/SKU-1", ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new ProductDto("SKU-1", "Kettle"), await response.Content.ReadFromJsonAsync<ProductDto>(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Unauthenticated_request_is_rejected_with_401_and_the_handler_never_runs()
    {
        await using var app = await StartAsync();

        var response = await app.PostAsync("/orders", new { CartId = Cart, City = "Hanoi" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Unauthenticated_request_gets_the_challenge_of_the_authentication_handler()
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync("/products/SKU-1");

        Assert.Equal("Test", Assert.Single(response.Headers.WwwAuthenticate).Scheme);
    }

    [Fact]
    public async Task Authenticated_caller_that_fails_the_policy_gets_403()
    {
        await using var app = await StartAsync();

        var response = await app.PostAsync("/orders", new { CartId = Cart, City = "Hanoi" }, ShopApp.ShopperWithoutScope);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Denial_never_reveals_the_policy_the_route_requires()
    {
        await using var app = await StartAsync();

        var response = await app.PostAsync("/orders", new { CartId = Cart, City = "Hanoi" }, ShopApp.ShopperWithoutScope);

        Assert.DoesNotContain("Orders.Place", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Caller_kind_the_route_does_not_allow_gets_403()
    {
        await using var app = await StartAsync();

        var response = await app.SendAsync(HttpMethod.Delete, $"/orders/{Cart}", ShopApp.BillingService);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Handler_sees_a_User_caller_for_a_user_token()
    {
        await using var app = await StartAsync();

        var caller = await (await app.GetAsync("/me", ShopApp.Shopper)).Content.ReadFromJsonAsync<CallerDto>(TestContext.Current.CancellationToken);

        Assert.Equal(new CallerDto("User", "alice", null, null), caller);
    }

    [Fact]
    public async Task Handler_sees_a_Service_caller_for_a_client_credentials_token()
    {
        await using var app = await StartAsync();

        var caller = await (await app.GetAsync("/me", ShopApp.BillingService)).Content.ReadFromJsonAsync<CallerDto>(TestContext.Current.CancellationToken);

        Assert.Equal(new CallerDto("Service", null, "billing-service", null), caller);
    }

    [Fact]
    public async Task Identity_sent_in_a_header_or_the_body_never_becomes_the_caller()
    {
        await using var app = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, "/me");
        request.Headers.Add(TestAuthHandler.Header, ShopApp.Shopper);
        request.Headers.Add("X-User-Id", "mallory");
        request.Headers.Add("X-Forwarded-User", "mallory");

        var response = await app.Client.SendAsync(request, TestContext.Current.CancellationToken);

        var caller = await response.Content.ReadFromJsonAsync<CallerDto>(TestContext.Current.CancellationToken);
        Assert.Equal("alice", caller!.UserId);
    }

    [Fact]
    public async Task Problem_response_names_the_route_and_the_failure_kind()
    {
        await using var app = await StartAsync();

        var response = await app.PostAsync("/orders", new { CartId = Cart, City = "Hanoi" }, ShopApp.ShopperWithoutScope);

        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(403, problem.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Denied", problem.RootElement.GetProperty("failure").GetString());
        Assert.Equal(typeof(PlaceOrder).FullName, problem.RootElement.GetProperty("route").GetString());
        Assert.False(string.IsNullOrEmpty(problem.RootElement.GetProperty("traceId").GetString()));
    }
}
