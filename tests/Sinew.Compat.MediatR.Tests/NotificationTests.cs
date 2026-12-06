using System;
using System.Threading;
using System.Threading.Tasks;
using CompatTests.Shop;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CompatTests;

public class NotificationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Publish_runs_every_handler_of_the_notification()
    {
        await using var host = await ShopHost.StartAsync();

        await host.InScopeAsync(m => m.Publish(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1), Ct));

        Assert.Equal(["reserve-stock", "email"], host.Services.GetRequiredService<ShopLog>().Entries);
    }

    [Fact]
    public async Task Publish_without_a_handler_completes()
    {
        await using var host = await ShopHost.StartAsync();

        await host.InScopeAsync(m => m.Publish(new ProductViewed("SKU-1"), Ct));

        Assert.Empty(host.Services.GetRequiredService<ShopLog>().Entries);
    }

    [Fact]
    public async Task Publish_stops_at_the_first_failing_handler_and_throws_its_exception()
    {
        await using var host = await ShopHost.StartAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => host.InScopeAsync(m => m.Publish(new PaymentCaptured(Guid.NewGuid()), Ct)));

        Assert.Equal("Ledger is unavailable.", error.Message);
        Assert.Equal(["ledger"], host.Services.GetRequiredService<ShopLog>().Entries);
    }

    [Fact]
    public async Task Publish_delivers_a_notification_to_a_handler_of_INotification()
    {
        await using var host = await ShopHost.StartAsync();

        await host.InScopeAsync(m => m.Publish(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1), Ct));

        Assert.Equal(["OrderPlaced"], host.Services.GetRequiredService<AuditLog>().Entries);
    }

    [Fact]
    public async Task Publish_with_an_already_cancelled_token_does_not_run_the_handlers()
    {
        await using var host = await ShopHost.StartAsync();
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => host.InScopeAsync(m => m.Publish(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1), source.Token)));

        Assert.Empty(host.Services.GetRequiredService<ShopLog>().Entries);
    }

    [Fact]
    public async Task Publish_throws_ArgumentNullException_for_a_null_notification()
    {
        await using var host = await ShopHost.StartAsync();

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => host.InScopeAsync(m => m.Publish((OrderPlaced)null!, Ct)));
    }

    [Fact]
    public async Task A_handler_that_injects_IPublisher_publishes_to_the_notification_handlers()
    {
        await using var host = await ShopHost.StartAsync();

        await host.InScopeAsync(m => m.Send(new PlaceOrder("SKU-1", 1), Ct));

        Assert.Equal(["handler:PlaceOrder", "reserve-stock", "email"], host.Services.GetRequiredService<ShopLog>().Entries);
    }

    [Fact]
    public async Task IPublisher_resolves_to_the_same_mediator_as_IMediator()
    {
        await using var host = await ShopHost.StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider;

        Assert.Same(provider.GetRequiredService<IMediator>(), provider.GetRequiredService<IPublisher>());
    }
}
