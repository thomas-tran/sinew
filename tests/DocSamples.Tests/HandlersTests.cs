using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DocSamples.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.Testing;

namespace DocSamples.Tests;

public class HandlersTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ValueTask<TestHost> StartAsync() =>
        TestHost.StartAsync(
            s => s.AddDocSamplesModule(),
            services: s => s
                .AddSingleton<Catalogue>()
                .AddSingleton<CartStore>()
                .AddSingleton<Inventory>()
                .AddSingleton<OrderTimeline>());

    // #region test-query
    [Fact]
    public async Task GetProduct_returns_the_product()
    {
        await using var host = await StartAsync();

        var product = await host.SendAsync(new GetProduct("LAMP-01"), ct: Ct);

        Assert.Equal("Desk lamp", product!.Name);
    }
    // #endregion test-query

    [Fact]
    public async Task Placing_an_order_publishes_OrderPlaced_with_the_caller_and_reserves_stock()
    {
        await using var host = await StartAsync();
        var cartId = Guid.NewGuid();
        await host.SendAsync(new AddToCart(cartId, "LAMP-01", 2), TestCaller.User("customer-7"), Ct);

        var receipt = await host.SendAsync(new PlaceOrder(cartId), TestCaller.User("customer-7"), Ct);

        var placed = Assert.Single(host.Messages.PublishedOf<OrderPlaced>());
        Assert.Equal("customer-7", placed.CustomerId);
        Assert.Equal(receipt.Total, placed.Total);
        Assert.Single(host.Messages.PublishedOf<StockReserved>());
        Assert.Equal(8, host.Services.GetRequiredService<Inventory>().Available("LAMP-01"));
    }

    // #region test-polymorphic
    [Fact]
    public async Task One_handler_of_IOrderEvent_receives_every_event_that_implements_it()
    {
        await using var host = await StartAsync();

        await host.PublishAsync(new OrderCancelled(Guid.NewGuid()), ct: Ct);
        await host.PublishAsync(new OrderShipped(Guid.NewGuid()), ct: Ct);

        var entries = host.Services.GetRequiredService<OrderTimeline>().Entries;
        Assert.Equal(["OrderCancelled", "OrderShipped"], entries.Select(e => e.Event).ToArray());
    }
    // #endregion test-polymorphic

    [Fact]
    public async Task A_reservation_that_cannot_be_met_publishes_StockReservationFailed()
    {
        await using var host = await StartAsync();
        var cartId = Guid.NewGuid();
        await host.SendAsync(new AddToCart(cartId, "KETTLE-02", 2), ct: Ct);

        await host.SendAsync(new PlaceOrder(cartId), ct: Ct);

        Assert.Equal("KETTLE-02", Assert.Single(host.Messages.PublishedOf<StockReservationFailed>()).Sku);
        Assert.Empty(host.Messages.PublishedOf<StockReserved>());
    }

    [Fact]
    public async Task Placing_an_order_for_an_unknown_cart_is_NotFound()
    {
        await using var host = await StartAsync();

        var result = await host.TrySendAsync(new PlaceOrder(Guid.NewGuid()), ct: Ct);

        Assert.Equal(FailureKind.NotFound, result.Failure);
        Assert.Equal("unknown-cart", result.Problem!.Code);
    }

    // #region test-fake-dispatcher
    [Fact]
    public async Task ReserveStock_publishes_StockReserved_when_stock_is_available()
    {
        var dispatcher = new FakeDispatcher();
        var handler = new ReserveStock(new Inventory(), dispatcher);
        var placed = new OrderPlaced(Guid.NewGuid(), "customer-1", [new CartLine("LAMP-01", 1, 29.99m)], 29.99m);

        await handler.HandleAsync(placed, Ct);

        Assert.Single(dispatcher.Published.OfType<StockReserved>());
    }
    // #endregion test-fake-dispatcher

    [Fact]
    public async Task The_nightly_job_runs_in_its_own_scope_as_a_system_caller()
    {
        await using var host = await StartAsync();
        var audit = new NightlyStockAudit(host.Services.GetRequiredService<IServiceScopeFactory>());

        var lowStock = await audit.RunAsync(Ct);

        Assert.Equal(1, lowStock);   // KETTLE-02 has 1 in stock
    }

    [Fact]
    public async Task A_dispatch_in_a_scope_with_no_caller_is_denied()
    {
        await using var provider = new ServiceCollection().AddShop().BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<IDispatcher>().TrySendAsync(new GetProduct("LAMP-01"), Ct);

        Assert.Equal("no-caller-context", result.Problem!.Code);
    }

    // #region test-lifetimes
    [Fact]
    public void Generated_registration_makes_every_handler_scoped_even_without_constructor_parameters()
    {
        var services = new ServiceCollection().AddDocSamplesModule();

        var descriptor = services.Single(d => d.ServiceType == typeof(DocSamples.Validation.PlaceOrderHandler));

        Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime);
    }
    // #endregion test-lifetimes
}
