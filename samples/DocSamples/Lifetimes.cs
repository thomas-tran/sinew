using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Sinew;

namespace DocSamples.Lifetimes;

public sealed record GetRate(string Currency) : IQuery<decimal>;

// #region singleton-handler
/// <summary>Reads a table that never changes and keeps no per-request state, so one instance can serve every dispatch.</summary>
[HandlerLifetime(HandlerLifetime.Singleton)]
public sealed class GetRateHandler : IQueryHandler<GetRate, decimal>
{
    private static readonly Dictionary<string, decimal> Rates = new(StringComparer.Ordinal) { ["EUR"] = 1.08m, ["GBP"] = 1.27m };

    public ValueTask<decimal> HandleAsync(GetRate query, CancellationToken ct) =>
        new(Rates.GetValueOrDefault(query.Currency, 1m));
}
// #endregion singleton-handler

public sealed record SendReceipt(string Email, decimal Total) : ICommand;

// #region transient-handler
/// <summary>Builds a message in a field while it runs. A new instance per dispatch means no other dispatch can see it.</summary>
[HandlerLifetime(HandlerLifetime.Transient)]
public sealed class SendReceiptHandler : ICommandHandler<SendReceipt>
{
    private readonly List<string> _lines = [];

    public ValueTask HandleAsync(SendReceipt command, CancellationToken ct)
    {
        _lines.Add($"To: {command.Email}");
        _lines.Add($"Total: {command.Total:F2}");
        Console.WriteLine(string.Join(Environment.NewLine, _lines));
        return default;
    }
}
// #endregion transient-handler

public sealed record GetOpenOrders(Guid CustomerId) : IQuery<int>;

// #region scoped-handler
/// <summary>No attribute: scoped, which is right for a handler that uses the request's DbContext.</summary>
public sealed class GetOpenOrdersHandler : IQueryHandler<GetOpenOrders, int>
{
    public ValueTask<int> HandleAsync(GetOpenOrders query, CancellationToken ct) => new(0);
}
// #endregion scoped-handler
