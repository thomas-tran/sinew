using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;
using Sinew.Transport.InMemory;

namespace Sinew.AspNetCore.Tests;

/// <summary>The Idempotency-Key header on a mapped command: one execution per key, the stored response on a repeat.</summary>
public class EndpointIdempotencyTests
{
    private static readonly Guid Cart = Guid.Parse("00000000-0000-0000-0000-00000000c001");

    private static Task<ShopApp> StartAsync(bool requireKey = false, TimeSpan? window = null, RunCounter? counter = null) => ShopApp.StartAsync(
        app =>
        {
            app.MapCommand<ReserveStock, Reservation>("/reservations").WithIdempotency(requireKey, window);
            app.MapCommand<ReserveStock, Reservation>("/plain");
            app.MapCommand<CancelOrder>("/orders/{orderId}/cancel").WithIdempotency();
            app.MapCommand<PlaceOrder, OrderReceipt>("/orders").WithIdempotency();
        },
        services =>
        {
            services.AddSingleton(counter ?? new RunCounter());
            services.AddSinewMessaging(m =>
            {
                m.ServiceName = "shop";
                m.UseInMemoryStore();
                m.UseInMemoryTransport();
            });
        });

    private static Task<HttpResponseMessage> PostAsync(ShopApp app, string path, object body, string? key, string claims = ShopApp.Shopper)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add(TestAuthHandler.Header, claims);
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return app.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static bool Replayed(HttpResponseMessage response) => response.Headers.Contains("Idempotent-Replayed");

    private static async Task<string> BodyAsync(HttpResponseMessage response) => await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

    [Fact]
    public async Task A_repeat_with_the_same_key_and_body_returns_the_stored_response_and_does_not_run_the_handler()
    {
        var counter = new RunCounter();
        await using var app = await StartAsync(counter: counter);

        var first = await PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, "key-1");
        var repeat = await PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, "key-1");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal(await BodyAsync(first), await BodyAsync(repeat));
        Assert.False(Replayed(first));
        Assert.True(Replayed(repeat));
        Assert.Equal("true", repeat.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal("application/json", repeat.Content.Headers.ContentType?.MediaType);
        Assert.Equal(1, counter.Runs);
    }

    [Fact]
    public async Task Formatting_and_property_order_do_not_make_a_different_request()
    {
        var counter = new RunCounter();
        await using var app = await StartAsync(counter: counter);
        await PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, "key-1");

        var request = new HttpRequestMessage(HttpMethod.Post, "/reservations")
        {
            Content = new StringContent("{ \"quantity\": 1,\n \"sku\": \"A\" }", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(TestAuthHandler.Header, ShopApp.Shopper);
        request.Headers.Add("Idempotency-Key", "key-1");
        var repeat = await app.Client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.True(Replayed(repeat));
        Assert.Equal(1, counter.Runs);
    }

    [Fact]
    public async Task The_same_key_with_a_different_body_is_409_and_does_not_run_the_handler()
    {
        var counter = new RunCounter();
        await using var app = await StartAsync(counter: counter);
        await PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, "key-1");

        var reused = await PostAsync(app, "/reservations", new { Sku = "A", Quantity = 2 }, "key-1");

        Assert.Equal(HttpStatusCode.Conflict, reused.StatusCode);
        Assert.Equal("application/problem+json", reused.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await BodyAsync(reused));
        Assert.Contains("different request", problem.RootElement.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal("idempotency-key-reused", problem.RootElement.GetProperty("code").GetString());
        Assert.Equal(1, counter.Runs);
    }

    [Fact]
    public async Task Without_a_key_every_request_runs_and_nothing_is_stored()
    {
        var counter = new RunCounter();
        await using var app = await StartAsync(counter: counter);

        var first = await PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, key: null);
        var second = await PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, key: null);

        Assert.False(Replayed(first) || Replayed(second));
        Assert.Equal(2, counter.Runs);
    }

    [Fact]
    public async Task A_route_without_WithIdempotency_ignores_the_header()
    {
        var counter = new RunCounter();
        await using var app = await StartAsync(counter: counter);

        await PostAsync(app, "/plain", new { Sku = "A", Quantity = 1 }, "key-1");
        var second = await PostAsync(app, "/plain", new { Sku = "A", Quantity = 1 }, "key-1");

        Assert.False(Replayed(second));
        Assert.Equal(2, counter.Runs);
    }

    [Fact]
    public async Task A_missing_key_is_400_when_the_route_requires_one()
    {
        var counter = new RunCounter();
        await using var app = await StartAsync(requireKey: true, counter: counter);

        var response = await PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, key: null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = JsonDocument.Parse(await BodyAsync(response));
        Assert.Equal("Idempotency-Key is required on this route.", problem.RootElement.GetProperty("errors").GetProperty("Idempotency-Key")[0].GetString());
        Assert.Equal(0, counter.Runs);
    }

    [Theory]
    [InlineData("has\ttab")]
    public async Task A_malformed_key_is_400(string key)
    {
        await using var app = await StartAsync();

        var response = await PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, key);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_key_longer_than_255_characters_is_400()
    {
        await using var app = await StartAsync();

        var response = await PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, new string('k', 256));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Another_caller_using_the_same_key_gets_its_own_execution()
    {
        var counter = new RunCounter();
        await using var app = await StartAsync(counter: counter);
        await PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, "key-1");

        var bob = await PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, "key-1", "sub=bob;scope=orders.write");

        Assert.False(Replayed(bob));
        Assert.Equal(2, counter.Runs);
    }

    [Fact]
    public async Task The_same_key_on_another_route_is_a_separate_receipt()
    {
        var counter = new RunCounter();
        await using var app = await StartAsync(counter: counter);
        await PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, "key-1");

        var cancel = await PostAsync(app, $"/orders/{Cart}/cancel", new { }, "key-1");

        Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
        Assert.False(Replayed(cancel));
    }

    [Fact]
    public async Task A_failed_request_stores_nothing_so_the_retry_runs_again()
    {
        var counter = new RunCounter();
        await using var app = await StartAsync(counter: counter);

        var failed = await PostAsync(app, "/reservations", new { Sku = "boom", Quantity = 1 }, "key-1");
        var retry = await PostAsync(app, "/reservations", new { Sku = "boom", Quantity = 1 }, "key-1");

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, retry.StatusCode);
        Assert.False(Replayed(retry));
        Assert.Equal(2, counter.Runs);
    }

    [Fact]
    public async Task A_204_response_is_replayed_as_204()
    {
        await using var app = await StartAsync();

        var first = await PostAsync(app, $"/orders/{Cart}/cancel", new { }, "key-1");
        var repeat = await PostAsync(app, $"/orders/{Cart}/cancel", new { }, "key-1");

        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, repeat.StatusCode);
        Assert.True(Replayed(repeat));
    }

    [Fact]
    public async Task Concurrent_duplicates_run_the_handler_once_and_all_get_the_same_response()
    {
        var counter = new RunCounter();
        await using var app = await StartAsync(counter: counter);

        var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(
            () => PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, "key-1"), TestContext.Current.CancellationToken)));

        Assert.Equal(1, counter.Runs);
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(1, responses.Count(r => !Replayed(r)));
        var bodies = await Task.WhenAll(responses.Select(BodyAsync));
        Assert.Single(bodies.Distinct());
    }

    [Fact]
    public async Task A_duplicate_that_outwaits_the_first_request_is_409_with_Retry_After()
    {
        var counter = new RunCounter { Gate = new TaskCompletionSource() };
        await using var app = await StartAsync(counter: counter);
        var first = PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, "key-1");
        await counter.Entered.Task;
        var duplicate = PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, "key-1");
        // The duplicate arms its wait on the fake clock when its request first runs, and an Advance before that fires nothing.
        // Advance in small steps until it gives up; the guard turns a hang into a failure.
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        using var ticker = new PeriodicTimer(TimeSpan.FromMilliseconds(2));
        while (!duplicate.IsCompleted)
        {
            await ticker.WaitForNextTickAsync(guard.Token);
            app.Time.Advance(TimeSpan.FromSeconds(1));
        }

        var timedOut = await duplicate;
        counter.Gate.SetResult();
        var completed = await first;

        Assert.Equal(HttpStatusCode.Conflict, timedOut.StatusCode);
        Assert.True(timedOut.Headers.Contains("Retry-After"));
        using var problem = JsonDocument.Parse(await BodyAsync(timedOut));
        Assert.Equal("idempotency-key-in-flight", problem.RootElement.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        Assert.Equal(1, counter.Runs);
    }

    [Fact]
    public async Task A_receipt_expires_after_the_route_window()
    {
        var counter = new RunCounter();
        await using var app = await StartAsync(window: TimeSpan.FromHours(1), counter: counter);
        await PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, "key-1");

        app.Time.Advance(TimeSpan.FromMinutes(59));
        var within = await PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, "key-1");
        app.Time.Advance(TimeSpan.FromMinutes(2));
        var after = await PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, "key-1");

        Assert.True(Replayed(within));
        Assert.False(Replayed(after));
        Assert.Equal(2, counter.Runs);
    }

    [Fact]
    public async Task An_anonymous_caller_is_refused_before_any_receipt_is_touched()
    {
        var counter = new RunCounter();
        await using var app = await StartAsync(counter: counter);
        var request = new HttpRequestMessage(HttpMethod.Post, "/reservations") { Content = JsonContent.Create(new { Sku = "A", Quantity = 1 }) };
        request.Headers.Add("Idempotency-Key", "key-1");

        var response = await app.Client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, counter.Runs);
    }

    [Fact]
    public async Task A_repeat_from_a_caller_that_lost_the_policy_is_denied_instead_of_answered_from_the_receipt()
    {
        await using var app = await StartAsync();
        var order = new { CartId = Cart, City = "Sydney" };

        var first = await PostAsync(app, "/orders", order, "key-1", ShopApp.Shopper);
        var repeat = await PostAsync(app, "/orders", order, "key-1", ShopApp.ShopperWithoutScope);
        var again = await PostAsync(app, "/orders", order, "key-1", ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, repeat.StatusCode);
        Assert.False(Replayed(repeat));
        Assert.DoesNotContain(Cart.ToString(), await BodyAsync(repeat), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.True(Replayed(again));
    }

    [Fact]
    public async Task A_route_that_asks_for_idempotency_without_messaging_registered_fails_with_a_clear_message()
    {
        await using var app = await ShopApp.StartAsync(
            a => a.MapCommand<ReserveStock, Reservation>("/reservations").WithIdempotency(),
            s => s.AddSingleton(new RunCounter()),
            environment: "Development");

        var response = await PostAsync(app, "/reservations", new { Sku = "A", Quantity = 1 }, "key-1");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("AddSinewMessaging", await BodyAsync(response), StringComparison.Ordinal);
    }
}
