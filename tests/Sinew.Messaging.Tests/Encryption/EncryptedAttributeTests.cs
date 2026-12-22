using System;
using System.Buffers;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.Encryption;

[Encrypted]
[Message("crm.customer-registered", Version = 1)]
public record CustomerRegistered(Guid CustomerId, [property: PersonalData] string Email);

[Message("crm.business-customer-registered", Version = 1)]
public sealed record BusinessCustomerRegistered(Guid CustomerId, string Email, string TaxNumber) : CustomerRegistered(CustomerId, Email);

[Encrypted]
[Message("crm.customer-moved", Version = 1)]
public readonly record struct CustomerMoved(Guid CustomerId, [property: PersonalData] string Address);

[JsonSerializable(typeof(CustomerRegistered))]
[JsonSerializable(typeof(BusinessCustomerRegistered))]
[JsonSerializable(typeof(CustomerMoved))]
internal sealed partial class EncryptedAttributeJson : JsonSerializerContext
{
}

/// <summary>A contract whose type is marked <c>[Encrypted]</c> is never sent or accepted in clear text, on any registration path.</summary>
public class EncryptedAttributeTests
{
    private const string Email = "alex@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly CustomerRegistered Registered = new(Guid.NewGuid(), Email);

    private static StaticMessageKeyProvider Keys() => new(MessageKey.Generate("k1"));

    public static TheoryData<string> RegistrationPaths => ["builder", "builder encrypt: false", "registry", "registry encrypt: false", "registry codec"];

    private static ContractRegistryBuilder Register(string path, bool inboundOnly = false)
    {
        var json = EncryptedAttributeJson.Default.CustomerRegistered;
        var builder = new ContractRegistryBuilder();
        return path switch
        {
            "registry" => builder.Add("crm.customer-registered", 1, json, "crm", inboundOnly: inboundOnly),
            "registry encrypt: false" => builder.Add("crm.customer-registered", 1, json, "crm", encrypt: false, inboundOnly: inboundOnly),
            "registry codec" => builder.Add("crm.customer-registered", 1, new Utf8EmailCodec(), "crm", inboundOnly: inboundOnly),
            _ => throw new ArgumentOutOfRangeException(nameof(path), path, null),
        };
    }

    private static MessageSerializer Serializer(string path, bool inboundOnly = false)
    {
        if (!path.StartsWith("builder", StringComparison.Ordinal))
        {
            return new MessageSerializer(Register(path, inboundOnly).Build(), TimeProvider.System, new MessageSerializerOptions { ServiceName = "crm", KeyProvider = Keys() });
        }

        var services = new ServiceCollection();
        services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore().UseInMemoryTransport().UseKeyProvider(Keys());
            var json = EncryptedAttributeJson.Default.CustomerRegistered;
            _ = path == "builder"
                ? messaging.AddContract(json, "crm", inboundOnly: inboundOnly)
                : messaging.AddContract(json, "crm", encrypt: false, inboundOnly: inboundOnly);
        });
        return services.BuildServiceProvider(validateScopes: true).GetRequiredService<MessageSerializer>();
    }

    private static MessageSerializer ClearTextSender() => new(
        new ContractRegistryBuilder().Add("crm.customer-registered", 1, ShopJsonContext.Default.OrderPlaced, "crm").Build(),
        TimeProvider.System,
        new MessageSerializerOptions { ServiceName = "attacker" });

    [Theory]
    [MemberData(nameof(RegistrationPaths))]
    public async Task A_marked_contract_is_encrypted_when_sent_whatever_the_registration_says(string path)
    {
        var message = await Serializer(path).SerializeAsync(Registered, ct: Ct);

        Assert.Equal("k1", message.Header.Encryption?.KeyId);
        Assert.Equal(-1, message.Payload.Span.IndexOf("alex@example.com"u8));
    }

    [Theory]
    [MemberData(nameof(RegistrationPaths))]
    public void The_synchronous_Serialize_refuses_a_marked_contract_instead_of_writing_clear_text(string path) =>
        Assert.Throws<InvalidOperationException>(() => Serializer(path).Serialize(Registered));

    [Theory]
    [MemberData(nameof(RegistrationPaths))]
    public async Task A_marked_contract_refuses_a_clear_text_message(string path)
    {
        var clear = ClearTextSender().Serialize(new OrderPlaced(Guid.NewGuid(), Email, 1));
        var header = clear.Header with { ContentType = path == "registry codec" ? Utf8EmailCodec.MediaType : clear.Header.ContentType };

        var received = await Serializer(path).DeserializeAsync(header, clear.Payload, Ct);

        Assert.Equal(RejectReason.EncryptionRequired, received.Reason);
    }

    [Theory]
    [MemberData(nameof(RegistrationPaths))]
    public async Task A_marked_contract_that_is_only_received_refuses_a_clear_text_message(string path)
    {
        var clear = ClearTextSender().Serialize(new OrderPlaced(Guid.NewGuid(), Email, 1));
        var header = clear.Header with { ContentType = path == "registry codec" ? Utf8EmailCodec.MediaType : clear.Header.ContentType };

        var received = await Serializer(path, inboundOnly: true).DeserializeAsync(header, clear.Payload, Ct);

        Assert.Equal(RejectReason.EncryptionRequired, received.Reason);
    }

    [Fact]
    public async Task A_marked_struct_is_encrypted()
    {
        var contracts = new ContractRegistryBuilder().Add("crm.customer-moved", 1, EncryptedAttributeJson.Default.CustomerMoved, "crm").Build();
        var serializer = new MessageSerializer(contracts, TimeProvider.System, new MessageSerializerOptions { ServiceName = "crm", KeyProvider = Keys() });

        var message = await serializer.SerializeAsync(new CustomerMoved(Guid.NewGuid(), "1 Sample Street"), ct: Ct);

        Assert.NotNull(message.Header.Encryption);
    }

    [Fact]
    public async Task A_type_derived_from_a_marked_type_is_encrypted_because_it_carries_the_same_properties()
    {
        var contracts = new ContractRegistryBuilder()
            .Add("crm.business-customer-registered", 1, EncryptedAttributeJson.Default.BusinessCustomerRegistered, "crm")
            .Build();
        var serializer = new MessageSerializer(contracts, TimeProvider.System, new MessageSerializerOptions { ServiceName = "crm", KeyProvider = Keys() });

        var message = await serializer.SerializeAsync(new BusinessCustomerRegistered(Guid.NewGuid(), Email, "DE123"), ct: Ct);

        Assert.NotNull(message.Header.Encryption);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddSinewMessaging_without_a_key_provider_fails_at_registration_and_names_the_marked_contract(bool inboundOnly)
    {
        var failure = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddSinewMessaging(messaging => messaging
            .UseInMemoryStore()
            .UseInMemoryTransport()
            .AddContract(EncryptedAttributeJson.Default.CustomerRegistered, "crm", inboundOnly: inboundOnly)));

        Assert.Contains("crm.customer-registered", failure.Message, StringComparison.Ordinal);
        Assert.Contains("[Encrypted]", failure.Message, StringComparison.Ordinal);
        Assert.Contains("UseKeyProvider", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_serializer_without_a_key_provider_fails_when_created_and_names_the_marked_contract()
    {
        var failure = Assert.Throws<InvalidOperationException>(() => new MessageSerializer(Register("registry").Build(), TimeProvider.System));

        Assert.Contains("crm.customer-registered", failure.Message, StringComparison.Ordinal);
        Assert.Contains("[Encrypted]", failure.Message, StringComparison.Ordinal);
    }

    private sealed class Utf8EmailCodec : IContractCodec<CustomerRegistered>
    {
        public const string MediaType = "text/plain";

        public string ContentType => MediaType;

        public void Encode(CustomerRegistered message, IBufferWriter<byte> writer) => writer.Write(System.Text.Encoding.UTF8.GetBytes(message.Email));

        public CustomerRegistered Decode(ReadOnlySequence<byte> payload) => new(Guid.Empty, System.Text.Encoding.UTF8.GetString(payload.ToArray()));
    }
}
