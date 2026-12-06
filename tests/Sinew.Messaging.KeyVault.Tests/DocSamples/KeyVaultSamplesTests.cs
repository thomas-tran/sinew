using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Sinew.Messaging.KeyVault.Tests.DocSamples;

public class KeyVaultSamplesTests
{
    [Fact]
    public async Task The_registration_sample_makes_the_Key_Vault_provider_the_key_provider_and_adds_a_startup_check()
    {
        var services = new ServiceCollection();
        KeyVaultSamples.AddShippingMessaging(services, Support.Catalog("shipping-1"));
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        Assert.IsType<KeyVaultMessageKeyProvider>(provider.GetRequiredService<IMessageKeyProvider>());
        Assert.Single(provider.GetServices<IHostedService>().OfType<KeyVaultStartupCheck>());
    }

    [Fact]
    public async Task The_create_and_check_samples_make_a_wrapped_key_that_then_passes_the_check()
    {
        var vault = new FakeVault();
        var catalog = Support.Catalog();
        var services = new ServiceCollection()
            .AddSingleton(Support.Provider(vault, catalog, new FakeTimeProvider(Support.Start)))
            .BuildServiceProvider();
        var ct = TestContext.Current.CancellationToken;

        var token = await KeyVaultSamples.CreateNextKeyAsync(services, ct);
        catalog["Keys:shipping-1"] = token;
        catalog["CurrentKeyId"] = "shipping-1";
        await KeyVaultSamples.CheckCurrentKeyAsync(services, ct);

        Assert.StartsWith("sinew-kv1|RSA-OAEP-256|https://shop-kv.vault.azure.net/keys/orders-messages/", token, StringComparison.Ordinal);
        Assert.Equal(1, vault.UnwrapCalls);
    }
}
