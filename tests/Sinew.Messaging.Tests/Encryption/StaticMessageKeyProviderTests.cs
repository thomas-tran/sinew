using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests.Encryption;

public class StaticMessageKeyProviderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task GetCurrentKeyIdAsync_returns_the_current_key_for_every_contract_and_tenant()
    {
        var provider = new StaticMessageKeyProvider(MessageKey.Generate("k2"), [MessageKey.Generate("k1")]);

        Assert.Equal("k2", await provider.GetCurrentKeyIdAsync(new ContractKey("orders.order-placed", 1), null, Ct));
        Assert.Equal("k2", await provider.GetCurrentKeyIdAsync(new ContractKey("other.thing", 3), "seller-42", Ct));
    }

    [Fact]
    public async Task GetKeyAsync_resolves_the_current_and_the_retired_keys()
    {
        var current = MessageKey.Generate("k2");
        var retired = MessageKey.Generate("k1");
        var provider = new StaticMessageKeyProvider(current, [retired]);

        Assert.Same(current, await provider.GetKeyAsync("k2", Ct));
        Assert.Same(retired, await provider.GetKeyAsync("k1", Ct));
    }

    [Fact]
    public async Task GetKeyAsync_for_an_unknown_id_returns_null()
    {
        var provider = new StaticMessageKeyProvider(MessageKey.Generate("k1"));

        Assert.Null(await provider.GetKeyAsync("nope", Ct));
    }

    [Fact]
    public void Constructor_when_two_keys_share_an_id_throws()
    {
        Assert.Throws<ArgumentException>(() => new StaticMessageKeyProvider(MessageKey.Generate("k1"), [MessageKey.Generate("k1")]));
    }

    [Fact]
    public async Task GetKeyAsync_when_cancelled_throws()
    {
        var provider = new StaticMessageKeyProvider(MessageKey.Generate("k1"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await provider.GetKeyAsync("k1", cts.Token));
    }
}
