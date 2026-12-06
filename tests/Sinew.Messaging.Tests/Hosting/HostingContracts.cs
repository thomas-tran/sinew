using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Channels;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests.Hosting;

[Message("shipping.shipment-booked", Version = 1)]
public sealed record ShipmentBooked(Guid OrderId, string Carrier) : IIntegrationEvent;

[Message("notifications.customer-notified", Version = 1)]
public sealed record CustomerNotified(Guid OrderId) : IIntegrationEvent;

/// <summary>Has a contract and a destination but no handler anywhere, so the consumer host must refuse it with a reason.</summary>
[Message("shipping.shipment-lost", Version = 1)]
public sealed record ShipmentLost(Guid OrderId) : IIntegrationEvent;

[JsonSerializable(typeof(ShipmentBooked))]
[JsonSerializable(typeof(CustomerNotified))]
[JsonSerializable(typeof(ShipmentLost))]
internal sealed partial class HostingJsonContext : JsonSerializerContext
{
}

/// <summary>What a handler saw of its own scope. Lets a test assert the caller and the transaction without a second handler.</summary>
public sealed record ScopeFacts(CallerKind CallerKind, string? Tenant, bool HasTransaction, IDispatcher Dispatcher, StoreTransactionAccessor Transactions);

/// <summary>
/// Scripts the <see cref="BookShipmentHandler"/> of a test host and records what it did. Shared by every host of one test, because
/// two hosts that share a store are two processes of one service and their handlers run the same code.
/// </summary>
public sealed class ShipmentProbe
{
    private readonly ConcurrentQueue<Guid> _entered = new();
    private readonly ConcurrentQueue<Guid> _completed = new();
    private readonly ConcurrentQueue<ScopeFacts> _facts = new();
    private readonly Channel<Guid> _enteredSignal = Channel.CreateUnbounded<Guid>();

    /// <summary>The behaviour of the handler. Defaults to completing at once.</summary>
    public Func<ShipmentBooked, ScopeFacts, CancellationToken, ValueTask> Script { get; set; } = static (_, _, _) => default;

    public IReadOnlyCollection<Guid> Entered => _entered.ToArray();

    /// <summary>Orders whose handler returned. The handler returns before the consumer commits, so this is "ran to the end", not "committed".</summary>
    public IReadOnlyCollection<Guid> Completed => _completed.ToArray();

    public IReadOnlyCollection<ScopeFacts> Facts => _facts.ToArray();

    internal async ValueTask HandleAsync(ShipmentBooked evt, ScopeFacts facts, CancellationToken ct)
    {
        _entered.Enqueue(evt.OrderId);
        _facts.Enqueue(facts);
        _enteredSignal.Writer.TryWrite(evt.OrderId);
        await Script(evt, facts, ct);
        _completed.Enqueue(evt.OrderId);
    }

    public async Task WaitForEnteredAsync(int count, CancellationToken ct)
    {
        for (var i = 0; i < count; i++)
        {
            await _enteredSignal.Reader.ReadAsync(ct);
        }
    }
}

public sealed class BookShipmentHandler(
    ShipmentProbe probe,
    IDispatcher dispatcher,
    StoreTransactionAccessor transactions,
    ICallerContext caller) : IEventHandler<ShipmentBooked>
{
    public ValueTask HandleAsync(ShipmentBooked evt, CancellationToken ct) =>
        probe.HandleAsync(evt, new ScopeFacts(caller.Kind, caller.Tenant, transactions.Current is not null, dispatcher, transactions), ct);
}
