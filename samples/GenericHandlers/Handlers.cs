using System;
using System.Threading;
using System.Threading.Tasks;
using Sinew;

namespace GenericHandlers;

public interface IEntity
{
    string Name { get; }
}

public sealed record Product(string Name) : IEntity;

public sealed record Customer(string Name) : IEntity;

/// <summary>One request type for every entity, the way a MediatR code base writes it.</summary>
public sealed record Create<T>(T Entity) : ICommand<Guid>
    where T : IEntity;

/// <summary>One handler class for all of them. The generator closes it over each closed Create type written in this project.</summary>
public sealed class CreateHandler<T> : ICommandHandler<Create<T>, Guid>
    where T : IEntity
{
    public ValueTask<Guid> HandleAsync(Create<T> command, CancellationToken ct)
    {
        Console.WriteLine($"Created {typeof(T).Name} '{command.Entity.Name}'.");
        return new(Guid.NewGuid());
    }
}

public sealed record Tally<T> : ICommand<int>
    where T : IEntity;

/// <summary>A singleton: one instance serves every dispatch, so its state must be thread-safe.</summary>
[HandlerLifetime(HandlerLifetime.Singleton)]
public sealed class TallyHandler<T> : ICommandHandler<Tally<T>, int>
    where T : IEntity
{
    private int _count;

    public ValueTask<int> HandleAsync(Tally<T> command, CancellationToken ct) => new(Interlocked.Increment(ref _count));
}

/// <summary>
/// Where the closed message types are written. The generator finds a closed type by its name in source, so a type that is
/// only ever built through type inference would get no route.
/// </summary>
public static class Messages
{
    public static Create<Product> NewProduct(string name) => new(new Product(name));

    public static Create<Customer> NewCustomer(string name) => new(new Customer(name));

    public static Tally<Product> ProductTally() => new();
}
