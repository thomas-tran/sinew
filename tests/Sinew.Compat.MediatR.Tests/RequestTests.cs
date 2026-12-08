using System;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using CompatTests.Shop;
using Sinew;
using Sinew.Testing;
using Unit = MediatR.Unit; // Sinew has a Unit too; code that imports both namespaces must say which.

namespace CompatTests;

public class RequestTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Send_returns_the_response_of_a_MediatR_style_handler()
    {
        await using var host = await ShopHost.StartAsync();

        var product = await host.InScopeAsync(m => m.Send(new GetProduct("SKU-1"), Ct));

        Assert.Equal(new Product("SKU-1", "Espresso machine", 249.00m), product);
    }

    [Fact]
    public async Task Send_returns_a_null_response_unchanged()
    {
        await using var host = await ShopHost.StartAsync();

        var product = await host.InScopeAsync(m => m.Send(new GetProduct("missing"), Ct));

        Assert.Null(product);
    }

    [Fact]
    public async Task Send_computes_the_response_from_the_request()
    {
        await using var host = await ShopHost.StartAsync();

        var receipt = await host.InScopeAsync(m => m.Send(new PlaceOrder("SKU-1", 2), Ct));

        Assert.Equal(498.00m, receipt.Total);
    }

    [Fact]
    public async Task Send_runs_the_handler_of_a_request_without_a_response()
    {
        await using var host = await ShopHost.StartAsync();
        var orderId = Guid.NewGuid();

        await host.InScopeAsync(m => m.Send(new CancelOrder(orderId), Ct));

        Assert.Equal([$"handler:CancelOrder:{orderId}"], host.Services.GetRequiredService<ShopLog>().Entries);
    }

    [Fact]
    public async Task Send_returns_Unit_for_a_request_declared_as_IRequest_of_Unit()
    {
        await using var host = await ShopHost.StartAsync();

        var unit = await host.InScopeAsync(m => m.Send(new Ping(), Ct));

        Assert.Equal(Unit.Value, unit);
    }

    [Fact]
    public async Task Send_propagates_a_handler_exception_unchanged()
    {
        await using var host = await ShopHost.StartAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => host.InScopeAsync(m => m.Send(new PlaceOrder("SKU-404", 1), Ct)));

        Assert.Equal("No product with SKU SKU-404.", error.Message);
    }

    [Fact]
    public async Task Send_passes_the_callers_cancellation_token_to_the_handler()
    {
        await using var host = await ShopHost.StartAsync();
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var received = await host.InScopeAsync(m => m.Send(new WhichToken(), source.Token));

        Assert.Equal(source.Token, received);
    }

    [Fact]
    public async Task Send_with_an_already_cancelled_token_does_not_run_the_handler()
    {
        await using var host = await ShopHost.StartAsync();
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => host.InScopeAsync(m => m.Send(new GetProduct("SKU-1"), source.Token)));

        Assert.Empty(host.Services.GetRequiredService<ShopLog>().Entries);
    }

    [Fact]
    public async Task Send_without_a_caller_is_denied_because_Sinew_fails_closed()
    {
        await using var host = await ShopHost.StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

        var error = await Assert.ThrowsAsync<DispatchFailedException>(() => mediator.Send(new GetProduct("SKU-1"), Ct));

        Assert.Equal(FailureKind.Denied, error.Kind);
    }

    [Fact]
    public async Task Send_throws_ArgumentNullException_for_a_null_request()
    {
        await using var host = await ShopHost.StartAsync();

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => host.InScopeAsync(m => m.Send((GetProduct)null!, Ct)));
    }

    [Fact]
    public async Task ISender_resolves_to_the_same_mediator_as_IMediator()
    {
        await using var host = await ShopHost.StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider;

        var mediator = provider.GetRequiredService<IMediator>();

        Assert.Same(mediator, provider.GetRequiredService<ISender>());
    }

    [Fact]
    public async Task A_request_can_also_be_sent_through_the_native_dispatcher()
    {
        await using var host = await ShopHost.StartAsync();

        var receipt = await host.SendAsync(new PlaceOrder("SKU-1", 1), ct: Ct);

        Assert.Equal(249.00m, receipt.Total);
    }

    [Fact]
    public async Task Send_runs_a_generic_handler_closed_over_each_request_type_written_in_source()
    {
        await using var host = await ShopHost.StartAsync();

        var warehouse = await host.InScopeAsync(m => m.Send(EntityRequests.ForWarehouse("w-1"), Ct));
        var supplier = await host.InScopeAsync(m => m.Send(EntityRequests.ForSupplier("s-9"), Ct));

        Assert.Equal(["Warehouse:w-1", "Supplier:s-9"], new[] { warehouse, supplier });
    }
}
