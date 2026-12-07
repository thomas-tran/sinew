using System;
using System.Linq;
using System.Reflection;
using Sinew.Messaging;

namespace Sinew.Messaging.Tests;

/// <summary>
/// Types with no use outside the package are internal: hiding is reversible in 1.1, exposing is not. Each one is reached
/// by the supported public path (the relay, <c>AddSagaTimeouts</c>, the contract registry builder).
/// </summary>
public class PublicSurfaceTests
{
    private static readonly Assembly Messaging = typeof(MessageSerializer).Assembly;

    [Theory]
    [InlineData("Sinew.Messaging.BackoffPolicy")]
    [InlineData("Sinew.Messaging.SagaTimeout")]
    [InlineData("Sinew.Messaging.JsonContractCodec`1")]
    public void Implementation_type_is_not_public(string fullName)
    {
        var type = Messaging.GetType(fullName, throwOnError: true);

        Assert.NotNull(type);
        Assert.False(type.IsPublic, $"{fullName} must be internal.");
    }

    [Fact]
    public void Saga_timeout_wire_name_stays_public_and_unchanged()
    {
        Assert.Equal("sinew.saga-timeout", SagaContracts.TimeoutWireName);
    }

    // Record equality on a byte[] compares references, and a store hands back arrays the caller can still change. A
    // ReadOnlyMemory<byte> member keeps the transport side (OutgoingEnvelope.Payload) and the store side consistent.
    [Theory]
    [InlineData(typeof(OutboxMessage), nameof(OutboxMessage.Envelope))]
    [InlineData(typeof(OutboxMessage), nameof(OutboxMessage.Payload))]
    [InlineData(typeof(OutboxMessage), nameof(OutboxMessage.PayloadHash))]
    [InlineData(typeof(InboxEntry), nameof(InboxEntry.PayloadHash))]
    [InlineData(typeof(SagaRecord), nameof(SagaRecord.State))]
    [InlineData(typeof(QuarantineEntry), nameof(QuarantineEntry.Envelope))]
    [InlineData(typeof(QuarantineEntry), nameof(QuarantineEntry.Payload))]
    [InlineData(typeof(SerializedMessage), nameof(SerializedMessage.Payload))]
    [InlineData(typeof(SerializedMessage), nameof(SerializedMessage.PayloadHash))]
    public void Record_byte_member_is_ReadOnlyMemory(Type record, string property)
    {
        Assert.Equal(typeof(ReadOnlyMemory<byte>), record.GetProperty(property)!.PropertyType);
    }

    // Absence is meaningful (no result yet, or the work declined), so these stay nullable.
    [Theory]
    [InlineData(typeof(ReceiptClaim))]
    [InlineData(typeof(IdempotencyResult))]
    public void Record_optional_result_is_nullable_ReadOnlyMemory(Type record)
    {
        Assert.Equal(typeof(ReadOnlyMemory<byte>?), record.GetProperty("Result")!.PropertyType);
    }

    // Sinew.Infrastructure.RouteDescriptor (the manifest, receive-side routes) and MediatR.ISender (Sinew.Compat.MediatR) keep
    // their names. These are the messaging send side, named so one file can use the manifest API, messaging and a migrated
    // MediatR handler without an ambiguous reference.
    [Theory]
    [InlineData("Sinew.Messaging.SenderDescriptor", true)]
    [InlineData("Sinew.Messaging.ITransportSender", true)]
    [InlineData("Sinew.Messaging.RouteDescriptor", false)]
    [InlineData("Sinew.Messaging.ISender", false)]
    public void Send_side_type_has_the_non_colliding_name(string fullName, bool exists)
    {
        Assert.Equal(exists, Messaging.GetType(fullName) is not null);
    }

    // A context the host builds and passes to a user callback has no use outside the host. A public constructor would freeze
    // "anyone can build one" at 1.0 and hand callers an object that is not tied to any message.
    [Fact]
    public void Saga_not_found_context_is_built_by_the_host_only()
    {
        Assert.Empty(typeof(SagaNotFoundContext).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
    }
}
