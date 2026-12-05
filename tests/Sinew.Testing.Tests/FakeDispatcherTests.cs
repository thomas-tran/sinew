using System;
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
}
