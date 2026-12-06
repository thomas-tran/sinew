using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DocSamples.Streaming;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.Testing;

namespace DocSamples.Tests;

public class StreamingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class InMemoryOrders(int count) : IOrderStore
    {
        private readonly List<OrderExportRow> _rows =
            [.. Enumerable.Range(0, count).Select(i => new OrderExportRow(Guid.CreateVersion7(), i % 2 == 0 ? "retail-1" : "trade-1", i))];

        public int PageCalls { get; private set; }

        public ValueTask<IReadOnlyList<OrderExportRow>> PageAsync(Guid? after, int take, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();   // a real store passes the token to its database call
            PageCalls++;
            var ordered = _rows.OrderBy(r => r.OrderId).Where(r => after is null || r.OrderId.CompareTo(after.Value) > 0).Take(take);
            return new([.. ordered]);
        }
    }

    private sealed class ScriptedModel(int tokens) : IAssistantModel
    {
        public bool Disposed { get; private set; }

        public async IAsyncEnumerable<string> StreamAnswerAsync(string prompt, [EnumeratorCancellation] CancellationToken ct)
        {
            try
            {
                for (var i = 0; i < tokens; i++)
                {
                    await Task.Yield();
                    yield return "word ";
                }
            }
            finally
            {
                Disposed = true;
            }
        }
    }

    private static ValueTask<TestHost> StartAsync(IOrderStore? orders = null, IAssistantModel? model = null, bool policies = true) =>
        TestHost.StartAsync(
            s => s.AddDocSamplesModule(),
            services: s =>
            {
                s.AddSingleton<Catalogue>();
                s.AddSingleton<StockFeed>();
                s.AddSingleton<StreamLog>();
                s.AddSingleton<StreamStats>();
                s.AddSingleton(orders ?? new InMemoryOrders(3));
                s.AddSingleton(model ?? new ScriptedModel(3));
                if (policies)
                {
                    s.AddSingleton<IAccessPolicyEvaluator, AllowStorefrontPolicies>();
                }
            });

    // #region test-quick-start
    [Fact]
    public async Task SearchProducts_streams_the_matching_products()
    {
        await using var host = await StartAsync();

        var names = await host.StreamAsync(new SearchProducts("kettle"), ct: Ct).Select(p => p.Name).ToListAsync(Ct);

        Assert.Equal(["Quick Boil kettle", "Glass kettle"], names);
    }
    // #endregion test-quick-start

    [Fact]
    public async Task The_caller_helper_works_against_a_FakeDispatcher_with_streamed_items()
    {
        var dispatcher = new FakeDispatcher().ReturnsStream<SearchProducts, Product>(
            q => [new Product("LAMP-01", "Desk lamp", 29.99m)]);

        var names = await SearchPage.ListNamesAsync(dispatcher, "lamp", Ct);

        Assert.Equal(["Desk lamp"], names);
        Assert.Equal("lamp", Assert.IsType<SearchProducts>(Assert.Single(dispatcher.Sent)).Term);
    }

    // #region test-lazy
    [Fact]
    public async Task StreamAsync_runs_nothing_until_the_caller_starts_enumerating()
    {
        await using var host = await StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(TestCaller.System("test"));
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        var log = host.Services.GetRequiredService<StreamLog>();
        host.Services.GetRequiredService<StockFeed>().Complete("LAMP-01");

        var stream = dispatcher.StreamAsync(new WatchStock("LAMP-01"), Ct);
        Assert.Empty(log.Entries);

        await foreach (var _ in stream.WithCancellation(Ct))
        {
        }

        Assert.Equal(["watch-ended:LAMP-01:none"], log.Entries);
    }
    // #endregion test-lazy

    [Fact]
    public async Task The_export_reads_one_page_at_a_time_and_filters_rows()
    {
        var orders = new InMemoryOrders(1_200);
        await using var host = await StartAsync(orders);

        var rows = await host.StreamAsync(new ExportOrders("retail"), ct: Ct).ToListAsync(Ct);

        Assert.Equal(600, rows.Count);
        Assert.Equal(3, orders.PageCalls);   // 500 + 500 + 200
    }

    [Fact]
    public async Task Cancelling_the_token_stops_the_export_with_OperationCanceledException()
    {
        await using var host = await StartAsync(new InMemoryOrders(1_200));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in host.StreamAsync(new ExportOrders("retail"), ct: cts.Token).WithCancellation(cts.Token))
            {
                await cts.CancelAsync();
            }
        });
    }

    // #region test-live-feed
    [Fact]
    public async Task A_live_feed_streams_levels_until_the_feed_completes()
    {
        await using var host = await StartAsync();
        var feed = host.Services.GetRequiredService<StockFeed>();
        feed.Publish(new StockLevel("LAMP-01", 9));
        feed.Publish(new StockLevel("LAMP-01", 8));
        feed.Complete("LAMP-01");

        var levels = await host.StreamAsync(new WatchStock("LAMP-01"), ct: Ct).Select(l => l.Available).ToListAsync(Ct);

        Assert.Equal([9, 8], levels);
    }
    // #endregion test-live-feed

    [Fact]
    public async Task A_bounded_feed_drops_the_oldest_level_when_the_reader_is_slow()
    {
        await using var host = await StartAsync();
        var feed = host.Services.GetRequiredService<StockFeed>();
        for (var level = 1; level <= 20; level++)
        {
            feed.Publish(new StockLevel("LAMP-01", level));
        }

        feed.Complete("LAMP-01");

        var levels = await host.StreamAsync(new WatchStock("LAMP-01"), ct: Ct).Select(l => l.Available).ToListAsync(Ct);

        Assert.Equal(Enumerable.Range(5, 16), levels);
    }

    // #region test-before-hook
    [Fact]
    public async Task A_before_hook_that_reports_NotFound_ends_the_stream_before_it_starts()
    {
        await using var host = await StartAsync();

        var failure = await Assert.ThrowsAsync<DispatchFailedException>(
            async () => await host.StreamAsync(new WatchStock("NOPE"), ct: Ct).ToListAsync(Ct));

        Assert.Equal(FailureKind.NotFound, failure.Kind);
        Assert.Equal(["watch-ended:NOPE:DispatchFailedException"], host.Services.GetRequiredService<StreamLog>().Entries);
    }
    // #endregion test-before-hook

    [Fact]
    public async Task A_failed_validation_surfaces_on_the_first_item_and_no_hook_runs()
    {
        await using var host = await StartAsync();

        var failure = await Assert.ThrowsAsync<DispatchFailedException>(
            async () => await host.StreamAsync(new WatchStock(""), ct: Ct).ToListAsync(Ct));

        Assert.Equal(FailureKind.Invalid, failure.Kind);
        Assert.Contains(nameof(WatchStock.Sku), failure.Problem.Errors!.Keys);
        Assert.Empty(host.Services.GetRequiredService<StreamLog>().Entries);
    }

    [Fact]
    public async Task Abandoning_the_stream_early_still_runs_the_finally_hook()
    {
        await using var host = await StartAsync();
        var feed = host.Services.GetRequiredService<StockFeed>();
        feed.Publish(new StockLevel("LAMP-01", 9));
        feed.Publish(new StockLevel("LAMP-01", 8));

        await foreach (var _ in host.StreamAsync(new WatchStock("LAMP-01"), ct: Ct).WithCancellation(Ct))
        {
            break;
        }

        Assert.Equal(["watch-ended:LAMP-01:none"], host.Services.GetRequiredService<StreamLog>().Entries);
    }

    [Fact]
    public async Task A_stream_behavior_sees_every_item()
    {
        await using var host = await StartAsync(new InMemoryOrders(3));

        await host.StreamAsync(new ListRecentOrders(3), ct: Ct).ToListAsync(Ct);

        var entry = Assert.Single(host.Services.GetRequiredService<StreamStats>().Entries);
        Assert.Equal(("ListRecentOrders", 3), (entry.Query, entry.Items));
    }

    // #region test-assistant
    [Fact]
    public async Task The_token_budget_stops_the_stream_and_ends_the_model_call()
    {
        var model = new ScriptedModel(tokens: 2_000);
        await using var host = await StartAsync(model: model);

        var answer = await host.StreamAsync(new AskShoppingAssistant("Best kettle?"), TestCaller.User("shopper-1"), Ct).ToListAsync(Ct);

        Assert.Equal(800, answer.Count);
        Assert.True(model.Disposed);
    }
    // #endregion test-assistant

    [Fact]
    public async Task Access_is_checked_once_before_the_first_item_and_fails_closed()
    {
        await using var host = await StartAsync();
        await using var noPolicies = await StartAsync(policies: false);

        var service = await Assert.ThrowsAsync<DispatchFailedException>(
            async () => await host.StreamAsync(new AskShoppingAssistant("Hi"), TestCaller.Service("billing"), Ct).ToListAsync(Ct));
        var noEvaluator = await Assert.ThrowsAsync<DispatchFailedException>(
            async () => await noPolicies.StreamAsync(new AskShoppingAssistant("Hi"), TestCaller.User("shopper-1"), Ct).ToListAsync(Ct));

        Assert.Equal("caller-kind-not-allowed", service.Problem.Code);
        Assert.Equal("no-policy-evaluator", noEvaluator.Problem.Code);
    }
}
