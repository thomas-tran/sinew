using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.KeyVault.Tests;

public class RegistrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeVault _vault = new();
    private readonly FakeTimeProvider _time = new(Support.Start);
    private readonly IConfigurationRoot _catalog = Support.Catalog();

    private static ServiceProvider Build(Action<SinewMessagingBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            configure(messaging);
        });
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static void AddOrders(SinewMessagingBuilder messaging) =>
        messaging.AddContract(KeyVaultTestJson.Default.OrderPlaced, destination: "orders", encrypt: true);

    [Fact]
    public async Task UseKeyVaultKeyProvider_registers_the_provider_as_the_services_message_key_provider()
    {
        await using var provider = Build(messaging =>
        {
            messaging.UseKeyVaultKeyProvider(FakeVault.KekUri, _catalog);
            AddOrders(messaging);
        });

        var asInterface = provider.GetRequiredService<IMessageKeyProvider>();

        Assert.IsType<KeyVaultMessageKeyProvider>(asInterface);
        Assert.Same(asInterface, provider.GetRequiredService<KeyVaultMessageKeyProvider>());
    }

    [Fact]
    public void UseKeyVaultKeyProvider_refuses_a_second_key_provider()
    {
        var failure = Assert.Throws<InvalidOperationException>(() => Build(messaging =>
        {
            messaging.UseKeyProvider(new StaticMessageKeyProvider(MessageKey.Generate("k1")));
            messaging.UseKeyVaultKeyProvider(FakeVault.KekUri, _catalog);
        }));

        Assert.Contains("already set", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://shop-kv.vault.azure.net/keys/orders-messages")]
    [InlineData("https://shop-kv.vault.azure.net/keys/orders-messages/0123456789abcdef")]
    [InlineData("https://shop-kv.vault.azure.net/keys/orders-messages?api-version=7.5")]
    [InlineData("https://shop-kv.vault.azure.net/secrets/orders-messages")]
    [InlineData("https://shop-kv.vault.azure.net/")]
    public void The_key_must_be_an_https_Key_Vault_key_URI_without_a_version(string uri)
    {
        var failure = Assert.Throws<ArgumentException>(() => Build(messaging => messaging.UseKeyVaultKeyProvider(new Uri(uri), _catalog)));

        Assert.Contains("https://{vault}.vault.azure.net/keys/{name}", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Options_outside_their_bounds_are_refused_at_registration()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Build(messaging => messaging.UseKeyVaultKeyProvider(FakeVault.KekUri, _catalog, options => options.CacheCapacity = 0)));
    }

    [Fact]
    public async Task The_provider_can_be_created_with_a_user_assigned_managed_identity_without_calling_Azure()
    {
        await using var provider = Build(messaging =>
        {
            messaging.UseKeyVaultKeyProvider(FakeVault.KekUri, _catalog, options => options.ManagedIdentityClientId = "00000000-0000-0000-0000-000000000000");
            AddOrders(messaging);
        });

        Assert.NotNull(provider.GetRequiredService<KeyVaultMessageKeyProvider>());
    }

    [Fact]
    public async Task A_startup_check_is_registered_by_default()
    {
        await using var provider = Build(messaging =>
        {
            messaging.UseKeyVaultKeyProvider(FakeVault.KekUri, _catalog);
            AddOrders(messaging);
        });

        Assert.Single(provider.GetServices<IHostedService>().OfType<KeyVaultStartupCheck>());
    }

    [Fact]
    public async Task Turning_VerifyOnStartup_off_registers_no_startup_check()
    {
        await using var provider = Build(messaging =>
        {
            messaging.UseKeyVaultKeyProvider(FakeVault.KekUri, _catalog, options => options.VerifyOnStartup = false);
            AddOrders(messaging);
        });

        Assert.DoesNotContain(provider.GetServices<IHostedService>(), service => service is KeyVaultStartupCheck);
    }

    [Fact]
    public async Task The_startup_check_passes_when_the_current_key_unwraps()
    {
        var provider = Support.Provider(_vault, _catalog, _time);
        await Support.AddKeyAsync(provider, _catalog, "orders-1");

        await new KeyVaultStartupCheck(provider).StartAsync(Ct);

        Assert.Equal(1, _vault.UnwrapCalls);
    }

    [Fact]
    public async Task The_startup_check_fails_the_host_when_Key_Vault_is_unreachable()
    {
        var provider = Support.Provider(_vault, _catalog, _time);
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        _vault.Outage = new TimeoutException("Key Vault is down");

        await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await new KeyVaultStartupCheck(Support.Provider(_vault, _catalog, _time)).StartAsync(Ct));
    }

    [Fact]
    public async Task The_startup_check_fails_the_host_when_there_is_no_current_key()
    {
        var provider = Support.Provider(_vault, _catalog, _time);

        await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await new KeyVaultStartupCheck(provider).StartAsync(Ct));
    }

    [Fact]
    public async Task The_startup_check_fails_the_host_when_Key_Vault_refuses_the_current_key()
    {
        var provider = Support.Provider(_vault, _catalog, _time);
        var version = _vault.LatestVersion;
        await Support.AddKeyAsync(provider, _catalog, "orders-1");
        _vault.Disable(version);

        await Assert.ThrowsAsync<KeyVaultKeyProviderException>(async () => await new KeyVaultStartupCheck(Support.Provider(_vault, _catalog, _time)).StartAsync(Ct));
    }
}
