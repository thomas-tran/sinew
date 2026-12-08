using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Sinew.Testing.Tests;

public class FakeDispatcherTests
{
    private static readonly Guid Cart = Guid.Parse("00000000-0000-0000-0000-00000000c001");

    [Fact]
    public async Task Handler_under_test_sees_set_up_results_and_the_fake_records_what_it_dispatched()
    {
        var dispatcher = new FakeDispatcher().Returns<ReserveStock, Unit>(_ => default);
        var handler = new PlaceOrderHandler(dispatcher);

        var receipt = await handler.HandleAsync(new PlaceOrder(Cart), TestContext.Current.CancellationToken);

        Assert.Equal(Cart, receipt.OrderId);
        Assert.IsType<ReserveStock>(Assert.Single(dispatcher.Sent));
        Assert.IsType<OrderPlaced>(Assert.Single(dispatcher.Published));
    }

    [Fact]
    public async Task Query_returns_the_set_up_result_computed_from_the_message()
    {
        var dispatcher = new FakeDispatcher().Returns<GetProduct, string>(q => "Fake " + q.Sku);

        var name = await dispatcher.SendAsync(new GetProduct("SKU-1"), TestContext.Current.CancellationToken);
        var tried = await dispatcher.TrySendAsync(new GetProduct("SKU-2"), TestContext.Current.CancellationToken);

        Assert.Equal("Fake SKU-1", name);
        Assert.Equal("Fake SKU-2", tried.Value);
    }

    [Fact]
    public async Task Strict_dispatcher_throws_for_a_message_that_needs_a_result_nobody_set_up()
    {
        var dispatcher = new FakeDispatcher().Strict();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await dispatcher.SendAsync(new GetProduct("SKU-1"), TestContext.Current.CancellationToken));
        var tried = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await dispatcher.TrySendAsync(new GetProduct("SKU-1"), TestContext.Current.CancellationToken));

        Assert.Contains(nameof(GetProduct), error.Message, StringComparison.Ordinal);
        Assert.Contains("Returns<", tried.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Strict_dispatcher_still_records_a_command_without_a_result_and_uses_set_up_results()
    {
        var dispatcher = new FakeDispatcher().Strict().Returns<GetProduct, string>(q => q.Sku);

        var sku = await dispatcher.SendAsync(new GetProduct("SKU-1"), TestContext.Current.CancellationToken);
        await dispatcher.SendAsync(new ReserveStock(Guid.Empty), TestContext.Current.CancellationToken);

        Assert.Equal("SKU-1", sku);
        Assert.Equal(2, dispatcher.Sent.Count);
    }

    [Fact]
    public async Task Message_without_a_set_up_result_returns_default()
    {
        var dispatcher = new FakeDispatcher();

        var receipt = await dispatcher.SendAsync(new PlaceOrder(Cart), TestContext.Current.CancellationToken);
        var tried = await dispatcher.TrySendAsync(new PlaceOrder(Cart), TestContext.Current.CancellationToken);
        await dispatcher.SendAsync(new ReserveStock(Cart), TestContext.Current.CancellationToken);
        var triedVoid = await dispatcher.TrySendAsync(new ReserveStock(Cart), TestContext.Current.CancellationToken);

        Assert.Null(receipt);
        Assert.True(tried.IsSuccess);
        Assert.True(triedVoid.IsSuccess);
        Assert.Equal(4, dispatcher.Sent.Count);
    }

    [Fact]
    public void Returns_with_null_throws() =>
        Assert.Throws<ArgumentNullException>(() => new FakeDispatcher().Returns<GetProduct, string>(null!));

    [Fact]
    public async Task Stream_returns_the_set_up_items_and_is_recorded_when_called_not_when_enumerated()
    {
        var dispatcher = new FakeDispatcher().ReturnsStream<ListSkus, string>(q => [q.Category + "-A", q.Category + "-B"]);

        var stream = dispatcher.StreamAsync(new ListSkus("kettle"), TestContext.Current.CancellationToken);

        Assert.IsType<ListSkus>(Assert.Single(dispatcher.Sent));
        var items = new List<string>();
        await foreach (var item in stream.WithCancellation(TestContext.Current.CancellationToken))
        {
            items.Add(item);
        }

        Assert.Equal(["kettle-A", "kettle-B"], items);
    }

    [Fact]
    public async Task Stream_without_set_up_items_is_empty_and_a_strict_dispatcher_throws_instead()
    {
        var lenient = new FakeDispatcher();
        var strict = new FakeDispatcher().Strict();

        var count = 0;
        await foreach (var _ in lenient.StreamAsync(new ListSkus("kettle"), TestContext.Current.CancellationToken).WithCancellation(TestContext.Current.CancellationToken))
        {
            count++;
        }

        var error = Assert.Throws<InvalidOperationException>(() => strict.StreamAsync(new ListSkus("kettle"), TestContext.Current.CancellationToken));
        Assert.Equal(0, count);
        Assert.Contains("ReturnsStream<", error.Message, StringComparison.Ordinal);
    }
}
