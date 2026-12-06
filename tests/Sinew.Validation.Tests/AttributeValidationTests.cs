using System.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Validation.Tests;

public class AttributeValidationTests
{
    private static ServiceProvider Provider() => new ServiceCollection()
        .AddSingleton<HandlerLog>()
        .AddSinew()
        .AddValidation()
        .AddSinewAttributeValidation()
        .AddTestsModule()
        .BuildServiceProvider(validateScopes: true);

    private static async Task<(DispatchResult<string> Result, int HandlerCalls)> TrySend(ICommand<string> command)
    {
        await using var provider = Provider();
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("test"));

        var result = await scope.ServiceProvider.GetRequiredService<IDispatcher>().TrySendAsync(command, TestContext.Current.CancellationToken);
        return (result, provider.GetRequiredService<HandlerLog>().Calls);
    }

    private static PlaceOrder ValidOrder() => new("Paris", 2, [new OrderLine(1)]);

    [Fact]
    public async Task Send_when_the_message_satisfies_its_attributes_reaches_the_handler()
    {
        var (result, calls) = await TrySend(ValidOrder());

        Assert.True(result.IsSuccess);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Send_when_a_property_breaks_its_attribute_returns_Invalid_without_calling_the_handler()
    {
        var (result, calls) = await TrySend(ValidOrder() with { Quantity = 0 });

        Assert.Equal(FailureKind.Invalid, result.Failure);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Send_when_a_property_breaks_its_attribute_names_the_field_and_the_rule()
    {
        var (result, _) = await TrySend(ValidOrder() with { Quantity = 0 });

        var errors = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string[]>>(result.Problem?.Errors);
        Assert.Equal("The field Quantity must be between 1 and 10.", Assert.Single(errors["Quantity"]));
    }

    [Fact]
    public async Task Send_when_several_properties_are_invalid_reports_all_of_them()
    {
        var (result, _) = await TrySend(ValidOrder() with { City = "", Quantity = 0 });

        Assert.Equal(["City", "Quantity"], result.Problem!.Errors!.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Send_when_a_collection_item_is_invalid_names_the_item_path()
    {
        var (result, _) = await TrySend(ValidOrder() with { Lines = [new OrderLine(1), new OrderLine(0)] });

        Assert.Contains("Lines[1].Quantity", result.Problem!.Errors!.Keys);
    }

    [Fact]
    public async Task Send_when_IValidatableObject_reports_an_error_returns_Invalid()
    {
        var (result, calls) = await TrySend(new Refund("damaged", 0));

        Assert.Equal(FailureKind.Invalid, result.Failure);
        Assert.Equal("Amount must be positive.", Assert.Single(result.Problem!.Errors!["Amount"]));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Send_when_the_message_type_is_not_marked_validatable_fails_with_an_actionable_exception()
    {
        await using var provider = Provider();
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("test"));
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await dispatcher.SendAsync(new Unmarked("x"), TestContext.Current.CancellationToken));

        Assert.Contains("[ValidatableType]", ex.Message, StringComparison.Ordinal);
        Assert.Contains(typeof(Unmarked).FullName!, ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, provider.GetRequiredService<HandlerLog>().Calls);
    }

    [Fact]
    public async Task Send_when_cancelled_before_validation_throws_without_calling_the_handler()
    {
        await using var provider = Provider();
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("test"));
        using var cts = new System.Threading.CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(ValidOrder(), cts.Token));

        Assert.Equal(0, provider.GetRequiredService<HandlerLog>().Calls);
    }

    [Fact]
    public void AddSinewAttributeValidation_called_twice_registers_the_engine_once()
    {
        var services = new ServiceCollection().AddSinewAttributeValidation().AddSinewAttributeValidation();

        Assert.Single(services, d => d.ServiceType == typeof(AttributeValidationEngine));
    }
}
