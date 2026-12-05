using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Tests.Shop;

/// <summary>A handler that dispatches itself, to reach the nesting limit.</summary>
public sealed record Recurse(int Level) : ICommand;

public sealed class RecurseHandler(IDispatcher dispatcher, CallLog log) : ICommandHandler<Recurse>
{
    public async ValueTask HandleAsync(Recurse command, CancellationToken ct)
    {
        log.Add("level:" + command.Level);
        await dispatcher.SendAsync(new Recurse(command.Level + 1), ct);
    }
}

/// <summary>Waits until cancelled, to test cancellation during the handler.</summary>
public sealed record WaitForever : ICommand;

public sealed class WaitForeverHandler : ICommandHandler<WaitForever>
{
    public async ValueTask HandleAsync(WaitForever command, CancellationToken ct) =>
        await Task.Delay(Timeout.Infinite, ct);
}

/// <summary>The smallest possible route: the allocation gate measures it.</summary>
public sealed record Ping : IQuery<string>;

public sealed class PingHandler : IQueryHandler<Ping, string>
{
    public ValueTask<string> HandleAsync(Ping query, CancellationToken ct) => new("pong");
}
