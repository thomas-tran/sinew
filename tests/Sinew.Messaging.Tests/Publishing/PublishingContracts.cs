using System;
using System.Text.Json.Serialization;

namespace Sinew.Messaging.Tests.Publishing;

[Message("orders.order-shipped", Version = 2)]
public sealed record OrderShipped(Guid OrderId, string Carrier) : IIntegrationEvent;

[Message("orders.order-cancelled")]
public sealed record OrderCancelled(Guid OrderId) : IIntegrationEvent;

/// <summary>An integration event with no <see cref="MessageAttribute"/>: it has no wire name, so it cannot be registered.</summary>
public sealed record Unnamed(Guid Id) : IIntegrationEvent;

/// <summary>Has a wire name but is never registered with the builder.</summary>
[Message("orders.never-registered")]
public sealed record NeverRegistered(Guid Id) : IIntegrationEvent;

/// <summary>An in-process event: the outbox must not touch it.</summary>
public sealed record LocalOnly(Guid Id) : IEvent;

[JsonSerializable(typeof(OrderShipped))]
[JsonSerializable(typeof(OrderCancelled))]
[JsonSerializable(typeof(Unnamed))]
[JsonSerializable(typeof(NeverRegistered))]
internal sealed partial class PublishingJsonContext : JsonSerializerContext
{
}
