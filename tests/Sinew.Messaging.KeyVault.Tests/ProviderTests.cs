using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace Sinew.Messaging.KeyVault.Tests;

public class ProviderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeVault _vault = new();
    private readonly FakeTimeProvider _time = new(Support.Start);
    private readonly IConfigurationRoot _catalog = Support.Catalog();

    private KeyVaultMessageKeyProvider Create(KeyVaultKeyProviderOptions? options = null) => Support.Provider(_vault, _catalog, _time, options);

    private static OrderPlaced Order() => new(Guid.NewGuid(), "SKU-SECRET-1", 2);

    [Fact]
    public async Task CreateWrappedKeyAsync_returns_a_token_that_does_not_contain_the_plaintext_key()
    {
        var token = await Create().CreateWrappedKeyAsync(Ct);

        Assert.DoesNotContain(Convert.ToBase64String(_vault.LastPlaintext), token, StringComparison.Ordinal);
        Assert.Equal(32, _vault.LastPlaintext.Length);
    }

    [Fact]
    public async Task CreateWrappedKeyAsync_makes_a_different_key_each_time()
    {
        var provider = Create();

        await provider.CreateWrappedKeyAsync(Ct);
        var first = _vault.LastPlaintext;
        await provider.CreateWrappedKeyAsync(Ct);

        Assert.NotEqual(first, _vault.LastPlaintext);
    }

    [Fact]
    public async Task A_message_encrypted_through_one_provider_is_read_through_another_that_unwraps_the_same_key()
    {
        await Support.AddKeyAsync(Create(), _catalog, "orders-1");
        var message = await Support.Serializer(Create(), _time).SerializeAsync(Order(), ct: Ct);

        var received = await Support.Serializer(Create(), _time).DeserializeAsync(message.Header, message.Payload, Ct);

        Assert.Equal("orders-1", message.Header.Encryption!.KeyId);
        Assert.Equal("SKU-SECRET-1", Assert.IsType<OrderPlaced>(received.Message).Sku);
    }

    [Fact]
    public async Task GetKeyAsync_for_an_id_that_is_not_in_the_catalog_returns_null_without_calling_Key_Vault()
    {
        var provider = Create();
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        var callsBefore = _vault.UnwrapCalls;

        var key = await provider.GetKeyAsync("orders-2", Ct);

        Assert.Null(key);
        Assert.Equal(callsBefore, _vault.UnwrapCalls);
    }

    [Fact]
    public async Task GetKeyAsync_asks_Key_Vault_once_while_the_cached_key_is_fresh()
    {
        var provider = Create();
        await Support.AddKeyAsync(provider, _catalog, "orders-1");

        var first = await provider.GetKeyAsync("orders-1", Ct);
        var second = await provider.GetKeyAsync("orders-1", Ct);

        Assert.Same(first, second);
        Assert.Equal(1, _vault.UnwrapCalls);
    }

    [Fact]
    public async Task GetCurrentKeyIdAsync_returns_the_configured_current_id_and_follows_a_change_without_a_restart()
    {
        var provider = Create();
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        await Support.AddKeyAsync(provider, _catalog, "orders-2", makeCurrent: false);
        var contract = new ContractKey("shop.order-placed", 1);

        var before = await provider.GetCurrentKeyIdAsync(contract, tenant: null, Ct);
        _catalog["CurrentKeyId"] = "orders-2";
        var after = await provider.GetCurrentKeyIdAsync(contract, tenant: null, Ct);

        Assert.Equal(("orders-1", "orders-2"), (before, after));
    }

    [Fact]
    public async Task GetCurrentKeyIdAsync_throws_when_the_current_id_is_missing_or_has_no_wrapped_key()
    {
        var provider = Create();
        var contract = new ContractKey("shop.order-placed", 1);

        var missing = await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await provider.GetCurrentKeyIdAsync(contract, null, Ct));
        _catalog["CurrentKeyId"] = "orders-9";
        var unknown = await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await provider.GetCurrentKeyIdAsync(contract, null, Ct));

        Assert.Contains("CurrentKeyId", missing.Message, StringComparison.Ordinal);
        Assert.Contains("orders-9", unknown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_name_that_differs_from_the_configured_one_only_in_case_is_accepted()
    {
        var configured = new Uri("https://SHOP-KV.vault.azure.net/keys/Orders-Messages");
        var provider = new KeyVaultMessageKeyProvider(configured, _vault.Factory, _catalog, options: null, _time, meters: null, logger: null);

        _catalog["Keys:orders-1"] = await provider.CreateWrappedKeyAsync(Ct);

        Assert.NotNull(await provider.GetKeyAsync("orders-1", Ct));
    }
}
