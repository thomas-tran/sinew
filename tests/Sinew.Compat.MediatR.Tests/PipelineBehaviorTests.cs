using System;
using System.Threading;
using System.Threading.Tasks;
using CompatTests.Shop;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.Testing;

namespace CompatTests;

public class PipelineBehaviorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string[] Log(TestHost host) => [.. host.Services.GetRequiredService<ShopLog>().Entries];

    [Fact]
    public async Task A_behavior_runs_around_the_handler_and_sees_the_response()
    {
        await using var host = await ShopHost.StartAsync(cfg => cfg.AddOpenBehavior(typeof(LoggingBehavior<,>)));

        var product = await host.InScopeAsync(m => m.Send(new GetProduct("SKU-1"), Ct));

        Assert.Equal("Espresso machine", product?.Name);
        Assert.Equal(["logging:before:GetProduct", "handler:GetProduct", "logging:after:GetProduct"], Log(host));
    }

    [Fact]
    public async Task The_first_behavior_registered_is_the_outermost()
    {
        await using var host = await ShopHost.StartAsync(cfg => cfg
            .AddOpenBehavior(typeof(LoggingBehavior<,>))
            .AddOpenBehavior(typeof(TimingBehavior<,>)));

        await host.InScopeAsync(m => m.Send(new GetProduct("SKU-1"), Ct));

        Assert.Equal(
            ["logging:before:GetProduct", "timing:before", "handler:GetProduct", "timing:after", "logging:after:GetProduct"],
            Log(host));
    }

    [Fact]
    public async Task Reversing_the_registration_order_reverses_the_nesting()
    {
        await using var host = await ShopHost.StartAsync(cfg => cfg
            .AddOpenBehavior(typeof(TimingBehavior<,>))
            .AddOpenBehavior(typeof(LoggingBehavior<,>)));

        await host.InScopeAsync(m => m.Send(new GetProduct("SKU-1"), Ct));

        Assert.Equal(
            ["timing:before", "logging:before:GetProduct", "handler:GetProduct", "logging:after:GetProduct", "timing:after"],
            Log(host));
    }

    [Fact]
    public async Task A_behavior_whose_constraint_the_request_does_not_satisfy_is_skipped()
    {
        await using var host = await ShopHost.StartAsync(cfg => cfg.AddOpenBehavior(typeof(AuditBehavior<,>)));

        await host.InScopeAsync(m => m.Send(new GetProduct("SKU-1"), Ct));
        await host.InScopeAsync(m => m.Send(new PlaceOrder("SKU-1", 1), Ct));

        Assert.Equal(["handler:GetProduct", "audit", "handler:PlaceOrder", "reserve-stock", "email"], Log(host));
    }

    [Fact]
    public async Task A_behavior_can_answer_without_calling_the_handler()
    {
        await using var host = await ShopHost.StartAsync(cfg => cfg.AddBehavior<CachedProductBehavior>());

        var product = await host.InScopeAsync(m => m.Send(new GetProduct("CACHED"), Ct));

        Assert.Equal("From cache", product?.Name);
        Assert.Empty(Log(host));
    }

    [Fact]
    public async Task A_behavior_for_one_request_type_calls_the_handler_when_it_does_not_answer()
    {
        await using var host = await ShopHost.StartAsync(cfg => cfg.AddBehavior<IPipelineBehavior<GetProduct, Product?>, CachedProductBehavior>());

        var product = await host.InScopeAsync(m => m.Send(new GetProduct("SKU-1"), Ct));

        Assert.Equal("Espresso machine", product?.Name);
    }

    [Fact]
    public async Task A_behavior_exception_propagates_and_the_handler_does_not_run()
    {
        await using var host = await ShopHost.StartAsync(cfg => cfg.AddOpenBehavior(typeof(RejectOrdersBehavior<,>)));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => host.InScopeAsync(m => m.Send(new PlaceOrder("SKU-1", 1), Ct)));

        Assert.Equal("Orders are closed.", error.Message);
        Assert.Empty(Log(host));
    }

    [Fact]
    public async Task A_behavior_wraps_a_request_without_a_response()
    {
        await using var host = await ShopHost.StartAsync(cfg => cfg.AddOpenBehavior(typeof(LoggingBehavior<,>)));
        var orderId = Guid.NewGuid();

        await host.InScopeAsync(m => m.Send(new CancelOrder(orderId), Ct));

        Assert.Equal(["logging:before:CancelOrder", $"handler:CancelOrder:{orderId}", "logging:after:CancelOrder"], Log(host));
    }

    [Fact]
    public async Task A_behavior_wraps_a_request_with_a_value_type_response()
    {
        await using var host = await ShopHost.StartAsync(cfg => cfg.AddOpenBehavior(typeof(LoggingBehavior<,>)));

        var count = await host.InScopeAsync(m => m.Send(new CountProducts(), Ct));

        Assert.Equal(1, count);
        Assert.Equal(["logging:before:CountProducts", "logging:after:CountProducts"], Log(host));
    }

    [Fact]
    public async Task Next_without_a_token_passes_the_callers_token_on()
    {
        await using var host = await ShopHost.StartAsync(cfg => cfg.AddOpenBehavior(typeof(LoggingBehavior<,>)));
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var received = await host.InScopeAsync(m => m.Send(new WhichToken(), source.Token));

        Assert.Equal(source.Token, received);
    }

    [Fact]
    public async Task Next_with_a_token_passes_that_token_on()
    {
        await using var host = await ShopHost.StartAsync(cfg => cfg.AddBehavior<ReplaceTokenBehavior>());
        using var replacement = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        host.Services.GetRequiredService<TokenBox>().Value = replacement.Token;

        var received = await host.InScopeAsync(m => m.Send(new WhichToken(), Ct));

        Assert.Equal(replacement.Token, received);
    }

    [Fact]
    public async Task Behaviors_do_not_apply_to_routes_written_against_the_native_contracts()
    {
        await using var host = await ShopHost.StartAsync(cfg => cfg.AddOpenBehavior(typeof(LoggingBehavior<,>)));

        var greeting = await host.SendAsync(new NativeGreeting("Ada"), ct: Ct);

        Assert.Equal("Hello, Ada.", greeting);
        Assert.Empty(Log(host));
    }

    [Fact]
    public async Task Registering_the_same_open_behavior_twice_runs_it_once()
    {
        await using var host = await ShopHost.StartAsync(cfg => cfg
            .AddOpenBehavior(typeof(LoggingBehavior<,>))
            .AddOpenBehavior(typeof(LoggingBehavior<,>)));

        await host.InScopeAsync(m => m.Send(new GetProduct("SKU-1"), Ct));

        Assert.Equal(["logging:before:GetProduct", "handler:GetProduct", "logging:after:GetProduct"], Log(host));
    }

    [Fact]
    public async Task UseMediatRCompatibility_called_twice_accumulates_behaviors_in_call_order()
    {
        await using var host = await ShopHost.StartAsync(
            mediatr: cfg => cfg.AddOpenBehavior(typeof(LoggingBehavior<,>)),
            sinew: o => o.UseMediatRCompatibility(cfg => cfg.AddOpenBehavior(typeof(TimingBehavior<,>))));

        await host.InScopeAsync(m => m.Send(new GetProduct("SKU-1"), Ct));

        Assert.Equal(
            ["logging:before:GetProduct", "timing:before", "handler:GetProduct", "timing:after", "logging:after:GetProduct"],
            Log(host));
    }

    [Fact]
    public async Task A_request_sent_through_the_native_dispatcher_also_runs_the_behaviors()
    {
        await using var host = await ShopHost.StartAsync(cfg => cfg.AddOpenBehavior(typeof(LoggingBehavior<,>)));

        await host.SendAsync(new GetProduct("SKU-1"), ct: Ct);

        Assert.Equal(["logging:before:GetProduct", "handler:GetProduct", "logging:after:GetProduct"], Log(host));
    }

    [Fact]
    public void AddOpenBehavior_rejects_a_type_that_is_not_an_open_generic()
    {
        var cfg = new MediatRServiceConfiguration();

        var error = Assert.Throws<ArgumentException>(() => cfg.AddOpenBehavior(typeof(CachedProductBehavior)));

        Assert.Contains("open generic", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddOpenBehavior_rejects_an_open_generic_that_is_not_a_pipeline_behavior()
    {
        var cfg = new MediatRServiceConfiguration();

        var error = Assert.Throws<ArgumentException>(() => cfg.AddOpenBehavior(typeof(Lazy<>)));

        Assert.Contains("IPipelineBehavior", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddBehavior_rejects_a_type_that_implements_no_pipeline_behavior()
    {
        var cfg = new MediatRServiceConfiguration();

        var error = Assert.Throws<ArgumentException>(() => cfg.AddBehavior<ShopLog>());

        Assert.Contains("IPipelineBehavior", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddBehavior_rejects_an_implementation_that_does_not_implement_the_service_type()
    {
        var cfg = new MediatRServiceConfiguration();

        var error = Assert.Throws<ArgumentException>(() => cfg.AddBehavior(typeof(IPipelineBehavior<GetProduct, Product?>), typeof(ShopLog)));

        Assert.Contains(nameof(ShopLog), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddBehavior_rejects_an_implementation_that_belongs_to_another_request()
    {
        var cfg = new MediatRServiceConfiguration();

        Assert.Throws<ArgumentException>(() => cfg.AddBehavior(typeof(IPipelineBehavior<GetProduct, string>), typeof(CachedProductBehavior)));
    }

    [Fact]
    public void AddBehavior_rejects_an_implementation_that_cannot_be_constructed()
    {
        var cfg = new MediatRServiceConfiguration();

        Assert.Throws<ArgumentException>(() => cfg.AddBehavior(typeof(IPipelineBehavior<GetProduct, Product?>), typeof(IPipelineBehavior<GetProduct, Product?>)));
    }

    [Fact]
    public async Task Lifetime_is_accepted_for_source_compatibility_and_changes_nothing()
    {
        await using var host = await ShopHost.StartAsync(cfg => cfg.Lifetime = ServiceLifetime.Singleton);

        var product = await host.InScopeAsync(m => m.Send(new GetProduct("SKU-1"), Ct));

        Assert.Equal("Espresso machine", product?.Name);
    }
}
