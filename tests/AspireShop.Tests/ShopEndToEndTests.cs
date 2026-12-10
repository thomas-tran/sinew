using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace AspireShop.Tests;

/// <summary>
/// The scenarios of the sample, end to end over HTTP, PostgreSQL and Azurite. They share one fixture, so each uses its own SKU and
/// idempotency key. Run without them using <c>--filter-not-trait "Category=Integration"</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ShopEndToEndTests(ShopFixture shop)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<HttpResponseMessage> Send(HttpClient client, HttpRequestMessage request) => client.SendAsync(request, Ct);

    private sealed record Receipt(Guid OrderId);

    private sealed record View(Guid OrderId, string Sku, int Quantity, string Status, string? StatusReason);

    private sealed record Stock(string Sku, int OnHand, int ReservedOrders);

    private sealed record QuarantineItem(string QuarantineId, string Reason, string Status);

    private void RequireShop()
    {
        // Docker missing, or only Windows containers: skip, with the cause in the message, rather than fail the run.
        Assert.SkipUnless(shop.StartFailure is null, $"The containers or services did not start (is a Docker daemon with Linux containers running?): {shop.StartFailure?.Message}");
    }

    private static HttpRequestMessage Request(HttpMethod method, string uri, string claims, object? body = null, string? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Add("X-Demo-Claims", claims);
        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return request;
    }

    private async Task<Guid> PlaceAsync(string sku, string key, int quantity = 1)
    {
        using var response = await Send(shop.OrderApi, Request(HttpMethod.Post, "/orders", "sub=alice;scope=orders.write",
            new { sku, quantity, customerEmail = "alice@example.com", shippingAddress = "1 Main Street" }, key));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Receipt>(Ct))!.OrderId;
    }

    private async Task<View> GetAsync(Guid id)
    {
        using var response = await Send(shop.OrderApi, Request(HttpMethod.Get, $"/orders/{id}", "sub=alice;scope=orders.read"));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<View>(Ct))!;
    }

    private async Task<View> WaitForStatusAsync(Guid id, string status)
    {
        var until = DateTime.UtcNow + Patience;
        View view;
        do
        {
            view = await GetAsync(id);
            if (view.Status == status)
            {
                return view;
            }

            await Task.Delay(250, Ct);
        }
        while (DateTime.UtcNow < until);
        throw new Xunit.Sdk.XunitException($"Order {id} is '{view.Status}' ({view.StatusReason}) after {Patience}, expected '{status}'.");
    }

    private async Task<Stock> StockAsync(string sku)
    {
        using var response = await Send(shop.Inventory, Request(HttpMethod.Get, $"/admin/stock/{sku}", "sub=ops;role=inventory-admin"));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Stock>(Ct))!;
    }

    [Fact]
    public async Task One_order_is_one_trace_through_the_order_api_the_saga_and_inventory()
    {
        RequireShop();

        const string sku = "SKU-TRACE";
        using (var put = await Send(shop.Inventory, Request(HttpMethod.Put, $"/admin/products/{sku}", "sub=ops;role=inventory-admin", new { onHand = 50 })))
        {
            put.EnsureSuccessStatusCode();
        }

        // The services run in this process, so a listener sees the spans of all three. Each hop carries the trace context in the envelope.
        var finished = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Sinew",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = finished.Add,
        };
        ActivitySource.AddActivityListener(listener);

        var id = await PlaceAsync(sku, "trace-1");
        await WaitForStatusAsync(id, "confirmed");

        string[] hops =
        [
            "dispatch AspireShop.OrderApi.PlaceOrder",
            "process orders.order-placed",
            "process inventory.stock-reservation-requested",
            "process inventory.stock-reserved",
        ];

        var until = DateTime.UtcNow + Patience;
        while (!finished.GroupBy(a => a.TraceId).Any(t => hops.All(hop => t.Any(a => a.DisplayName == hop))) && DateTime.UtcNow < until)
        {
            await Task.Delay(250, Ct);
        }

        Assert.Contains(
            finished.GroupBy(a => a.TraceId),
            trace => hops.All(hop => trace.Any(a => a.DisplayName == hop)));
    }

    [Fact]
    public async Task Order_for_stocked_sku_is_confirmed_and_stock_is_reserved_once()
    {
        RequireShop();

        // A SKU of its own: other tests order SKU-1 and their reservations land at any moment, which would move this count.
        const string sku = "SKU-ONCE";
        using (var put = await Send(shop.Inventory, Request(HttpMethod.Put, $"/admin/products/{sku}", "sub=ops;role=inventory-admin", new { onHand = 50 })))
        {
            put.EnsureSuccessStatusCode();
        }

        var before = await StockAsync(sku);

        var id = await PlaceAsync(sku, "once-1", quantity: 2);
        await WaitForStatusAsync(id, "confirmed");

        // The queue is at-least-once, yet the event took effect once: two units left stock and one reservation exists.
        var after = await StockAsync(sku);
        Assert.Equal(before.OnHand - 2, after.OnHand);
        Assert.Equal(before.ReservedOrders + 1, after.ReservedOrders);

        // The batch writer closes a batch after up to a second, so the notification row can trail the status change.
        var until = DateTime.UtcNow + Patience;
        var kinds = "";
        while (!kinds.Contains("order-confirmed", StringComparison.Ordinal) && DateTime.UtcNow < until)
        {
            using var notifications = await Send(shop.Notifications, Request(HttpMethod.Get, $"/orders/{id}/notifications", "sub=x;scope=notifications.read"));
            kinds = await notifications.Content.ReadAsStringAsync(Ct);
            await Task.Delay(250, Ct);
        }

        Assert.Contains("order-confirmed", kinds, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Repeating_a_post_with_the_same_idempotency_key_returns_the_same_order()
    {
        RequireShop();
        var first = await PlaceAsync("SKU-1", "same-key");
        var second = await PlaceAsync("SKU-1", "same-key");
        Assert.Equal(first, second);
    }

    [Fact]
    public async Task Post_without_a_key_or_credentials_is_refused()
    {
        RequireShop();
        using var noKey = await Send(shop.OrderApi, Request(HttpMethod.Post, "/orders", "sub=alice;scope=orders.write",
            new { sku = "SKU-1", quantity = 1, customerEmail = "a@example.com", shippingAddress = "x" }));
        Assert.Equal(HttpStatusCode.BadRequest, noKey.StatusCode);

        using var anonymous = await shop.OrderApi.GetAsync($"/orders/{Guid.NewGuid()}", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Fact]
    public async Task Poison_message_is_quarantined_then_replayed_after_the_catalog_is_fixed()
    {
        RequireShop();
        const string sku = "SKU-POISON";
        var known = await ActiveUnknownSkuIdsAsync();
        var id = await PlaceAsync(sku, "poison-1");

        // The inventory consumer rejects the reservation: the SKU is not in the catalog. It is quarantined, not retried forever.
        QuarantineItem? item = null;
        var until = DateTime.UtcNow + Patience;
        while (item is null && DateTime.UtcNow < until)
        {
            item = Array.Find(await ActiveUnknownSkuAsync(), i => !known.Contains(i.QuarantineId));
            if (item is null)
            {
                await Task.Delay(250, Ct);
            }
        }

        Assert.NotNull(item);
        Assert.Equal("placed", (await GetAsync(id)).Status);

        // Fix the cause, then replay: the same message now succeeds, inside the saga timeout, so the order confirms.
        using (var put = await Send(shop.Inventory, Request(HttpMethod.Put, $"/admin/products/{sku}", "sub=ops;role=inventory-admin", new { onHand = 5 })))
        {
            put.EnsureSuccessStatusCode();
        }

        using (var replay = await Send(shop.Inventory, Request(HttpMethod.Post, $"/admin/quarantine/{item.QuarantineId}/replay", "sub=ops;role=inventory-admin")))
        {
            replay.EnsureSuccessStatusCode();
        }

        await WaitForStatusAsync(id, "confirmed");
        Assert.Equal(4, (await StockAsync(sku)).OnHand);
    }

    [Fact]
    public async Task Saga_times_out_and_cancels_an_order_that_is_never_answered()
    {
        RequireShop();

        // The SKU is unknown and nobody replays the quarantined request, so no answer arrives and the saga's timeout fires.
        var id = await PlaceAsync("SKU-GHOST", "timeout-1");
        var view = await WaitForStatusAsync(id, "cancelled");
        Assert.Equal("timeout", view.StatusReason);
    }

    [Fact]
    public async Task Retention_deletes_sent_outbox_rows()
    {
        RequireShop();
        var id = await PlaceAsync("SKU-1", "retention-1");
        await WaitForStatusAsync(id, "confirmed");

        // SentOutbox is five seconds in this fixture and the sweep runs every two. Status 1 is a sent row.
        var until = DateTime.UtcNow + Patience;
        long remaining;
        do
        {
            await using var connection = new NpgsqlConnection(shop.OrdersConnectionString);
            await connection.OpenAsync(Ct);
            await using var count = new NpgsqlCommand("SELECT count(*) FROM orders.outbox WHERE status = 1", connection);
            remaining = (long)(await count.ExecuteScalarAsync(Ct))!;
            if (remaining == 0)
            {
                break;
            }

            await Task.Delay(500, Ct);
        }
        while (DateTime.UtcNow < until);
        Assert.Equal(0, remaining);
    }

    [Fact]
    public async Task The_sinew_tool_lists_and_replays_a_quarantined_message_of_the_running_service()
    {
        RequireShop();
        const string sku = "SKU-CLI";
        var known = await ActiveUnknownSkuIdsAsync();
        var id = await PlaceAsync(sku, "cli-1");
        var endpoint = new Uri(shop.Inventory.BaseAddress!, "/admin/quarantine").ToString();
        const string token = "sub=ops;role=inventory-admin";

        string? quarantineId = null;
        var until = DateTime.UtcNow + Patience;
        while (quarantineId is null && DateTime.UtcNow < until)
        {
            var (code, output, listError) = await RunToolAsync(token, "list", "--reason", "unknown-sku", "--json", "--url", endpoint);
            Assert.True(code == 0, $"sinew quarantine list exited {code}. Output: {output} Error: {listError}");
            using var listed = JsonDocument.Parse(output);
            foreach (var item in listed.RootElement.EnumerateArray())
            {
                var candidate = item.GetProperty("quarantineId").GetString()!;
                if (!known.Contains(candidate))
                {
                    quarantineId = candidate;
                }
            }

            if (quarantineId is null)
            {
                await Task.Delay(250, Ct);
            }
        }

        Assert.NotNull(quarantineId);

        var (anonymous, _, anonymousError) = await RunToolAsync("sub=alice", "list", "--url", endpoint);
        Assert.True(anonymous == 2 && anonymousError.Contains("403"), $"Expected exit code 2 and a 403, got {anonymous}: {anonymousError}");

        using (var put = await Send(shop.Inventory, Request(HttpMethod.Put, $"/admin/products/{sku}", token, new { onHand = 3 })))
        {
            put.EnsureSuccessStatusCode();
        }

        var (replayed, replayOutput, replayError) = await RunToolAsync(token, "replay", quarantineId, "--url", endpoint);
        Assert.True(replayed == 0, replayOutput + replayError);

        await WaitForStatusAsync(id, "confirmed");
        var (again, _, _) = await RunToolAsync(token, "replay", quarantineId, "--url", endpoint);
        Assert.True(again != 0, "A second replay of the same message exited 0.");
    }

    // The scenarios share one inventory database, so a record of an earlier test may still be active: a test takes only the record that appears after it placed its order.
    private async Task<QuarantineItem[]> ActiveUnknownSkuAsync()
    {
        using var list = await Send(shop.Inventory, Request(HttpMethod.Get, "/admin/quarantine", "sub=ops;role=inventory-admin"));
        var items = (await list.Content.ReadFromJsonAsync<QuarantineItem[]>(Ct))!;
        return Array.FindAll(items, i => i.Reason == "unknown-sku" && i.Status == "active");
    }

    private async Task<HashSet<string>> ActiveUnknownSkuIdsAsync() => [.. (await ActiveUnknownSkuAsync()).Select(i => i.QuarantineId)];

    private static async Task<(int ExitCode, string Output, string Error)> RunToolAsync(string token, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Sinew.Tool.dll"));
        start.ArgumentList.Add("quarantine");
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["SINEW_TOKEN"] = token;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await output, await error);
    }
}
