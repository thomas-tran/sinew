using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Tests.Support;

namespace Sinew.Tests;

public class ValueTypeTests
{
    [Fact]
    public void Valid_result_has_no_errors()
    {
        Assert.True(ValidationResult.Valid.IsValid);
        Assert.Null(ValidationResult.Valid.Errors);
    }

    [Fact]
    public void Invalid_with_a_field_carries_that_error()
    {
        var result = ValidationResult.Invalid("City", "City is required.");

        Assert.False(result.IsValid);
        Assert.Equal(["City is required."], result.Errors!["City"]);
    }

    [Fact]
    public void Invalid_with_no_errors_throws() =>
        Assert.Throws<ArgumentException>("errors", () => ValidationResult.Invalid(new Dictionary<string, string[]>()));

    [Fact]
    public void Invalid_with_null_arguments_throws()
    {
        Assert.Throws<ArgumentNullException>(() => ValidationResult.Invalid(null!, "error"));
        Assert.Throws<ArgumentNullException>(() => ValidationResult.Invalid("field", null!));
        Assert.Throws<ArgumentNullException>(() => ValidationResult.Invalid((IReadOnlyDictionary<string, string[]>)null!));
    }

    [Fact]
    public void Unit_values_are_all_equal()
    {
        Unit a = default;
        Unit b = default;

        Assert.True(a == b);
        Assert.False(a != b);
        Assert.True(a.Equals((object)b));
        Assert.False(a.Equals("not a unit"));
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.Equal("()", a.ToString());
    }

    [Fact]
    public void DispatchFailedException_message_names_kind_code_and_detail()
    {
        var withDetail = new DispatchFailedException(new DispatchProblem(FailureKind.NotFound, "not-found", "Order does not exist.", null));
        var withoutDetail = new DispatchFailedException(new DispatchProblem(FailureKind.Shed, "deadline-exceeded", null, null));

        Assert.Equal("Dispatch failed: NotFound (not-found): Order does not exist.", withDetail.Message);
        Assert.Equal("Dispatch failed: Shed (deadline-exceeded).", withoutDetail.Message);
        Assert.Equal(FailureKind.NotFound, withDetail.Kind);
        Assert.Throws<ArgumentNullException>(() => new DispatchFailedException(null!));
    }

    [Theory]
    [InlineData(FailureKind.Shed, 429)]
    [InlineData(FailureKind.Denied, 403)]
    [InlineData(FailureKind.Invalid, 400)]
    [InlineData(FailureKind.NotFound, 404)]
    [InlineData(FailureKind.Conflict, 409)]
    [InlineData(FailureKind.Error, 500)]
    public void DispatchProblem_maps_each_kind_to_an_http_status(FailureKind kind, int status) =>
        Assert.Equal(status, new DispatchProblem(kind, "code", null, null).Status);

    [Fact]
    public void HookResult_Invalid_with_errors_keeps_them()
    {
        var errors = new Dictionary<string, string[]> { ["Sku"] = ["Unknown SKU."] };

        Assert.Throws<ArgumentNullException>(() => HookResult.Invalid((IReadOnlyDictionary<string, string[]>)null!));
        Assert.Same(errors, HookResult.Invalid(errors).Errors);
    }

    [Fact]
    public void Injected_caller_context_exposes_every_property_of_the_current_caller()
    {
        var caller = CallerContext.Create(
            CallerKind.User,
            "test",
            userId: "user-1",
            tenant: "tenant-a",
            deadline: Harness.Epoch,
            actingFor: "user-2");
        using var provider = new ServiceCollection().AddSinew().BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(caller);

        var injected = scope.ServiceProvider.GetRequiredService<ICallerContext>();

        Assert.Equal(CallerKind.User, injected.Kind);
        Assert.Equal("user-1", injected.UserId);
        Assert.Null(injected.ServiceId);
        Assert.Equal("tenant-a", injected.Tenant);
        Assert.Equal(Harness.Epoch, injected.Deadline);
        Assert.Equal("user-2", injected.ActingFor);
        Assert.Empty(injected.Claims);
    }
}
