using System;
using System.Net;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Sinew.AspNetCore.Tests;

public class EndpointFailureTests
{
    private static readonly Guid Cart = Guid.Parse("00000000-0000-0000-0000-00000000c001");

    private static Task<ShopApp> StartAsync(string environment = "Production") => ShopApp.StartAsync(
        app =>
        {
            app.MapCommand<PlaceOrder, OrderReceipt>("/orders");
            app.MapCommand<Probe, string>("/probe/{mode}");
            app.MapQuery<GetOrderStatus, string>("/orders/{orderId}/status");
            app.MapQuery<SlowQuery, string>("/slow");
        },
        environment: environment);

    private static async Task<JsonElement> ReadProblemAsync(HttpResponseMessage response)
    {
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task Invalid_message_answers_400_with_the_validation_errors_by_field()
    {
        await using var app = await StartAsync();

        var response = await app.PostAsync("/orders", new { CartId = Cart, City = " " }, ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await ReadProblemAsync(response);
        Assert.Equal("One or more validation errors occurred.", problem.GetProperty("title").GetString());
        Assert.Equal("City is required.", problem.GetProperty("errors").GetProperty("City")[0].GetString());
        Assert.Equal("Invalid", problem.GetProperty("failure").GetString());
    }

    [Fact]
    public async Task Problem_is_still_written_when_the_application_did_not_call_AddProblemDetails()
    {
        await using var app = await ShopApp.StartAsync(web => web.MapCommand<PlaceOrder, OrderReceipt>("/orders"), addProblemDetails: false);

        var response = await app.PostAsync("/orders", new { CartId = Cart, City = " " }, ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await ReadProblemAsync(response);
        Assert.Equal("City is required.", problem.GetProperty("errors").GetProperty("City")[0].GetString());
        Assert.Equal("Invalid", problem.GetProperty("failure").GetString());
    }

    [Fact]
    public async Task Failure_raised_by_a_handler_as_Invalid_answers_400()
    {
        await using var app = await StartAsync();

        var response = await app.PostAsync("/probe/invalid", null, ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Quantity must be positive", (await ReadProblemAsync(response)).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Resource_that_does_not_exist_for_the_caller_answers_404()
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync($"/orders/{Cart}/status", ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("NotFound", (await ReadProblemAsync(response)).GetProperty("failure").GetString());
    }

    [Fact]
    public async Task Failure_raised_by_a_handler_as_NotFound_answers_404_with_its_detail()
    {
        await using var app = await StartAsync();

        var response = await app.PostAsync("/probe/notfound", null, ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("Cart 7 does not exist", (await ReadProblemAsync(response)).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Resource_authorizer_that_denies_answers_403()
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync($"/orders/{OwnOrdersOnly.ForbiddenOrder}/status", ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Resource_the_caller_owns_is_returned()
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync($"/orders/{OwnOrdersOnly.OwnedOrder}/status", ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Conflict_raised_by_a_handler_answers_409_with_its_detail()
    {
        await using var app = await StartAsync();

        var response = await app.PostAsync("/probe/conflict", null, ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await ReadProblemAsync(response);
        Assert.Equal("Cart already checked out", problem.GetProperty("detail").GetString());
        Assert.Equal("Conflict", problem.GetProperty("failure").GetString());
    }

    [Theory]
    [InlineData("invalid", "bad-quantity")]
    [InlineData("notfound", "no-such-cart")]
    [InlineData("conflict", "cart-checked-out")]
    [InlineData("shed", "overloaded")]
    public async Task The_code_of_a_handler_failure_is_written_to_the_response(string mode, string code)
    {
        await using var app = await StartAsync();

        var response = await app.PostAsync($"/probe/{mode}", null, ShopApp.Shopper);

        Assert.Equal(code, (await ReadProblemAsync(response)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_validation_failure_has_the_code_validation_failed()
    {
        await using var app = await StartAsync();

        var response = await app.PostAsync("/orders", new { CartId = Cart, City = " " }, ShopApp.Shopper);

        Assert.Equal("validation-failed", (await ReadProblemAsync(response)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_denial_never_carries_a_code()
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync($"/orders/{OwnOrdersOnly.ForbiddenOrder}/status", ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False((await ReadProblemAsync(response)).TryGetProperty("code", out _));
    }

    [Fact]
    public async Task An_unexpected_error_never_carries_a_code()
    {
        await using var app = await StartAsync("Development");

        var response = await app.PostAsync("/probe/boom", null, ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.False((await ReadProblemAsync(response)).TryGetProperty("code", out _));
    }

    [Fact]
    public async Task Shed_work_answers_503()
    {
        await using var app = await StartAsync();

        var response = await app.PostAsync("/probe/shed", null, ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("Shed", (await ReadProblemAsync(response)).GetProperty("failure").GetString());
    }

    [Fact]
    public async Task Unexpected_exception_answers_500_and_never_shows_the_exception_message()
    {
        await using var app = await StartAsync();

        var response = await app.PostAsync("/probe/boom", null, ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("hunter2", body, StringComparison.Ordinal);
        Assert.False(JsonElement.Parse(body).TryGetProperty("detail", out _));
    }

    [Fact]
    public async Task Unexpected_exception_includes_the_dispatcher_detail_in_Development()
    {
        await using var app = await StartAsync("Development");

        var response = await app.PostAsync("/probe/boom", null, ShopApp.Shopper);

        Assert.Equal("The handler failed unexpectedly.", (await ReadProblemAsync(response)).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Client_that_goes_away_cancels_the_handler_and_the_response_is_499()
    {
        var finished = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await ShopApp.StartAsync(webApp =>
        {
            webApp.Use(async (context, next) =>
            {
                await next(context);
                finished.TrySetResult(context.Response.StatusCode);
            });
            webApp.MapQuery<SlowQuery, string>("/slow");
        });
        using var cancel = new CancellationTokenSource();
        var request = new HttpRequestMessage(HttpMethod.Get, "/slow");
        request.Headers.Add(TestAuthHandler.Header, ShopApp.Shopper);

        var pending = app.Client.SendAsync(request, cancel.Token);
        await app.Handshake.Started.Task.WaitAsync(TestContext.Current.CancellationToken);
        await cancel.CancelAsync();

        Assert.Equal(499, await finished.Task.WaitAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Theory]
    [InlineData(FailureKind.Invalid, "bad", false, StatusCodes.Status400BadRequest)]
    [InlineData(FailureKind.Denied, "policy-denied", true, StatusCodes.Status403Forbidden)]
    [InlineData(FailureKind.Denied, "no-caller-context", false, StatusCodes.Status401Unauthorized)]
    [InlineData(FailureKind.NotFound, "resource-not-found", true, StatusCodes.Status404NotFound)]
    [InlineData(FailureKind.Conflict, "clash", true, StatusCodes.Status409Conflict)]
    [InlineData(FailureKind.Shed, "overloaded", true, StatusCodes.Status503ServiceUnavailable)]
    [InlineData(FailureKind.Shed, "deadline-expired", true, StatusCodes.Status504GatewayTimeout)]
    [InlineData(FailureKind.Error, "unhandled-exception", true, StatusCodes.Status500InternalServerError)]
    [InlineData(FailureKind.Error, "max-nesting-depth", true, StatusCodes.Status500InternalServerError)]
    public void Every_failure_kind_has_one_status(FailureKind kind, string code, bool authenticated, int expected)
    {
        var failure = HttpFailure.From(new DispatchProblem(kind, code, "detail"), authenticated, showErrorDetail: false);

        Assert.Equal(expected, failure.Status);
    }

    [Fact]
    public void Only_the_Error_kind_maps_to_500()
    {
        // A FailureKind added later falls into the default branch (500). This fails until its status is decided.
        foreach (var kind in Enum.GetValues<FailureKind>().Where(k => k != FailureKind.Error))
        {
            var failure = HttpFailure.From(new DispatchProblem(kind, "code"), authenticated: true, showErrorDetail: false);

            Assert.NotEqual(StatusCodes.Status500InternalServerError, failure.Status);
        }
    }
}
