using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Tests.Shop;

// Generic handlers closed by the generator over the closed message types written in this project: the closed types are the
// return types of Entities below, and one more in a test.

public interface ICatalogEntity
{
    string Sku { get; }
}

public sealed record Gadget(string Sku) : ICatalogEntity;

public sealed record Gizmo(string Sku) : ICatalogEntity;

public sealed record Register<T>(T Entity) : ICommand<string>
    where T : ICatalogEntity;

public sealed class RegisterHandler<T>(CallLog log) : ICommandHandler<Register<T>, string>
    where T : ICatalogEntity
{
    public ValueTask<string> HandleAsync(Register<T> command, CancellationToken ct)
    {
        log.Add($"register:{typeof(T).Name}:{command.Entity.Sku}");
        return new($"{typeof(T).Name}/{command.Entity.Sku}");
    }
}

public sealed record Lookup<T>(string Sku) : IQuery<T?>
    where T : class, ICatalogEntity;

public sealed class LookupHandler<T> : IQueryHandler<Lookup<T>, T?>
    where T : class, ICatalogEntity
{
    public ValueTask<T?> HandleAsync(Lookup<T> query, CancellationToken ct) => new(default(T));
}

public sealed record Retire<T>(string Sku) : ICommand
    where T : ICatalogEntity;

[HandlerLifetime(HandlerLifetime.Singleton)]
public sealed class RetireHandler<T>(CallLog log) : ICommandHandler<Retire<T>>
    where T : ICatalogEntity
{
    public ValueTask HandleAsync(Retire<T> command, CancellationToken ct)
    {
        log.Add($"retire:{typeof(T).Name}:{command.Sku}");
        return default;
    }
}

public sealed record Registered<T>(T Entity) : IEvent
    where T : ICatalogEntity;

public sealed class IndexRegistered<T>(CallLog log) : IEventHandler<Registered<T>>
    where T : ICatalogEntity
{
    public ValueTask HandleAsync(Registered<T> evt, CancellationToken ct)
    {
        log.Add($"index:{typeof(T).Name}");
        return default;
    }
}

/// <summary>Marks the events a handler written for a bare type parameter should receive; without it that handler would attach to every event of the module.</summary>
public interface IGenericallyAudited : IEvent;

public sealed record GadgetRetired(string Sku) : IGenericallyAudited;

public sealed class AuditEveryMarkedEvent<T>(CallLog log) : IEventHandler<T>
    where T : IGenericallyAudited
{
    public ValueTask HandleAsync(T evt, CancellationToken ct)
    {
        log.Add($"audit:{typeof(T).Name}");
        return default;
    }
}

public static class Entities
{
    public static Register<Gadget> RegisterGadget(string sku) => new(new Gadget(sku));

    public static Register<Gizmo> RegisterGizmo(string sku) => new(new Gizmo(sku));

    public static Lookup<Gadget> FindGadget(string sku) => new(sku);

    public static Retire<Gadget> RetireGadget(string sku) => new(sku);

    public static Registered<Gadget> GadgetRegistered(string sku) => new(new Gadget(sku));

    /// <summary>The closed type is inferred from the argument, so it is never written out at a call site.</summary>
    public static Register<T> Infer<T>(T entity)
        where T : ICatalogEntity =>
        new(entity);
}
