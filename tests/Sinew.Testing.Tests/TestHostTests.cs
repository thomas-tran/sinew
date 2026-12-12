using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Infrastructure;

namespace Sinew.Testing.Tests;

public class TestHostTests
{
    private static readonly Guid Cart = Guid.Parse("00000000-0000-0000-0000-00000000c001");

    private static ValueTask<TestHost> StartAsync() =>
        TestHost.StartAsync(s => s.AddTestsModule(), services: s => s.AddSingleton<IAccessPolicyEvaluator, AllowOrdersPolicy>());

    [Fact]
    public async Task Query_runs_the_real_handler_as_the_default_system_caller()
    {
        await using var host = await StartAsync();

        var name = await host.SendAsync(new GetProduct("SKU-1"), ct: TestContext.Current.CancellationToken);

        Assert.Equal("Kettle SKU-1", name);
    }

    [Fact]
    public async Task Command_records_the_nested_command_and_the_event_its_handler_dispatched()
    {
        await using var host = await StartAsync();

        var receipt = await host.SendAsync(new PlaceOrder(Cart), TestCaller.User("user-1"), TestContext.Current.CancellationToken);

        Assert.Equal(Cart, receipt.OrderId);
        Assert.Equal(Cart, Assert.Single(host.Messages.SentOf<ReserveStock>()).OrderId);
        Assert.Equal(Cart, Assert.Single(host.Messages.PublishedOf<OrderPlaced>()).OrderId);
        Assert.Equal([typeof(PlaceOrder), typeof(ReserveStock)], host.Messages.Sent.Select(m => m.GetType()));
    }

    [Fact]
    public async Task Protected_route_denies_a_caller_kind_it_does_not_allow()
    {
        await using var host = await StartAsync();

        var result = await host.TrySendAsync(new PlaceOrder(Cart), TestCaller.Service("billing"), TestContext.Current.CancellationToken);

        Assert.Equal(FailureKind.Denied, result.Failure);
    }

    [Fact]
    public async Task SendAsync_throws_for_an_expected_failure()
    {
        await using var host = await StartAsync();

        var error = await Assert.ThrowsAsync<DispatchFailedException>(
            async () => await host.SendAsync(new PlaceOrder(Cart), TestCaller.Service("billing"), TestContext.Current.CancellationToken));

        Assert.Equal(FailureKind.Denied, error.Kind);
    }

    [Fact]
    public async Task Command_without_a_result_and_published_events_run_through_the_host()
    {
        await using var host = await StartAsync();

        await host.SendAsync(new ReserveStock(Cart), ct: TestContext.Current.CancellationToken);
        var query = await host.TrySendAsync(new GetProduct("SKU-2"), ct: TestContext.Current.CancellationToken);
        var command = await host.TrySendAsync(new ReserveStock(Cart), ct: TestContext.Current.CancellationToken);
        await host.PublishAsync(new OrderPlaced(Cart), ct: TestContext.Current.CancellationToken);

        Assert.True(query.IsSuccess);
        Assert.True(command.IsSuccess);
        Assert.Equal(2, host.Messages.SentOf<ReserveStock>().Count);
        Assert.Single(host.Messages.PublishedOf<OrderPlaced>());
    }

    [Fact]
    public async Task Each_call_gets_its_own_scope_so_callers_do_not_leak()
    {
        await using var host = await StartAsync();

        var first = await host.SendAsync(new WhoAmI(), TestCaller.User("user-1"), TestContext.Current.CancellationToken);
        var second = await host.SendAsync(new WhoAmI(), TestCaller.User("user-2"), TestContext.Current.CancellationToken);

        Assert.Equal("user-1", first);
        Assert.Equal("user-2", second);
    }

    [Fact]
    public async Task StartAsync_without_modules_throws()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await TestHost.StartAsync(null!));
    }

    [Fact]
    public async Task Stream_runs_the_real_handler_in_one_scope_and_records_the_query()
    {
        await using var host = await StartAsync();

        var items = new System.Collections.Generic.List<string>();
        await foreach (var item in host.StreamAsync(new ListSkus("kettle"), ct: TestContext.Current.CancellationToken))
        {
            items.Add(item);
        }

        Assert.Equal(["kettle-1", "kettle-2"], items);
        Assert.Equal("kettle", Assert.Single(host.Messages.SentOf<ListSkus>()).Category);
    }

    [Fact]
    public async Task Services_can_resolve_the_local_event_delivery_the_consumer_host_uses()
    {
        await using var host = await StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(TestCaller.User("user-1"));

        var delivery = scope.ServiceProvider.GetRequiredService<ILocalEventDelivery>();
        Assert.Null(await Record.ExceptionAsync(async () => await delivery.DeliverAsync(new OrderPlaced(Cart), TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task Services_can_resolve_the_access_check_the_idempotency_endpoint_uses()
    {
        await using var host = await StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(TestCaller.Service("billing"));

        var problem = await scope.ServiceProvider.GetRequiredService<IAccessCheck>()
            .CheckAccessAsync(new PlaceOrder(Cart), TestContext.Current.CancellationToken);

        Assert.Equal(FailureKind.Denied, problem?.Kind);
    }
}
