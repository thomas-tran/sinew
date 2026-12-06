using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.Encryption;

[Message("orders.order-placed", Version = 1)]
public sealed record SecretOrderPlaced(Guid OrderId, string Sku);

[Message("orders.order-audited", Version = 1)]
public sealed record AuditedOrder(Guid OrderId);

[System.Text.Json.Serialization.JsonSerializable(typeof(SecretOrderPlaced))]
[System.Text.Json.Serialization.JsonSerializable(typeof(AuditedOrder))]
internal sealed partial class WiringJsonContext : System.Text.Json.Serialization.JsonSerializerContext
{
}

public class EncryptionWiringTests
{
    private static ServiceCollection NewServices() => [];

    [Fact]
    public void AddSinewMessaging_when_a_contract_is_encrypted_and_no_key_provider_is_configured_throws_at_registration()
    {
        var services = NewServices();

        var ex = Assert.Throws<InvalidOperationException>(() => services.AddSinewMessaging(m => m
            .UseInMemoryStore()
            .UseInMemoryTransport()
            .AddContract(WiringJsonContext.Default.SecretOrderPlaced, "orders", encrypt: true)));

        Assert.Contains("key provider", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("UseKeyProvider", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddSinewMessaging_with_a_key_provider_encrypts_the_contract_marked_encrypted_and_not_the_other()
    {
        var services = NewServices();
        services.AddSinewMessaging(m => m
            .UseInMemoryStore()
            .UseInMemoryTransport()
            .UseKeyProvider(new StaticMessageKeyProvider(MessageKey.Generate("k1")))
            .AddContract(WiringJsonContext.Default.SecretOrderPlaced, "orders", encrypt: true)
            .AddContract(WiringJsonContext.Default.AuditedOrder, "audit"));
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var serializer = provider.GetRequiredService<MessageSerializer>();

        var secret = await serializer.SerializeAsync(new SecretOrderPlaced(Guid.NewGuid(), "SKU-1"), ct: TestContext.Current.CancellationToken);
        var audited = await serializer.SerializeAsync(new AuditedOrder(Guid.NewGuid()), ct: TestContext.Current.CancellationToken);

        Assert.Equal("k1", secret.Header.Encryption?.KeyId);
        Assert.Null(audited.Header.Encryption);
    }

    [Fact]
    public async Task AddSinewMessaging_without_encrypted_contracts_needs_no_key_provider()
    {
        var services = NewServices();
        services.AddSinewMessaging(m => m
            .UseInMemoryStore()
            .UseInMemoryTransport()
            .AddContract(WiringJsonContext.Default.AuditedOrder, "audit"));
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        Assert.NotNull(provider.GetRequiredService<MessageSerializer>());
    }

    [Fact]
    public void UseKeyProvider_when_called_twice_throws()
    {
        var services = NewServices();
        var keys = new StaticMessageKeyProvider(MessageKey.Generate("k1"));

        Assert.Throws<InvalidOperationException>(() => services.AddSinewMessaging(m => m
            .UseInMemoryStore()
            .UseInMemoryTransport()
            .UseKeyProvider(keys)
            .UseKeyProvider(keys)));
    }
}
