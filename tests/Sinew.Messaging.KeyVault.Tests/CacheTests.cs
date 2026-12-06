using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace Sinew.Messaging.KeyVault.Tests;

public class CacheTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeVault _vault = new();
    private readonly FakeTimeProvider _time = new(Support.Start);
    private readonly IConfigurationRoot _catalog = Support.Catalog();

    private KeyVaultMessageKeyProvider Create(KeyVaultKeyProviderOptions? options = null) => Support.Provider(_vault, _catalog, _time, options);

    private static KeyVaultKeyProviderOptions Lifetime(TimeSpan lifetime, int capacity = 64) =>
        new() { CacheLifetime = lifetime, CacheCapacity = capacity };

    [Fact]
    public async Task GetKeyAsync_asks_Key_Vault_again_once_the_cache_lifetime_has_passed_and_not_before()
    {
        var provider = Create(Lifetime(TimeSpan.FromMinutes(5)));
        await Support.AddKeyAsync(provider, _catalog, "orders-1");

        await provider.GetKeyAsync("orders-1", Ct);
        _time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        await provider.GetKeyAsync("orders-1", Ct);
        var beforeExpiry = _vault.UnwrapCalls;
        _time.Advance(TimeSpan.FromSeconds(1));
        await provider.GetKeyAsync("orders-1", Ct);

        Assert.Equal((1, 2), (beforeExpiry, _vault.UnwrapCalls));
    }

    [Fact]
    public async Task The_lifetime_is_absolute_so_using_a_key_does_not_extend_it()
    {
        var provider = Create(Lifetime(TimeSpan.FromMinutes(10)));
        await Support.AddKeyAsync(provider, _catalog, "orders-1");

        await provider.GetKeyAsync("orders-1", Ct);
        _time.Advance(TimeSpan.FromMinutes(6));
        await provider.GetKeyAsync("orders-1", Ct);
        _time.Advance(TimeSpan.FromMinutes(5));
        await provider.GetKeyAsync("orders-1", Ct);

        Assert.Equal(2, _vault.UnwrapCalls);
    }

    [Fact]
    public async Task An_expired_key_is_never_served_when_Key_Vault_is_down()
    {
        var provider = Create(Lifetime(TimeSpan.FromMinutes(5)));
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        await provider.GetKeyAsync("orders-1", Ct);

        _time.Advance(TimeSpan.FromMinutes(5));
        _vault.Outage = new TimeoutException("Key Vault is down");

        await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await provider.GetKeyAsync("orders-1", Ct));
    }

    [Fact]
    public async Task The_cache_holds_at_most_its_capacity_and_drops_the_key_cached_longest_ago()
    {
        var provider = Create(Lifetime(TimeSpan.FromHours(1), capacity: 2));
        foreach (var id in new[] { "k1", "k2", "k3" })
        {
            await Support.AddKeyAsync(provider, _catalog, id);
            await provider.GetKeyAsync(id, Ct);
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        var afterFill = _vault.UnwrapCalls;
        await provider.GetKeyAsync("k2", Ct);
        await provider.GetKeyAsync("k3", Ct);
        var afterNewest = _vault.UnwrapCalls;
        await provider.GetKeyAsync("k1", Ct);

        Assert.Equal((3, 3, 4), (afterFill, afterNewest, _vault.UnwrapCalls));
    }

    [Fact]
    public async Task Concurrent_requests_for_one_key_share_one_Key_Vault_call()
    {
        var provider = Create();
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        var gate = new TaskCompletionSource();
        _vault.Gate = gate.Task;

        var requests = Enumerable.Range(0, 5).Select(_ => provider.GetKeyAsync("orders-1", Ct).AsTask()).ToArray();
        gate.SetResult();
        var keys = await Task.WhenAll(requests);

        Assert.Equal(1, _vault.UnwrapCalls);
        Assert.All(keys, key => Assert.Same(keys[0], key));
    }

    [Fact]
    public async Task A_caller_that_cancels_does_not_cancel_the_unwrap_other_callers_wait_for()
    {
        var provider = Create();
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        var gate = new TaskCompletionSource();
        _vault.Gate = gate.Task;
        using var cancel = new CancellationTokenSource();

        var impatient = provider.GetKeyAsync("orders-1", cancel.Token).AsTask();
        var patient = provider.GetKeyAsync("orders-1", Ct).AsTask();
        await cancel.CancelAsync();
        gate.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => impatient);
        Assert.NotNull(await patient);
    }

    [Fact]
    public async Task A_wrapped_key_replaced_in_the_catalog_is_read_again_not_served_from_the_cache()
    {
        var provider = Create();
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        await provider.GetKeyAsync("orders-1", Ct);

        _catalog["Keys:orders-1"] = await provider.CreateWrappedKeyAsync(Ct);
        await provider.GetKeyAsync("orders-1", Ct);

        Assert.Equal(2, _vault.UnwrapCalls);
    }

    [Fact]
    public async Task A_key_removed_from_the_catalog_stops_resolving_at_once_even_while_cached()
    {
        var provider = Create();
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        await provider.GetKeyAsync("orders-1", Ct);

        _catalog["Keys:orders-1"] = null;

        Assert.Null(await provider.GetKeyAsync("orders-1", Ct));
    }

    [Fact(Timeout = 15000)]
    public async Task An_unwrap_that_gets_no_answer_fails_after_the_timeout()
    {
        var provider = Create(new KeyVaultKeyProviderOptions { UnwrapTimeout = TimeSpan.FromSeconds(10) });
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        _vault.Gate = new TaskCompletionSource().Task;

        var pending = provider.GetKeyAsync("orders-1", TestContext.Current.CancellationToken).AsTask();
        _time.Advance(TimeSpan.FromSeconds(10));

        var failure = await Assert.ThrowsAsync<KeyVaultKeyProviderException>(() => pending);
        Assert.Contains("orders-1", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 64, 30)]
    [InlineData(86401, 64, 30)]
    [InlineData(60, 0, 30)]
    [InlineData(60, 4097, 30)]
    [InlineData(60, 64, 0)]
    public void Options_outside_the_bounds_are_refused_when_the_provider_is_created(int lifetimeSeconds, int capacity, int timeoutSeconds)
    {
        var options = new KeyVaultKeyProviderOptions
        {
            CacheLifetime = TimeSpan.FromSeconds(lifetimeSeconds),
            CacheCapacity = capacity,
            UnwrapTimeout = TimeSpan.FromSeconds(timeoutSeconds),
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => Create(options));
    }
}
