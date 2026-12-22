namespace Sinew.Generators.Tests.Support;

/// <summary>Sources for the open-generic handler tests, kept apart from <see cref="Scenarios"/> so the two sets evolve independently.</summary>
internal static class OpenGenericScenarios
{
    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Sinew;

        """;

    private const string Entities = """
        public interface IEntity { Guid Id { get; } }

        public sealed record Product(Guid Id, string Name) : IEntity;

        public sealed record Customer(Guid Id) : IEntity;

        public sealed record Order(Guid Id) : IEntity;
        """;

    private const string CommandFamilyBody = """
        namespace Shop.Catalog;

        """ + Entities + """

        public sealed record Create<T>(T Entity) : ICommand<Guid> where T : IEntity;

        public sealed class CreateHandler<T> : ICommandHandler<Create<T>, Guid> where T : IEntity
        {
            public ValueTask<Guid> HandleAsync(Create<T> command, CancellationToken ct) => new(command.Entity.Id);
        }

        public static class Seed
        {
            public static Create<Product> NewProduct() => new(new Product(Guid.NewGuid(), "Kettle"));

            public static Create<Customer> NewCustomer() => new(new Customer(Guid.NewGuid()));
        }
        """;

    /// <summary>The MediatR shape: a generic request, a generic handler with a constraint, and the closed types written where they are used.</summary>
    public const string CommandFamily = Usings + CommandFamilyBody;

    /// <summary>The result is a type parameter, and the handler needs a constructor the closed type must offer.</summary>
    public const string QueryFamily = Usings + """
        namespace Shop.Catalog;

        public interface IEntity { Guid Id { get; } }

        public sealed class Product : IEntity
        {
            public Guid Id { get; set; }
        }

        public sealed class Customer : IEntity
        {
            public Customer(Guid id) => Id = id;

            public Guid Id { get; }
        }

        public sealed record GetById<T>(Guid Id) : IQuery<T>;

        public sealed class GetByIdHandler<T> : IQueryHandler<GetById<T>, T> where T : IEntity, new()
        {
            public ValueTask<T> HandleAsync(GetById<T> query, CancellationToken ct) => new(new T());
        }

        public static class Seed
        {
            public static GetById<Product> ProductQuery() => new(Guid.Empty);
        }
        """;

    /// <summary>A closed type the handler's constraint rejects: <c>Customer</c> has no parameterless constructor.</summary>
    public const string QueryClosedOverTypeThatFailsConstraint = QueryFamily + """


        public static class SeedCustomers
        {
            public static GetById<Customer> CustomerQuery() => new(Guid.Empty);
        }
        """;

    public const string NestedPattern = Usings + """
        namespace Shop.Catalog;

        """ + Entities + """

        public sealed record Wrapper<T>(T Value);

        public sealed record Store<T>(T Item) : ICommand<int>;

        public sealed class StoreWrapped<T> : ICommandHandler<Store<Wrapper<T>>, int> where T : IEntity
        {
            public ValueTask<int> HandleAsync(Store<Wrapper<T>> command, CancellationToken ct) => new(1);
        }

        public static class Seed
        {
            public static Store<Wrapper<Product>> Wrapped() => new(new Wrapper<Product>(new Product(Guid.Empty, "x")));
        }
        """;

    public const string TwoTypeParameters = Usings + """
        namespace Shop.Catalog;

        public sealed record Convert<TFrom, TTo>(TFrom Value) : IQuery<TTo>;

        public sealed class ConvertHandler<TFrom, TTo> : IQueryHandler<Convert<TFrom, TTo>, TTo> where TTo : new()
        {
            public ValueTask<TTo> HandleAsync(Convert<TFrom, TTo> query, CancellationToken ct) => new(new TTo());
        }

        public sealed class Money { }

        public static class Seed
        {
            public static Convert<string, Money> ToMoney() => new("1");

            public static Convert<int, Money> IntToMoney() => new(1);
        }
        """;

    public const string EventFamily = Usings + """
        namespace Shop.Catalog;

        """ + Entities + """

        public interface IAudited : IEvent { }

        public sealed record EntityCreated<T>(T Entity) : IEvent;

        public sealed record ProductRenamed(Guid Id) : IAudited;

        public sealed record OrderPlaced(Guid Id) : IEvent;

        public sealed class AnnounceCreated<T> : IEventHandler<EntityCreated<T>> where T : IEntity
        {
            public ValueTask HandleAsync(EntityCreated<T> evt, CancellationToken ct) => default;
        }

        public sealed class AuditEverything<T> : IEventHandler<T> where T : IAudited
        {
            public ValueTask HandleAsync(T evt, CancellationToken ct) => default;
        }

        public static class Seed
        {
            public static EntityCreated<Product> Created() => new(new Product(Guid.Empty, "x"));
        }
        """;

    /// <summary>The closed message already has a handler written for it; the open one would be a second.</summary>
    public const string OpenAndClosedHandlerForOneMessage = CommandFamily + """


        public sealed class CreateProductHandler : ICommandHandler<Create<Product>, Guid>
        {
            public ValueTask<Guid> HandleAsync(Create<Product> command, CancellationToken ct) => default;
        }
        """;

    public const string ClosedHandlerForGenericMessage = Usings + """
        namespace Shop.Catalog;

        """ + Entities + """

        public sealed record Create<T>(T Entity) : ICommand<Guid> where T : IEntity;

        public sealed class CreateProductHandler : ICommandHandler<Create<Product>, Guid>
        {
            public ValueTask<Guid> HandleAsync(Create<Product> command, CancellationToken ct) => default;
        }
        """;

    public const string OpenHandlerNeverClosed = Usings + """
        namespace Shop.Catalog;

        """ + Entities + """

        public sealed record Create<T>(T Entity) : ICommand<Guid> where T : IEntity;

        public sealed class CreateHandler<T> : ICommandHandler<Create<T>, Guid> where T : IEntity
        {
            public ValueTask<Guid> HandleAsync(Create<T> command, CancellationToken ct) => new(command.Entity.Id);
        }
        """;

    /// <summary>A generic message with no handler in any form: the same error a non-generic message gets.</summary>
    public const string ClosedMessageWithoutHandler = Usings + """
        namespace Shop.Catalog;

        """ + Entities + """

        public sealed record Create<T>(T Entity) : ICommand<Guid> where T : IEntity;

        public static class Seed
        {
            public static Create<Product> NewProduct() => new(new Product(Guid.NewGuid(), "Kettle"));
        }
        """;

    public const string BareTypeParameterCommand = Usings + """
        namespace Shop.Catalog;

        public sealed record Ping : ICommand<Guid>;

        public sealed class PingHandler : ICommandHandler<Ping, Guid>
        {
            public ValueTask<Guid> HandleAsync(Ping command, CancellationToken ct) => default;
        }

        public sealed class HandleAnything<T> : ICommandHandler<T, Guid> where T : ICommand<Guid>
        {
            public ValueTask<Guid> HandleAsync(T command, CancellationToken ct) => default;
        }
        """;

    public const string UninferableTypeParameter = Usings + """
        namespace Shop.Catalog;

        """ + Entities + """

        public sealed record Create<T>(T Entity) : ICommand<Guid> where T : IEntity;

        public sealed class CreateHandler<T, TAudit> : ICommandHandler<Create<T>, Guid> where T : IEntity
        {
            public ValueTask<Guid> HandleAsync(Create<T> command, CancellationToken ct) => default;
        }

        public static class Seed
        {
            public static Create<Product> NewProduct() => new(new Product(Guid.NewGuid(), "Kettle"));
        }
        """;

    // Two closed messages and two closed events whose route names are longer than a file name may be and differ only near the end.
    public const string LongClosedNames = Usings + """
        namespace Northwind.Catalog.ProductManagement.Contracts;

        public sealed record ProductVariantWithSupplierInformation(string Sku);

        public sealed record WarehouseReservationWithExpiryInformation(string Sku);

        public sealed record WarehouseReservationWithoutExpiryInformation(string Sku);

        public sealed record ReplaceEntityAndRecordAuditTrail<TBefore, TAfter>(TBefore Before, TAfter After) : ICommand<Guid>;

        public sealed class ReplaceHandler<TBefore, TAfter> : ICommandHandler<ReplaceEntityAndRecordAuditTrail<TBefore, TAfter>, Guid>
        {
            public ValueTask<Guid> HandleAsync(ReplaceEntityAndRecordAuditTrail<TBefore, TAfter> command, CancellationToken ct) => default;
        }

        public sealed record EntityReplacedWithAuditTrailRecorded<TBefore, TAfter>(TBefore Before, TAfter After) : IEvent;

        public sealed class ReplacedHandler<TBefore, TAfter> : IEventHandler<EntityReplacedWithAuditTrailRecorded<TBefore, TAfter>>
        {
            public ValueTask HandleAsync(EntityReplacedWithAuditTrailRecorded<TBefore, TAfter> evt, CancellationToken ct) => default;
        }

        public static class Seed
        {
            public static ReplaceEntityAndRecordAuditTrail<ProductVariantWithSupplierInformation, WarehouseReservationWithExpiryInformation> Command() => null!;

            public static ReplaceEntityAndRecordAuditTrail<ProductVariantWithSupplierInformation, WarehouseReservationWithoutExpiryInformation> OtherCommand() => null!;

            public static EntityReplacedWithAuditTrailRecorded<ProductVariantWithSupplierInformation, WarehouseReservationWithExpiryInformation> Event() => null!;

            public static EntityReplacedWithAuditTrailRecorded<ProductVariantWithSupplierInformation, WarehouseReservationWithoutExpiryInformation> OtherEvent() => null!;
        }
        """;

    // int? is a value type, but the compiler refuses it for a struct constraint.
    public const string StructConstraintOverANullableValueType = Usings + """
        namespace Shop.Catalog;

        public sealed record Adjust<T>(T Value) : ICommand<Guid>;

        public sealed class AdjustHandler<T> : ICommandHandler<Adjust<T>, Guid> where T : struct
        {
            public ValueTask<Guid> HandleAsync(Adjust<T> command, CancellationToken ct) => default;
        }

        public static class Seed
        {
            public static Adjust<int?> Unknown() => new(null);

            public static Adjust<int> Known() => new(1);
        }
        """;

    public const string UnmanagedConstraint = Usings + """
        namespace Shop.Catalog;

        public sealed record Create<T>(T Value) : ICommand<Guid> where T : unmanaged;

        public sealed class CreateHandler<T> : ICommandHandler<Create<T>, Guid> where T : unmanaged
        {
            public ValueTask<Guid> HandleAsync(Create<T> command, CancellationToken ct) => default;
        }

        public static class Seed
        {
            public static Create<int> Number() => new(1);
        }
        """;

    public const string GenericValidatorForGenericMessage = CommandFamily + """


        public sealed class CheckCreate<T> : IValidator<Create<T>> where T : IEntity
        {
            public ValueTask<ValidationResult> ValidateAsync(Create<T> message, CancellationToken ct) => new(ValidationResult.Valid);
        }
        """;

    public const string ClosedOverPrivateNestedType = Usings + """
        namespace Shop.Catalog;

        public sealed record Create<T>(T Entity) : ICommand<Guid>;

        public sealed class CreateHandler<T> : ICommandHandler<Create<T>, Guid>
        {
            public ValueTask<Guid> HandleAsync(Create<T> command, CancellationToken ct) => default;
        }

        public sealed class Seeder
        {
            private sealed class Hidden { }

            private static Create<Hidden> Make() => new(new Hidden());
        }
        """;

    /// <summary>The same closed type spelled with and without a nullable annotation is one type and gets one route.</summary>
    public const string AnnotationVariants = Usings + """
        namespace Shop.Catalog;

        public sealed record Echo<T>(T Value) : ICommand<string>;

        public sealed class EchoHandler<T> : ICommandHandler<Echo<T>, string>
        {
            public ValueTask<string> HandleAsync(Echo<T> command, CancellationToken ct) => new("echo");
        }

        public static class Seed
        {
            public static Echo<string> Plain() => new("a");

            public static Echo<string?> Annotated() => new(null);
        }
        """;

    public const string BehaviorsOnGenericMessages = Usings + """
        [assembly: ApplyBehavior(typeof(Shop.Catalog.Audit<,>))]

        """ + CommandFamilyBody + """


        public sealed class Audit<TMessage, TResult> : IBehavior<TMessage, TResult> where TMessage : IMessage
        {
            public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
        }
        """;

    public const string ProtectedGenericMessage = Usings + """
        namespace Shop.Catalog;

        [Access(Policy = "Catalog.Write", Callers = CallerKinds.User)]
        public sealed record Rename<T>(T Entity, string Name) : ICommand;

        public sealed class RenameHandler<T> : ICommandHandler<Rename<T>>
        {
            public ValueTask HandleAsync(Rename<T> command, CancellationToken ct) => default;
        }

        public sealed record Product(string Sku);

        public static class Seed
        {
            public static Rename<Product> MakeRename() => new(new Product("a"), "b");
        }
        """;

    public const string SingletonOpenHandler = Usings + """
        namespace Shop.Catalog;

        public sealed record Echo<T>(T Value) : ICommand<string>;

        [HandlerLifetime(HandlerLifetime.Singleton)]
        public sealed class EchoHandler<T> : ICommandHandler<Echo<T>, string>
        {
            public ValueTask<string> HandleAsync(Echo<T> command, CancellationToken ct) => new("echo");
        }

        public static class Seed
        {
            public static Echo<int> Number() => new(1);
        }
        """;

    /// <summary>The generic message lives in another assembly; only the handler and the use are here.</summary>
    public const string ReferencedMessageDefinition = Usings + """
        namespace Shop.Contracts;

        public interface IEntity { Guid Id { get; } }

        public sealed record Create<T>(T Entity) : ICommand<Guid> where T : IEntity;
        """;

    public const string HandlerForReferencedMessage = Usings + """
        using Shop.Contracts;

        namespace Shop.Catalog;

        public sealed record Product(Guid Id) : IEntity;

        public sealed class CreateHandler<T> : ICommandHandler<Create<T>, Guid> where T : IEntity
        {
            public ValueTask<Guid> HandleAsync(Create<T> command, CancellationToken ct) => new(command.Entity.Id);
        }

        public static class Seed
        {
            public static Create<Product> NewProduct() => new(new Product(Guid.NewGuid()));
        }
        """;

    /// <summary>A fragment that writes <c>Create&lt;Product&gt;</c> in a different syntactic position each time.</summary>
    public static string WhereTheClosedTypeIsWritten(string member) => Usings + $$"""
        namespace Shop.Catalog;

        {{Entities}}

        public sealed record Create<T>(T Entity) : ICommand<Guid> where T : IEntity;

        public sealed class CreateHandler<T> : ICommandHandler<Create<T>, Guid> where T : IEntity
        {
            public ValueTask<Guid> HandleAsync(Create<T> command, CancellationToken ct) => new(command.Entity.Id);
        }

        public sealed class Uses
        {
            {{member}}
        }
        """;

    public const string ClosedTypeOnlyInferred = Usings + """
        namespace Shop.Catalog;

        """ + Entities + """

        public sealed record Create<T>(T Entity) : ICommand<Guid> where T : IEntity;

        public sealed class CreateHandler<T> : ICommandHandler<Create<T>, Guid> where T : IEntity
        {
            public ValueTask<Guid> HandleAsync(Create<T> command, CancellationToken ct) => new(command.Entity.Id);
        }

        public static class Create
        {
            public static Create<T> Of<T>(T entity) where T : IEntity => new(entity);
        }

        public static class Seed
        {
            public static object Make() => Create.Of(new Product(Guid.NewGuid(), "Kettle"));
        }
        """;
}
