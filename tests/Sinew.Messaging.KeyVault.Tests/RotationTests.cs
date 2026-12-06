using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace Sinew.Messaging.KeyVault.Tests;

public class RotationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeVault _vault = new();
    private readonly FakeTimeProvider _time = new(Support.Start);
    private readonly IConfigurationRoot _catalog = Support.Catalog();

    private KeyVaultMessageKeyProvider Create() => Support.Provider(_vault, _catalog, _time);

    private static OrderPlaced Order() => new(Guid.NewGuid(), "SKU-SECRET-1", 2);

    [Fact]
    public async Task A_key_wrapped_before_a_key_rotation_unwraps_with_the_version_that_wrapped_it()
    {
        var firstVersion = _vault.LatestVersion;
        await Support.AddKeyAsync(Create(), _catalog, "orders-1");
        var secondVersion = _vault.RotateKey();
        await Support.AddKeyAsync(Create(), _catalog, "orders-2");

        var reader = Create();
        await reader.GetKeyAsync("orders-1", Ct);
        await reader.GetKeyAsync("orders-2", Ct);

        Assert.Equal([firstVersion, secondVersion], _vault.UnwrapVersions);
    }

    [Fact]
    public async Task Messages_before_a_rotation_are_read_after_it_and_new_messages_use_the_new_key()
    {
        await Support.AddKeyAsync(Create(), _catalog, "orders-1");
        var before = await Support.Serializer(Create(), _time).SerializeAsync(Order(), ct: Ct);

        _vault.RotateKey();
        await Support.AddKeyAsync(Create(), _catalog, "orders-2");
        var after = await Support.Serializer(Create(), _time).SerializeAsync(Order(), ct: Ct);
        var reader = Support.Serializer(Create(), _time);

        Assert.Equal(("orders-1", "orders-2"), (before.Header.Encryption!.KeyId, after.Header.Encryption!.KeyId));
        Assert.Equal("SKU-SECRET-1", Assert.IsType<OrderPlaced>((await reader.DeserializeAsync(before.Header, before.Payload, Ct)).Message).Sku);
        Assert.Equal("SKU-SECRET-1", Assert.IsType<OrderPlaced>((await reader.DeserializeAsync(after.Header, after.Payload, Ct)).Message).Sku);
    }

    [Fact]
    public async Task A_disabled_key_version_fails_visibly_for_its_keys_and_leaves_newer_keys_working()
    {
        var oldVersion = _vault.LatestVersion;
        await Support.AddKeyAsync(Create(), _catalog, "orders-1");
        _vault.RotateKey();
        await Support.AddKeyAsync(Create(), _catalog, "orders-2");
        _vault.Disable(oldVersion);
        var reader = Create();

        var failure = await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await reader.GetKeyAsync("orders-1", Ct));

        Assert.Contains("HTTP 403", failure.Message, StringComparison.Ordinal);
        Assert.NotNull(await reader.GetKeyAsync("orders-2", Ct));
    }
}
