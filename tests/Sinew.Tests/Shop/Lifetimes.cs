using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Tests.Shop;

// One query per lifetime. The handler returns the identity of the instance that ran, so a test can tell whether two
// dispatches shared one. Disposal is written to the CallLog, which outlives every scope.

public sealed record WhoHandlesScoped : IQuery<Guid>;

public sealed class ScopedWhoHandler : IQueryHandler<WhoHandlesScoped, Guid>
{
    private readonly Guid _id = Guid.NewGuid();

    public ValueTask<Guid> HandleAsync(WhoHandlesScoped query, CancellationToken ct) => new(_id);
}

public sealed record WhoHandlesSingleton : IQuery<Guid>;

[HandlerLifetime(HandlerLifetime.Singleton)]
public sealed class SingletonWhoHandler : IQueryHandler<WhoHandlesSingleton, Guid>
{
    private readonly Guid _id = Guid.NewGuid();

    public ValueTask<Guid> HandleAsync(WhoHandlesSingleton query, CancellationToken ct) => new(_id);
}

public sealed record WhoHandlesTransient : IQuery<Guid>;

[HandlerLifetime(HandlerLifetime.Transient)]
public sealed class TransientWhoHandler : IQueryHandler<WhoHandlesTransient, Guid>
{
    private readonly Guid _id = Guid.NewGuid();

    public ValueTask<Guid> HandleAsync(WhoHandlesTransient query, CancellationToken ct) => new(_id);
}

public sealed record DisposeScoped : IQuery<string>;

public sealed class DisposableScopedHandler(CallLog log) : IQueryHandler<DisposeScoped, string>, IDisposable
{
    public ValueTask<string> HandleAsync(DisposeScoped query, CancellationToken ct) => new("scoped");

    public void Dispose() => log.Add("disposed:scoped");
}

public sealed record DisposeSingleton : IQuery<string>;

[HandlerLifetime(HandlerLifetime.Singleton)]
public sealed class DisposableSingletonHandler(CallLog log) : IQueryHandler<DisposeSingleton, string>, IAsyncDisposable
{
    public ValueTask<string> HandleAsync(DisposeSingleton query, CancellationToken ct) => new("singleton");

    public ValueTask DisposeAsync()
    {
        log.Add("disposed:singleton");
        return default;
    }
}

public sealed record DisposeTransient : IQuery<string>;

// SNW0009 warns about this shape (the scope keeps every instance until it ends); Sinew.Tests.csproj lists it in NoWarn
// because a diagnostic reported by the generator has no syntax tree, so #pragma cannot silence it. The test pins what the container does.
[HandlerLifetime(HandlerLifetime.Transient)]
public sealed class DisposableTransientHandler(CallLog log) : IQueryHandler<DisposeTransient, string>, IDisposable
{
    public ValueTask<string> HandleAsync(DisposeTransient query, CancellationToken ct) => new("transient");

    public void Dispose() => log.Add("disposed:transient");
}

/// <summary>A service the generator cannot see being registered as scoped; the test registers it, so only scope validation notices.</summary>
public sealed class StockLevels;

public sealed record WhoHandlesCaptive : IQuery<string>;

[HandlerLifetime(HandlerLifetime.Singleton)]
public sealed class CaptiveSingletonHandler(StockLevels stock) : IQueryHandler<WhoHandlesCaptive, string>
{
    public ValueTask<string> HandleAsync(WhoHandlesCaptive query, CancellationToken ct) => new(stock.ToString()!);
}

public sealed record LifetimeEvent(string Name) : IEvent;

[HandlerLifetime(HandlerLifetime.Singleton)]
public sealed class SingletonLifetimeProbe(CallLog log) : IEventHandler<LifetimeEvent>
{
    private readonly Guid _id = Guid.NewGuid();

    public ValueTask HandleAsync(LifetimeEvent evt, CancellationToken ct)
    {
        log.Add($"event-singleton:{_id}");
        return default;
    }
}

[HandlerLifetime(HandlerLifetime.Transient)]
public sealed class TransientLifetimeProbe(CallLog log) : IEventHandler<LifetimeEvent>
{
    private readonly Guid _id = Guid.NewGuid();

    public ValueTask HandleAsync(LifetimeEvent evt, CancellationToken ct)
    {
        log.Add($"event-transient:{_id}");
        return default;
    }
}
