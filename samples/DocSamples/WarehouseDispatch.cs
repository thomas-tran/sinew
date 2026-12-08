using System;
using System.Collections.Generic;

namespace DocSamples.WarehouseDispatch;

// #region warehouse-simulator
/// <summary>
/// Application code, not part of Sinew. A stand-in for a warehouse partner that accepts each request ID once and may lose the reply.
/// </summary>
public sealed record DispatchReceipt(Guid RequestId, Guid WarehouseReference, string Status);

public sealed class WarehouseSimulator
{
    private readonly Dictionary<Guid, DispatchReceipt> _accepted = new();

    /// <summary>Accepts the request once per ID. When <paramref name="loseReply"/> is true the work is done but the caller sees a timeout.</summary>
    public DispatchReceipt Submit(Guid requestId, bool loseReply)
    {
        if (!_accepted.TryGetValue(requestId, out var receipt))
        {
            receipt = new DispatchReceipt(requestId, Guid.NewGuid(), "accepted");
            _accepted.Add(requestId, receipt);
        }

        return loseReply ? throw new TimeoutException() : receipt;
    }

    public DispatchReceipt? Find(Guid requestId) => _accepted.GetValueOrDefault(requestId);
}
// #endregion warehouse-simulator

public static class DispatchWorker
{
    // #region dispatch-with-stable-id
    /// <summary>The request ID is chosen and stored before the call, so a lost reply is resolved by asking about the same ID.</summary>
    public static DispatchReceipt SubmitOrRecover(WarehouseSimulator warehouse, Guid requestId, bool loseReply)
    {
        try
        {
            return warehouse.Submit(requestId, loseReply);
        }
        catch (TimeoutException)
        {
            return warehouse.Find(requestId)
                ?? throw new InvalidOperationException("Dispatch outcome still unknown. Send it to an operator.");
        }
    }
    // #endregion dispatch-with-stable-id
}
