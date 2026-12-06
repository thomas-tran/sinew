using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Sinew;

namespace DocSamples.GenericHandlers;

public interface ICatalogEntity
{
    string Sku { get; }
}

public sealed record Lamp(string Sku) : ICatalogEntity;

public sealed record Kettle(string Sku) : ICatalogEntity;

/// <summary>Holds what has been registered. Thread-safe: one instance is shared by every dispatch.</summary>
public sealed class EntityStore
{
    private readonly Dictionary<string, ICatalogEntity> _entities = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public void Add(ICatalogEntity entity)
    {
        lock (_gate)
        {
            _entities[entity.Sku] = entity;
        }
    }

    public ICatalogEntity? Find(string sku)
    {
        lock (_gate)
        {
            return _entities.GetValueOrDefault(sku);
        }
    }
}

// #region generic-command
public sealed record Register<T>(T Entity) : ICommand<string>
    where T : ICatalogEntity;

public sealed class RegisterHandler<T>(EntityStore store) : ICommandHandler<Register<T>, string>
    where T : ICatalogEntity
{
    public ValueTask<string> HandleAsync(Register<T> command, CancellationToken ct)
    {
        store.Add(command.Entity);
        return new($"{typeof(T).Name}:{command.Entity.Sku}");
    }
}
// #endregion generic-command

// #region generic-query
/// <summary>The result type is the type parameter, so the handler is closed from the message alone.</summary>
public sealed record Load<T>(string Sku) : IQuery<T?>
    where T : class, ICatalogEntity;

public sealed class LoadHandler<T>(EntityStore store) : IQueryHandler<Load<T>, T?>
    where T : class, ICatalogEntity
{
    public ValueTask<T?> HandleAsync(Load<T> query, CancellationToken ct) => new(store.Find(query.Sku) as T);
}
// #endregion generic-query

// #region generic-event
public sealed record Registered<T>(T Entity) : IEvent
    where T : ICatalogEntity;

public sealed class IndexRegistered<T>(EntityStore store) : IEventHandler<Registered<T>>
    where T : ICatalogEntity
{
    public ValueTask HandleAsync(Registered<T> evt, CancellationToken ct)
    {
        store.Add(evt.Entity);
        return default;
    }
}
// #endregion generic-event

// #region generic-bare-event
/// <summary>The events this audit handler is written for. Without the constraint it would attach to every event of the project.</summary>
public interface IAuditedEvent : IEvent;

public sealed record LampDiscontinued(string Sku) : IAuditedEvent;

public sealed class AuditLog
{
    private readonly List<string> _entries = [];
    private readonly object _gate = new();

    public IReadOnlyList<string> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    public void Add(string entry)
    {
        lock (_gate)
        {
            _entries.Add(entry);
        }
    }
}

public sealed class AuditEvent<T>(AuditLog log) : IEventHandler<T>
    where T : IAuditedEvent
{
    public ValueTask HandleAsync(T evt, CancellationToken ct)
    {
        log.Add(typeof(T).Name);
        return default;
    }
}
// #endregion generic-bare-event

// #region closed-types
/// <summary>
/// The closed types Register&lt;Lamp&gt;, Register&lt;Kettle&gt;, Load&lt;Lamp&gt; and Registered&lt;Lamp&gt; are written here. The
/// generator finds a closed type by its name in the source of the project and writes a route and a registration for it.
/// </summary>
public static class Entities
{
    public static Register<Lamp> RegisterLamp(string sku) => new(new Lamp(sku));

    public static Register<Kettle> RegisterKettle(string sku) => new(new Kettle(sku));

    public static Load<Lamp> LoadLamp(string sku) => new(sku);

    public static Registered<Lamp> LampRegistered(string sku) => new(new Lamp(sku));
}
// #endregion closed-types
