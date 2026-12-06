using System;
using System.Threading;
using System.Threading.Tasks;
using DocSamples.Validation;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.Testing;

namespace DocSamples.Tests;

public class ValidationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Address GoodAddress = new("1 George St", "Sydney", "2000", "AU");

    private static ValueTask<TestHost> StartAsync() =>
        TestHost.StartAsync(
            s => s.AddDocSamplesModule(),
            services: s => s
                .AddSingleton<IShippingCountries>(new ConfiguredShippingCountries("AU", "NZ"))
                .AddSingleton<IFlashSaleRules, FlashSaleRules>()
                .AddSingleton<CartState>()
                .AddSingleton<OrderOwners>());

    // #region test-invalid
    [Fact]
    public async Task A_bad_postal_code_returns_Invalid_with_a_field_error()
    {
        await using var host = await StartAsync();

        var result = await host.TrySendAsync(
            new PlaceOrder(Guid.NewGuid(), GoodAddress with { PostalCode = "20" }),
            TestCaller.User("customer-1"),
            Ct);

        Assert.Equal(FailureKind.Invalid, result.Failure);
        Assert.Equal(["Postal code must be four digits."], result.Problem!.Errors!["ShipTo.PostalCode"]);
    }
    // #endregion test-invalid

    [Fact]
    public async Task A_valid_order_reaches_the_handler()
    {
        await using var host = await StartAsync();

        var receipt = await host.SendAsync(new PlaceOrder(Guid.NewGuid(), GoodAddress), ct: Ct);

        Assert.NotEqual(Guid.Empty, receipt.OrderId);
    }

    [Fact]
    public async Task One_validator_reports_every_error_it_finds()
    {
        await using var host = await StartAsync();

        var result = await host.TrySendAsync(new PlaceOrder(Guid.NewGuid(), GoodAddress with { Line1 = " ", PostalCode = "x" }), ct: Ct);

        Assert.Equal(2, result.Problem!.Errors!.Count);
    }

    // #region test-first-failing-validator
    [Fact]
    public async Task Validators_run_in_type_name_order_and_stop_at_the_first_that_fails()
    {
        await using var host = await StartAsync();
        var badEverywhere = GoodAddress with { PostalCode = "x", Country = "US" };

        var result = await host.TrySendAsync(new PlaceOrder(Guid.NewGuid(), badEverywhere), ct: Ct);

        var errors = result.Problem!.Errors!;
        Assert.Contains("ShipTo.PostalCode", errors.Keys);       // PlaceOrderAddressValidator ran first
        Assert.DoesNotContain("ShipTo.Country", errors.Keys);    // PlaceOrderShippingValidator never ran
    }
    // #endregion test-first-failing-validator

    [Fact]
    public async Task The_shipping_validator_rejects_a_country_the_shop_does_not_serve()
    {
        await using var host = await StartAsync();

        var result = await host.TrySendAsync(new PlaceOrder(Guid.NewGuid(), GoodAddress with { Country = "US" }), ct: Ct);

        Assert.Equal(["We do not ship to US."], result.Problem!.Errors!["ShipTo.Country"]);
    }

    [Fact]
    public async Task SendAsync_throws_DispatchFailedException_for_invalid_input()
    {
        await using var host = await StartAsync();

        var failure = await Assert.ThrowsAsync<DispatchFailedException>(
            async () => await host.SendAsync(new PlaceOrder(Guid.NewGuid(), GoodAddress with { PostalCode = "" }), ct: Ct));

        Assert.Equal(FailureKind.Invalid, failure.Kind);
        Assert.Equal(400, failure.Problem.Status);
    }

    [Fact]
    public async Task A_validator_for_an_interface_applies_to_every_message_that_implements_it()
    {
        await using var host = await StartAsync();

        var addToCart = await host.TrySendAsync(new AddToCart(Guid.NewGuid(), "LAMP-01", 3), ct: Ct);
        var reserve = await host.TrySendAsync(new ReserveForFlashSale("LAMP-01", 3), ct: Ct);

        Assert.Equal(["At most 2 per order during the sale."], addToCart.Problem!.Errors![nameof(IFlashSaleLine.Quantity)]);
        Assert.Equal(FailureKind.Invalid, reserve.Failure);
    }

    // #region test-before-hook
    [Fact]
    public async Task A_before_hook_rejects_what_depends_on_current_state_and_the_handler_does_not_run()
    {
        await using var host = await StartAsync();
        var cartId = Guid.NewGuid();
        host.Services.GetRequiredService<CartState>().Closed.Add(cartId);

        var result = await host.TrySendAsync(new AddToCart(cartId, "KETTLE-02", 1), ct: Ct);

        Assert.Equal(FailureKind.Invalid, result.Failure);
        Assert.Equal("The cart has already been checked out.", result.Problem!.Detail);
        Assert.Empty(host.Services.GetRequiredService<CartState>().Lines);
    }
    // #endregion test-before-hook

    [Fact]
    public async Task Validation_runs_before_the_before_hook()
    {
        await using var host = await StartAsync();
        var cartId = Guid.NewGuid();
        host.Services.GetRequiredService<CartState>().Closed.Add(cartId);

        var result = await host.TrySendAsync(new AddToCart(cartId, "LAMP-01", 99), ct: Ct);

        Assert.Equal("validation-failed", result.Problem!.Code);
    }

    // #region test-resource-authorizer
    [Fact]
    public async Task A_caller_cannot_tell_that_someone_elses_order_exists()
    {
        await using var host = await StartAsync();
        var orderId = Guid.NewGuid();
        host.Services.GetRequiredService<OrderOwners>().ByOrder[orderId] = "customer-1";

        var owner = await host.TrySendAsync(new GetOrderStatus(orderId), TestCaller.User("customer-1"), Ct);
        var stranger = await host.TrySendAsync(new GetOrderStatus(orderId), TestCaller.User("customer-2"), Ct);

        Assert.True(owner.IsSuccess);
        Assert.Equal(FailureKind.NotFound, stranger.Failure);
    }
    // #endregion test-resource-authorizer

    [Fact]
    public async Task The_checkout_helper_turns_validation_errors_into_text()
    {
        await using var host = await StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(TestCaller.User("customer-1"));

        var text = await Checkout.PlaceAsync(
            scope.ServiceProvider.GetRequiredService<IDispatcher>(),
            Guid.NewGuid(),
            GoodAddress with { PostalCode = "x" },
            Ct);

        Assert.Equal("ShipTo.PostalCode: Postal code must be four digits.", text);
    }

    [Fact]
    public void An_invalid_result_needs_at_least_one_error()
    {
        Assert.Throws<ArgumentException>(() => ValidationResult.Invalid(new System.Collections.Generic.Dictionary<string, string[]>()));
        Assert.False(ValidationResultExamples.OneError().IsValid);
        Assert.True(ValidationResultExamples.Valid().IsValid);
        Assert.Equal(2, ValidationResultExamples.SeveralErrors().Errors!.Count);
    }
}
