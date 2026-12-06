using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DocSamples.GettingStarted;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.Testing;

namespace DocSamples.Tests;

public class GettingStartedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // #region test-host
    private static ValueTask<TestHost> StartAsync(bool withPolicies = true) =>
        TestHost.StartAsync(
            modules: s => s.AddDocSamplesModule(),
            services: s =>
            {
                s.AddSingleton<Catalogue>();
                s.AddSingleton<Inventory>();
                if (withPolicies)
                {
                    s.AddSingleton<IAccessPolicyEvaluator, ShopPolicies>();
                }
            });
    // #endregion test-host

    // #region test-place-order
    [Fact]
    public async Task Placing_an_order_returns_a_receipt_publishes_OrderPlaced_and_reserves_stock()
    {
        await using var host = await StartAsync();

        var receipt = await host.SendAsync(new PlaceOrder("LAMP-01", 2), TestCaller.User("customer-1"), Ct);

        Assert.Equal(59.98m, receipt.Total);
        var placed = Assert.Single(host.Messages.PublishedOf<OrderPlaced>());
        Assert.Equal(receipt.OrderId, placed.OrderId);
        Assert.Equal(8, host.Services.GetRequiredService<Inventory>().Available("LAMP-01"));
    }
    // #endregion test-place-order

    // #region test-invalid
    [Fact]
    public async Task Quantity_zero_is_Invalid_with_a_field_error_and_nothing_is_published()
    {
        await using var host = await StartAsync();

        var result = await host.TrySendAsync(new PlaceOrder("LAMP-01", 0), TestCaller.User("customer-1"), Ct);

        Assert.Equal(FailureKind.Invalid, result.Failure);
        Assert.Equal(["Quantity must be at least 1."], result.Problem!.Errors![nameof(PlaceOrder.Quantity)]);
        Assert.Empty(host.Messages.PublishedOf<OrderPlaced>());
    }
    // #endregion test-invalid

    [Fact]
    public async Task An_unknown_SKU_is_NotFound()
    {
        await using var host = await StartAsync();

        var result = await host.TrySendAsync(new PlaceOrder("NOPE", 1), TestCaller.User("customer-1"), Ct);

        Assert.Equal(FailureKind.NotFound, result.Failure);
        Assert.Equal("unknown-sku", result.Problem!.Code);
    }

    [Fact]
    public async Task A_service_caller_is_denied_because_the_command_allows_users_and_the_system_only()
    {
        await using var host = await StartAsync();

        var result = await host.TrySendAsync(new PlaceOrder("LAMP-01", 1), TestCaller.Service("billing"), Ct);

        Assert.Equal("caller-kind-not-allowed", result.Problem!.Code);
    }

    [Fact]
    public async Task A_named_policy_with_no_evaluator_registered_denies()
    {
        await using var host = await StartAsync(withPolicies: false);

        var result = await host.TrySendAsync(new PlaceOrder("LAMP-01", 1), TestCaller.User("customer-1"), Ct);

        Assert.Equal("no-policy-evaluator", result.Problem!.Code);
    }

    [Fact]
    public async Task GetProduct_returns_null_for_an_unknown_SKU()
    {
        await using var host = await StartAsync();

        Assert.Null(await host.SendAsync(new GetProduct("NOPE"), ct: Ct));
        Assert.Equal("Desk lamp", (await host.SendAsync(new GetProduct("LAMP-01"), ct: Ct))!.Name);
    }

    [Fact]
    public async Task The_walkthrough_program_prints_the_product_the_order_and_the_validation_failure()
    {
        using var output = new StringWriter();

        await Walkthrough.RunAsync(output);

        var lines = output.ToString().Split(output.NewLine, System.StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("Product: Desk lamp at 29.99", lines[0]);
        Assert.StartsWith("Order ", lines[1], System.StringComparison.Ordinal);
        Assert.EndsWith("total 59.98", lines[1], System.StringComparison.Ordinal);
        Assert.Equal("Quantity 0: Invalid - Quantity must be at least 1.", lines[2]);
    }
}
