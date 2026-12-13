using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace Sinew.Messaging.KeyVault.Tests;

/// <summary>
/// A client bound to one key version never changes, so the provider keeps one per version instead of building one for every unwrap.
/// The Key Vault client library is thread safe and meant to be reused. A new client also has to read the key before it can work
/// locally, which is a call to Key Vault for each unwrap that missed the cache.
/// </summary>
public class ClientReuseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeVault _vault = new();
    private readonly FakeTimeProvider _time = new(Support.Start);
    private readonly IConfigurationRoot _catalog = Support.Catalog();

    private KeyVaultMessageKeyProvider Create() => Support.Provider(_vault, _catalog, _time, new KeyVaultKeyProviderOptions { CacheLifetime = TimeSpan.FromMinutes(5) });

    [Fact]
    public async Task Unwrapping_again_after_the_cache_expired_builds_no_new_client()
    {
        var provider = Create();
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        var version = FakeVault.Versioned(_vault.LatestVersion);

        await provider.GetKeyAsync("orders-1", Ct);
        _time.Advance(TimeSpan.FromMinutes(6));
        await provider.GetKeyAsync("orders-1", Ct);

        Assert.Equal(2, _vault.UnwrapCalls);
        Assert.Equal(1, _vault.ClientsFor(version));
    }

    [Fact]
    public async Task Keys_wrapped_by_one_key_version_share_one_client()
    {
        var provider = Create();
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        await Support.AddKeyAsync(provider, _catalog, "orders-2", makeCurrent: false);
        var version = FakeVault.Versioned(_vault.LatestVersion);

        await provider.GetKeyAsync("orders-1", Ct);
        await provider.GetKeyAsync("orders-2", Ct);

        Assert.Equal(2, _vault.UnwrapCalls);
        Assert.Equal(1, _vault.ClientsFor(version));
    }

    [Fact]
    public async Task Concurrent_unwraps_of_different_keys_of_one_version_share_one_client()
    {
        var provider = Create();
        const int keys = 8;
        for (var i = 0; i < keys; i++)
        {
            await Support.AddKeyAsync(provider, _catalog, $"orders-{i}", makeCurrent: false);
        }

        var version = FakeVault.Versioned(_vault.LatestVersion);
        var release = new TaskCompletionSource();
        _vault.Gate = release.Task;
        var pending = Enumerable.Range(0, keys).Select(i => provider.GetKeyAsync($"orders-{i}", Ct).AsTask()).ToArray();
        release.SetResult();
        await Task.WhenAll(pending);

        Assert.Equal(keys, _vault.UnwrapCalls);
        Assert.Equal(1, _vault.ClientsFor(version));
    }

    [Fact]
    public async Task Each_key_version_gets_its_own_client_and_keeps_it_across_a_rotation()
    {
        var provider = Create();
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        var first = FakeVault.Versioned(_vault.LatestVersion);
        _vault.RotateKey();
        await Support.AddKeyAsync(provider, _catalog, "orders-2");
        var second = FakeVault.Versioned(_vault.LatestVersion);

        await provider.GetKeyAsync("orders-1", Ct);
        await provider.GetKeyAsync("orders-2", Ct);
        _time.Advance(TimeSpan.FromMinutes(6));
        await provider.GetKeyAsync("orders-1", Ct);
        await provider.GetKeyAsync("orders-2", Ct);

        Assert.Equal(4, _vault.UnwrapCalls);
        Assert.Equal((1, 1), (_vault.ClientsFor(first), _vault.ClientsFor(second)));
        Assert.Equal(new[] { first.Segments[^1], second.Segments[^1] }, _vault.UnwrapVersions.Take(2));
    }

    [Fact]
    public async Task Wrapping_still_uses_a_new_client_each_time_because_a_client_without_a_version_can_hold_an_old_one()
    {
        var provider = Create();

        await provider.CreateWrappedKeyAsync(Ct);
        await provider.CreateWrappedKeyAsync(Ct);

        Assert.Equal(2, _vault.ClientsFor(FakeVault.KekUri));
    }

    [Fact]
    public async Task A_failed_unwrap_does_not_poison_the_client_for_the_next_try()
    {
        var provider = Create();
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        _vault.Outage = new InvalidOperationException("down");

        await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await provider.GetKeyAsync("orders-1", Ct));
        _vault.Outage = null;
        var key = await provider.GetKeyAsync("orders-1", Ct);

        Assert.NotNull(key);
    }
}
