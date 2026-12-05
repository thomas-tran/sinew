using System;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Tests.Support;

namespace Sinew.Tests;

public class CallerTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void System_without_a_reason_throws(string? reason) =>
        Assert.Throws<ArgumentException>(nameof(reason), () => CallerContext.System(reason!));

    [Fact]
    public void System_caller_carries_its_reason_in_the_service_identity()
    {
        var caller = CallerContext.System("nightly-reconciliation");

        Assert.Equal(CallerKind.System, caller.Kind);
        Assert.Equal("system:nightly-reconciliation", caller.ServiceId);
        Assert.Null(caller.UserId);
    }

    [Fact]
    public void Current_before_a_caller_is_set_throws_with_guidance()
    {
        using var provider = new ServiceCollection().AddSinew().BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var accessor = scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>();

        var error = Assert.Throws<InvalidOperationException>(() => accessor.Current);

        Assert.False(accessor.HasCaller);
        Assert.Contains("ICallerContextAccessor.Set", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Set_twice_with_the_same_identity_is_allowed()
    {
        using var provider = new ServiceCollection().AddSinew().BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var accessor = scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>();

        accessor.Set(TestCallers.User("user-1"));
        accessor.Set(TestCallers.User("user-1"));

        Assert.Equal("user-1", accessor.Current.UserId);
    }

    [Fact]
    public void Set_twice_with_a_different_identity_throws_and_keeps_the_first_caller()
    {
        using var provider = new ServiceCollection().AddSinew().BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var accessor = scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>();
        accessor.Set(TestCallers.User("user-1"));

        Assert.Throws<InvalidOperationException>(() => accessor.Set(TestCallers.User("user-2")));

        Assert.Equal("user-1", accessor.Current.UserId);
    }

    [Fact]
    public void Injected_caller_context_reflects_the_caller_set_after_resolution()
    {
        using var provider = new ServiceCollection().AddSinew().BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var injected = scope.ServiceProvider.GetRequiredService<ICallerContext>();

        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(TestCallers.User("late-user"));

        Assert.Equal("late-user", injected.UserId);
    }

    [Fact]
    public void Scopes_do_not_share_callers()
    {
        using var provider = new ServiceCollection().AddSinew().BuildServiceProvider(validateScopes: true);
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();

        first.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(TestCallers.User());

        Assert.False(second.ServiceProvider.GetRequiredService<ICallerContextAccessor>().HasCaller);
    }
}
