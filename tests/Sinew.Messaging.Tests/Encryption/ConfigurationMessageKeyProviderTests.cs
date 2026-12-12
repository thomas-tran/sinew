using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;

namespace Sinew.Messaging.Tests.Encryption;

public class ConfigurationMessageKeyProviderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] Material1 = RandomNumberGenerator.GetBytes(32);
    private static readonly byte[] Material2 = RandomNumberGenerator.GetBytes(32);

    private static IConfigurationRoot Config(params (string Key, string Value)[] values)
    {
        var data = new Dictionary<string, string?>();
        foreach (var (key, value) in values)
        {
            data["Sinew:Encryption:" + key] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
    }

    private static ConfigurationMessageKeyProvider Provider(IConfiguration config) =>
        new(config.GetSection("Sinew:Encryption"));

    [Fact]
    public async Task GetCurrentKeyIdAsync_reads_CurrentKeyId()
    {
        var provider = Provider(Config(("CurrentKeyId", "2026-12"), ("Keys:2026-12", Convert.ToBase64String(Material1))));

        Assert.Equal("2026-12", await provider.GetCurrentKeyIdAsync(new ContractKey("a.b", 1), null, Ct));
    }

    [Fact]
    public async Task GetKeyAsync_resolves_the_current_and_older_keys_from_base64()
    {
        var provider = Provider(Config(
            ("CurrentKeyId", "k2"),
            ("Keys:k1", Convert.ToBase64String(Material1)),
            ("Keys:k2", Convert.ToBase64String(Material2))));

        var k1 = await provider.GetKeyAsync("k1", Ct);
        var k2 = await provider.GetKeyAsync("k2", Ct);

        Assert.Equal(Material1, k1!.Material.ToArray());
        Assert.Equal(Material2, k2!.Material.ToArray());
        Assert.Equal("k1", k1.Id);
    }

    [Theory]
    [InlineData("a:b")]
    [InlineData("")]
    [InlineData("a b")]
    public async Task GetKeyAsync_for_an_id_that_is_not_a_valid_key_id_returns_null_even_when_a_value_is_configured_at_that_path(string id)
    {
        var provider = Provider(Config(("CurrentKeyId", "k1"), ("Keys:k1", Convert.ToBase64String(Material1)), ("Keys:a:b", Convert.ToBase64String(Material1)), ("Keys:a b", Convert.ToBase64String(Material1))));

        Assert.Null(await provider.GetKeyAsync(id, Ct));
    }

    [Fact]
    public async Task GetKeyAsync_for_an_id_that_is_not_configured_returns_null()
    {
        var provider = Provider(Config(("CurrentKeyId", "k1"), ("Keys:k1", Convert.ToBase64String(Material1))));

        Assert.Null(await provider.GetKeyAsync("k9", Ct));
    }

    [Fact]
    public async Task GetCurrentKeyIdAsync_when_CurrentKeyId_is_missing_throws_and_says_which_setting()
    {
        var provider = Provider(Config(("Keys:k1", Convert.ToBase64String(Material1))));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await provider.GetCurrentKeyIdAsync(new ContractKey("a.b", 1), null, Ct));

        Assert.Contains("CurrentKeyId", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetCurrentKeyIdAsync_when_CurrentKeyId_names_no_configured_key_throws()
    {
        var provider = Provider(Config(("CurrentKeyId", "k2"), ("Keys:k1", Convert.ToBase64String(Material1))));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await provider.GetCurrentKeyIdAsync(new ContractKey("a.b", 1), null, Ct));

        Assert.Contains("k2", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not base64 !!")]
    [InlineData("AAAA")]
    public async Task GetKeyAsync_when_the_configured_value_is_not_a_256_bit_base64_key_throws_without_echoing_the_value(string value)
    {
        var provider = Provider(Config(("CurrentKeyId", "k1"), ("Keys:k1", value)));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await provider.GetKeyAsync("k1", Ct));

        Assert.Contains("k1", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(value, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetKeyAsync_sees_a_rotation_when_the_configuration_reloads()
    {
        var source = new Dictionary<string, string?>
        {
            ["Sinew:Encryption:CurrentKeyId"] = "k1",
            ["Sinew:Encryption:Keys:k1"] = Convert.ToBase64String(Material1),
        };
        var root = new ConfigurationBuilder().AddInMemoryCollection(source).Build();
        var provider = Provider(root);
        Assert.Equal("k1", await provider.GetCurrentKeyIdAsync(new ContractKey("a.b", 1), null, Ct));

        root["Sinew:Encryption:Keys:k2"] = Convert.ToBase64String(Material2);
        root["Sinew:Encryption:CurrentKeyId"] = "k2";

        Assert.Equal("k2", await provider.GetCurrentKeyIdAsync(new ContractKey("a.b", 1), null, Ct));
        Assert.Equal(Material2, (await provider.GetKeyAsync("k2", Ct))!.Material.ToArray());
        Assert.Equal(Material1, (await provider.GetKeyAsync("k1", Ct))!.Material.ToArray());
    }
}
