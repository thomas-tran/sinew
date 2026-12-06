using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace Sinew.Messaging.KeyVault.Tests;

public class FailureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeVault _vault = new();
    private readonly FakeTimeProvider _time = new(Support.Start);
    private readonly IConfigurationRoot _catalog = Support.Catalog();
    private readonly CapturingLogger<KeyVaultMessageKeyProvider> _log = new();

    private KeyVaultMessageKeyProvider Create(RecordingMeterFactory? meters = null) =>
        new(FakeVault.KekUri, _vault.Factory, _catalog, options: null, _time, meters, _log);

    private static OrderPlaced Order() => new(Guid.NewGuid(), "SKU-SECRET-1", 2);

    private static string Tamper(string token)
    {
        var parts = token.Split('|');
        var wrapped = Convert.FromBase64String(parts[3]);
        wrapped[20] ^= 0x01;
        parts[3] = Convert.ToBase64String(wrapped);
        return string.Join('|', parts);
    }

    [Fact]
    public async Task GetKeyAsync_throws_when_Key_Vault_is_unreachable_and_works_again_once_it_recovers()
    {
        var provider = Create();
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        _vault.Outage = new TimeoutException("Key Vault is down");

        var failure = await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await provider.GetKeyAsync("orders-1", Ct));
        _vault.Outage = null;
        var recovered = await provider.GetKeyAsync("orders-1", Ct);

        Assert.IsType<TimeoutException>(failure.InnerException);
        Assert.Contains("orders-1", failure.Message, StringComparison.Ordinal);
        Assert.NotNull(recovered);
    }

    [Fact]
    public async Task A_key_cached_before_an_outage_keeps_working_until_its_lifetime_ends()
    {
        var provider = Create();
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        await provider.GetKeyAsync("orders-1", Ct);

        _vault.Outage = new TimeoutException("Key Vault is down");

        Assert.NotNull(await provider.GetKeyAsync("orders-1", Ct));
    }

    [Fact]
    public async Task SerializeAsync_fails_when_Key_Vault_is_down_and_never_produces_a_plaintext_message()
    {
        var provider = Create();
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        _vault.Outage = new HttpRequestException("connection refused");

        await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await Support.Serializer(provider, _time).SerializeAsync(Order(), ct: Ct));
    }

    [Fact]
    public async Task DeserializeAsync_fails_when_Key_Vault_is_down_so_the_transport_redelivers_instead_of_rejecting()
    {
        await Support.AddKeyAsync(Create(), _catalog, "orders-1");
        var message = await Support.Serializer(Create(), _time).SerializeAsync(Order(), ct: Ct);
        _vault.Outage = new RequestFailedException(503, "Service Unavailable");

        await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () =>
            await Support.Serializer(Create(), _time).DeserializeAsync(message.Header, message.Payload, Ct));
    }

    [Fact]
    public async Task CreateWrappedKeyAsync_throws_when_Key_Vault_is_down_and_returns_nothing()
    {
        _vault.Outage = new RequestFailedException(403, "Forbidden");

        var failure = await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await Create().CreateWrappedKeyAsync(Ct));

        Assert.Contains("HTTP 403", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateWrappedKeyAsync_refuses_a_result_that_does_not_say_which_key_version_wrapped_it()
    {
        _vault.OmitVersionInWrapResult = true;

        await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await Create().CreateWrappedKeyAsync(Ct));
    }

    [Fact]
    public async Task A_cancelled_caller_gets_OperationCanceledException_not_a_provider_failure()
    {
        var provider = Create();
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await provider.GetKeyAsync("orders-1", cancelled.Token));
    }

    [Fact]
    public async Task A_wrapped_key_that_was_altered_does_not_unwrap_and_is_not_reported_as_unknown()
    {
        var provider = Create();
        _catalog["Keys:orders-1"] = Tamper(await provider.CreateWrappedKeyAsync(Ct));

        var failure = await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await provider.GetKeyAsync("orders-1", Ct));

        Assert.Contains("HTTP 400", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_catalog_value_that_is_not_a_token_is_refused_without_calling_Key_Vault_and_without_echoing_it()
    {
        _catalog["Keys:orders-1"] = "QUJDREVGRw==";

        var failure = await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await Create().GetKeyAsync("orders-1", Ct));

        Assert.Equal(0, _vault.UnwrapCalls);
        Assert.DoesNotContain("QUJDREVGRw", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://attacker.vault.azure.net/keys/orders-messages/0123456789abcdef")]
    [InlineData("https://shop-kv.vault.azure.net/keys/other-key/0123456789abcdef")]
    [InlineData("http://shop-kv.vault.azure.net/keys/orders-messages/0123456789abcdef")]
    [InlineData("https://shop-kv.vault.azure.net/keys/orders-messages")]
    [InlineData("https://shop-kv.vault.azure.net/keys/orders-messages/a/b")]
    [InlineData("https://shop-kv.vault.azure.net:8443/keys/orders-messages/0123456789abcdef")]
    public async Task A_token_that_names_another_vault_key_or_shape_is_refused_before_any_call_is_made(string uri)
    {
        var provider = Create();
        var token = await provider.CreateWrappedKeyAsync(Ct);
        var parts = token.Split('|');
        parts[2] = uri;
        _catalog["Keys:orders-1"] = string.Join('|', parts);
        var requestsBefore = _vault.ClientRequests.Count;

        await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await provider.GetKeyAsync("orders-1", Ct));

        Assert.Equal((0, requestsBefore), (_vault.UnwrapCalls, _vault.ClientRequests.Count));
    }

    [Fact]
    public async Task A_token_that_names_another_algorithm_is_refused_before_any_call_is_made()
    {
        var provider = Create();
        var parts = (await provider.CreateWrappedKeyAsync(Ct)).Split('|');
        parts[1] = "RSA1_5";
        _catalog["Keys:orders-1"] = string.Join('|', parts);

        await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await provider.GetKeyAsync("orders-1", Ct));

        Assert.Equal(0, _vault.UnwrapCalls);
    }

    [Fact]
    public async Task A_wrapped_value_that_is_not_256_bits_is_refused()
    {
        var wrapped = Convert.ToBase64String(_vault.WrapRaw(_vault.LatestVersion, new byte[16]));
        _catalog["Keys:orders-1"] = $"sinew-kv1|RSA-OAEP-256|{FakeVault.Versioned(_vault.LatestVersion)}|{wrapped}";

        var failure = await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await Create().GetKeyAsync("orders-1", Ct));

        Assert.Contains("16 bytes", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_version_that_does_not_exist_fails_visibly()
    {
        var provider = Create();
        var parts = (await provider.CreateWrappedKeyAsync(Ct)).Split('|');
        parts[2] = FakeVault.Versioned("ffffffffffffffffffffffffffffffff").ToString();
        _catalog["Keys:orders-1"] = string.Join('|', parts);

        var failure = await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await provider.GetKeyAsync("orders-1", Ct));

        Assert.Contains("HTTP 404", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Logs_and_exceptions_never_contain_the_plaintext_key_or_the_wrapped_value()
    {
        var provider = Create();
        var token = await Support.AddKeyAsync(provider, _catalog, "orders-1");
        var plaintext = Convert.ToBase64String(_vault.LastPlaintext);
        var wrapped = token.Split('|')[3];
        _vault.Outage = new TimeoutException("Key Vault is down");
        var outage = await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await provider.GetKeyAsync("orders-1", Ct));
        _vault.Outage = null;
        _catalog["Keys:orders-2"] = Tamper(token);
        var tamper = await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await provider.GetKeyAsync("orders-2", Ct));
        _catalog["Keys:orders-3"] = "garbage-" + wrapped;
        var garbage = await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await provider.GetKeyAsync("orders-3", Ct));

        var everything = string.Join('\n', _log.Lines.Concat([outage.ToString(), tamper.ToString(), garbage.ToString()]));

        Assert.NotEmpty(_log.Lines);
        Assert.DoesNotContain(plaintext, everything, StringComparison.Ordinal);
        Assert.DoesNotContain(wrapped, everything, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Calls_to_Key_Vault_and_cache_hits_are_counted_by_operation_and_outcome()
    {
        using var meters = new RecordingMeterFactory();
        var provider = Create(meters);
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        await provider.GetKeyAsync("orders-1", Ct);
        await provider.GetKeyAsync("orders-1", Ct);
        _catalog["Keys:orders-2"] = Tamper(await provider.CreateWrappedKeyAsync(Ct));
        await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await provider.GetKeyAsync("orders-2", Ct));

        var seen = meters.Measurements.Select(m => $"{m.Name}[{m.Tags}]").ToArray();

        Assert.Equal(2, seen.Count(m => m == "sinew.keyvault.calls[sinew.keyvault.operation=wrap,sinew.keyvault.outcome=success]"));
        Assert.Single(seen, "sinew.keyvault.calls[sinew.keyvault.operation=unwrap,sinew.keyvault.outcome=success]");
        Assert.Single(seen, "sinew.keyvault.calls[sinew.keyvault.operation=unwrap,sinew.keyvault.outcome=failure]");
        Assert.Single(seen, "sinew.keyvault.cache.hits[]");
    }
}
