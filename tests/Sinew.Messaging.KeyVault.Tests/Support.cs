using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace Sinew.Messaging.KeyVault.Tests;

[Message("shop.order-placed", Version = 1)]
public sealed record OrderPlaced(Guid OrderId, string Sku, int Quantity);

[JsonSerializable(typeof(OrderPlaced))]
internal sealed partial class KeyVaultTestJson : JsonSerializerContext
{
}

internal static class Support
{
    public static readonly DateTimeOffset Start = new(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);

    public static IConfigurationRoot Catalog(string? current = null) => new ConfigurationBuilder()
        .AddInMemoryCollection(current is null ? [] : new Dictionary<string, string?> { ["CurrentKeyId"] = current })
        .Build();

    public static KeyVaultMessageKeyProvider Provider(FakeVault vault, IConfiguration catalog, FakeTimeProvider time, KeyVaultKeyProviderOptions? options = null) =>
        new(FakeVault.KekUri, vault.Factory, catalog, options, time, meters: null, logger: null);

    /// <summary>Creates a wrapped key and puts it in the catalog under <paramref name="id"/>.</summary>
    public static async Task<string> AddKeyAsync(KeyVaultMessageKeyProvider provider, IConfigurationRoot catalog, string id, bool makeCurrent = true)
    {
        var token = await provider.CreateWrappedKeyAsync(TestContext.Current.CancellationToken);
        catalog[$"Keys:{id}"] = token;
        if (makeCurrent)
        {
            catalog["CurrentKeyId"] = id;
        }

        return token;
    }

    public static MessageSerializer Serializer(IMessageKeyProvider provider, FakeTimeProvider time) =>
        new(
            new ContractRegistryBuilder().Add("shop.order-placed", 1, KeyVaultTestJson.Default.OrderPlaced, destination: "orders", encrypt: true).Build(),
            time,
            new MessageSerializerOptions { ServiceName = "orders", KeyProvider = provider });
}
