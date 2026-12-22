namespace Sinew.Generators.Tests.Support;

/// <summary>Source snippets in the e-commerce domain used across the generator tests.</summary>
internal static class Scenarios
{
    private const string Usings = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Sinew;

        """;

    public const string PlaceOrder = Usings + """
        namespace Shop.Orders;

        public sealed record OrderReceipt(Guid OrderId);

        [Access(Policy = "Orders.Place", Callers = CallerKinds.User | CallerKinds.Service)]
        public sealed record PlaceOrder(Guid CartId, string City) : ICommand<OrderReceipt>;

        public sealed class PlaceOrderHandler : ICommandHandler<PlaceOrder, OrderReceipt>
        {
            public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct) => new(new OrderReceipt(command.CartId));
        }

        public sealed class PlaceOrderValidator : IValidator<PlaceOrder>
        {
            public ValueTask<ValidationResult> ValidateAsync(PlaceOrder message, CancellationToken ct) => new(ValidationResult.Valid);
        }
        """;

    public const string PrivateValidator = Usings + """
        namespace Shop.Orders;

        public sealed record GetSecret(string Id) : IQuery<string>;

        public sealed class GetSecretHandler : IQueryHandler<GetSecret, string>
        {
            public ValueTask<string> HandleAsync(GetSecret query, CancellationToken ct) => new("secret");
        }

        public static class Guards
        {
            private sealed class DenyAll : IResourceAuthorizer<GetSecret>
            {
                public ValueTask<AuthorizationOutcome> AuthorizeAsync(GetSecret message, ICallerContext caller, CancellationToken ct) => new(AuthorizationOutcome.Deny);
            }
        }
        """;

    public const string PartialPrivateValidator = Usings + """
        namespace Shop.Orders;

        public sealed record GetSecret(string Id) : IQuery<string>;

        public sealed class GetSecretHandler : IQueryHandler<GetSecret, string>
        {
            public ValueTask<string> HandleAsync(GetSecret query, CancellationToken ct) => new("secret");
        }

        public static partial class Guards
        {
            private sealed partial class DenyAll : IResourceAuthorizer<GetSecret>
            {
                public ValueTask<AuthorizationOutcome> AuthorizeAsync(GetSecret message, ICallerContext caller, CancellationToken ct) => new(AuthorizationOutcome.Deny);
            }

            private sealed partial class DenyAll : IDisposable
            {
                public void Dispose()
                {
                }
            }
        }
        """;

    public const string GenericValidator = Usings + """
        namespace Shop.Orders;

        public sealed record GetSecret(string Id) : IQuery<string>;

        public sealed class GetSecretHandler : IQueryHandler<GetSecret, string>
        {
            public ValueTask<string> HandleAsync(GetSecret query, CancellationToken ct) => new("secret");
        }

        public sealed class Check<T> : IValidator<GetSecret>
        {
            public ValueTask<ValidationResult> ValidateAsync(GetSecret message, CancellationToken ct) => new(ValidationResult.Valid);
        }
        """;

    // N.A_B and N_A.B would both become N_A_B if the generator replaced every non-letter with an underscore.
    public const string NamesThatLookAlike = Usings + """
        namespace N.A_B
        {
            public sealed record Ping : IQuery<string>;

            public sealed class PingHandler : IQueryHandler<Ping, string>
            {
                public ValueTask<string> HandleAsync(Ping query, CancellationToken ct) => new("a");
            }
        }

        namespace N_A.B
        {
            public sealed record Ping : IQuery<string>;

            public sealed class PingHandler : IQueryHandler<Ping, string>
            {
                public ValueTask<string> HandleAsync(Ping query, CancellationToken ct) => new("b");
            }
        }
        """;

    // A_.B and A._B both became A___B when "." was "_" and a literal "_" was "__".
    public const string NamesWithUnderscoresNextToTheSeparator = Usings + """
        namespace A_
        {
            public sealed record B : IQuery<string>;

            public sealed class BHandler : IQueryHandler<B, string>
            {
                public ValueTask<string> HandleAsync(B query, CancellationToken ct) => new("a");
            }
        }

        namespace A
        {
            public sealed record _B : IQuery<string>;

            public sealed class _BHandler : IQueryHandler<_B, string>
            {
                public ValueTask<string> HandleAsync(_B query, CancellationToken ct) => new("b");
            }
        }
        """;

    // A negative constant such as ~CallerKinds.Agent is emitted as a cast, and "(T)-33" parses as a subtraction.
    public const string CallersAsComplement = Usings + """
        namespace Shop.Orders;

        [Access(Callers = ~CallerKinds.Agent)]
        public sealed record GetCatalog : IQuery<string>;

        public sealed class GetCatalogHandler : IQueryHandler<GetCatalog, string>
        {
            public ValueTask<string> HandleAsync(GetCatalog query, CancellationToken ct) => new("catalog");
        }

        [Access(Callers = ~CallerKinds.Agent)]
        public sealed record CatalogChanged : IEvent;

        public sealed class CatalogChangedHandler : IEventHandler<CatalogChanged>
        {
            public ValueTask HandleAsync(CatalogChanged evt, CancellationToken ct) => default;
        }
        """;

    public const string SharedInterfaceValidator = Usings + """
        namespace Shop.Orders;

        public interface ICustomerOwned : IMessage
        {
            string CustomerId { get; }
        }

        public sealed record GetNote(string CustomerId) : IQuery<string>, ICustomerOwned;

        public sealed class GetNoteHandler : IQueryHandler<GetNote, string>
        {
            public ValueTask<string> HandleAsync(GetNote query, CancellationToken ct) => new("note");
        }

        public sealed class RejectBlankCustomer : IValidator<ICustomerOwned>
        {
            public ValueTask<ValidationResult> ValidateAsync(ICustomerOwned message, CancellationToken ct) => new(ValidationResult.Valid);
        }
        """;

    public const string OrderPlacedEvent = Usings + """
        namespace Shop.Orders;

        public sealed record OrderPlaced(Guid OrderId) : IEvent;

        public sealed class ReserveStock : IEventHandler<OrderPlaced>
        {
            public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct) => default;
        }

        public sealed class SendConfirmation : IEventHandler<OrderPlaced>
        {
            public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct) => default;
        }
        """;

    public const string ExplicitImplementations = Usings + """
        namespace Shop.Orders;

        [Use(typeof(QuietTiming<,>))]
        public sealed record GetOrderState(string OrderId) : IQuery<string>;

        public sealed class QuietTiming<TMessage, TResult> : IBehavior<TMessage, TResult> where TMessage : IMessage
        {
            ValueTask<TResult> IBehavior<TMessage, TResult>.HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
        }

        public sealed class GetOrderStateHandler : IQueryHandler<GetOrderState, string>
        {
            ValueTask<string> IQueryHandler<GetOrderState, string>.HandleAsync(GetOrderState query, CancellationToken ct) => new("packed");
        }

        public sealed class GetOrderStateValidator : IValidator<GetOrderState>
        {
            ValueTask<ValidationResult> IValidator<GetOrderState>.ValidateAsync(GetOrderState message, CancellationToken ct) => new(ValidationResult.Valid);
        }

        public sealed class GetOrderStateGuard : IBeforeHandler<GetOrderState>
        {
            ValueTask<HookResult> IBeforeHandler<GetOrderState>.BeforeAsync(GetOrderState message, CancellationToken ct) => new(HookResult.Continue);
        }

        public sealed class GetOrderStateAudit : IAfterHandler<GetOrderState, string>
        {
            ValueTask IAfterHandler<GetOrderState, string>.AfterAsync(GetOrderState message, string result, CancellationToken ct) => default;
        }

        public sealed class GetOrderStateCleanup : IFinallyHandler<GetOrderState>
        {
            ValueTask IFinallyHandler<GetOrderState>.FinallyAsync(GetOrderState message, Exception? exception, CancellationToken ct) => default;
        }

        public sealed class GetOrderStateOwner : IResourceAuthorizer<GetOrderState>
        {
            ValueTask<AuthorizationOutcome> IResourceAuthorizer<GetOrderState>.AuthorizeAsync(GetOrderState message, ICallerContext caller, CancellationToken ct) => new(AuthorizationOutcome.Allow);
        }

        public sealed record StatusChanged(string OrderId) : IEvent;

        public sealed class StatusChangedHandler : IEventHandler<StatusChanged>
        {
            ValueTask IEventHandler<StatusChanged>.HandleAsync(StatusChanged evt, CancellationToken ct) => default;
        }
        """;

    // The compiler treats these result types as the same type; the generator has to as well.
    public const string ResultTypesThatDifferOnlyInAnnotations = Usings + """
        #nullable enable
        namespace Shop.Orders;

        public sealed record FindNote(string OrderId) : IQuery<string?>;

        public sealed class FindNoteHandler : IQueryHandler<FindNote, string>
        {
            public ValueTask<string> HandleAsync(FindNote query, CancellationToken ct) => new("gift wrap");
        }

        public sealed record ReserveStock(string Sku) : ICommand<(Guid ReservationId, int Quantity)>;

        public sealed class ReserveStockHandler : ICommandHandler<ReserveStock, (Guid Id, int Count)>
        {
            public ValueTask<(Guid Id, int Count)> HandleAsync(ReserveStock command, CancellationToken ct) => new((Guid.NewGuid(), 1));
        }
        """;

    public const string ProtectedEvent = Usings + """
        namespace Shop.Orders;

        [Access(Policy = "Refunds.Publish", Callers = CallerKinds.Service)]
        public sealed record RefundIssued(Guid OrderId) : IEvent;

        public sealed class NotifyCustomer : IEventHandler<RefundIssued>
        {
            public ValueTask HandleAsync(RefundIssued evt, CancellationToken ct) => default;
        }
        """;

    public const string PolymorphicEventHandler = Usings + """
        namespace Shop.Orders;

        public interface IOrderEvent : IEvent { Guid OrderId { get; } }

        public sealed record OrderCancelled(Guid OrderId) : IOrderEvent;

        public sealed record OrderShipped(Guid OrderId) : IOrderEvent;

        public sealed class AuditOrderEvents : IEventHandler<IOrderEvent>
        {
            public ValueTask HandleAsync(IOrderEvent evt, CancellationToken ct) => default;
        }
        """;

    public const string BehaviorsAndHooks = Usings + """
        [assembly: ApplyBehavior(typeof(Shop.Orders.Audit<,>), Order = 10, Namespace = "Shop.Orders")]

        namespace Shop.Orders;

        [Use(typeof(Timing<,>), Order = 1)]
        public sealed record GetProduct(string Sku) : IQuery<string>;

        public sealed class GetProductHandler : IQueryHandler<GetProduct, string>
        {
            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
        }

        public sealed record ShipOrder(string OrderId) : ICommand<string>;

        public sealed class ShipOrderHandler : ICommandHandler<ShipOrder, string>
        {
            public ValueTask<string> HandleAsync(ShipOrder command, CancellationToken ct) => new(command.OrderId);
        }

        public sealed class ShipOrderGuard : IBeforeHandler<ShipOrder>
        {
            public ValueTask<HookResult> BeforeAsync(ShipOrder message, CancellationToken ct) => new(HookResult.Continue);
        }

        public sealed class Timing<TMessage, TResult> : IBehavior<TMessage, TResult> where TMessage : IMessage
        {
            public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
        }

        public sealed class Audit<TMessage, TResult> : IBehavior<TMessage, TResult> where TMessage : ICommand<TResult>
        {
            public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
        }
        """;

    public const string FullRoute = Usings + """
        namespace Shop.Orders;

        [Access(Callers = CallerKinds.All)]
        public sealed record GetOrderStatus(Guid OrderId) : IQuery<string>;

        public sealed class GetOrderStatusHandler : IQueryHandler<GetOrderStatus, string>
        {
            public ValueTask<string> HandleAsync(GetOrderStatus query, CancellationToken ct) => new("packed");
        }

        public sealed class OwnOrdersOnly : IResourceAuthorizer<GetOrderStatus>
        {
            public ValueTask<AuthorizationOutcome> AuthorizeAsync(GetOrderStatus message, ICallerContext caller, CancellationToken ct) => new(AuthorizationOutcome.Allow);
        }

        public sealed class RecordView : IAfterHandler<GetOrderStatus, string>
        {
            public ValueTask AfterAsync(GetOrderStatus message, string result, CancellationToken ct) => default;
        }

        public sealed class ReleaseLock : IFinallyHandler<GetOrderStatus>
        {
            public ValueTask FinallyAsync(GetOrderStatus message, Exception? exception, CancellationToken ct) => default;
        }
        """;

    public const string InvalidAssemblyBehavior = Usings + """
        [assembly: ApplyBehavior(typeof(string))]

        namespace Shop.Orders;

        public sealed record PlaceOrder(string Sku) : ICommand;

        public sealed class PlaceOrderHandler : ICommandHandler<PlaceOrder>
        {
            public ValueTask HandleAsync(PlaceOrder command, CancellationToken ct) => default;
        }

        public sealed record CancelOrder(string Sku) : ICommand;

        public sealed class CancelOrderHandler : ICommandHandler<CancelOrder>
        {
            public ValueTask HandleAsync(CancelOrder command, CancellationToken ct) => default;
        }
        """;

    public const string CommandWithoutHandler = Usings + """
        namespace Shop.Orders;

        public sealed record OrderReceipt(Guid OrderId);

        public sealed record PlaceOrder(Guid CartId) : ICommand<OrderReceipt>;
        """;

    public const string CommandWithTwoHandlers = Usings + """
        namespace Shop.Orders;

        public sealed record CancelOrder(Guid OrderId) : ICommand;

        public sealed class CancelOrderHandler : ICommandHandler<CancelOrder>
        {
            public ValueTask HandleAsync(CancelOrder command, CancellationToken ct) => default;
        }

        public sealed class CancelOrderLegacyHandler : ICommandHandler<CancelOrder>
        {
            public ValueTask HandleAsync(CancelOrder command, CancellationToken ct) => default;
        }
        """;

    public const string UseWithClosedType = Usings + """
        namespace Shop.Orders;

        [Use(typeof(string))]
        public sealed record GetProduct(string Sku) : IQuery<string>;

        public sealed class GetProductHandler : IQueryHandler<GetProduct, string>
        {
            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
        }
        """;

    public const string UseWithUnsatisfiedConstraint = Usings + """
        namespace Shop.Orders;

        public interface IAuditable : IMessage { }

        [Use(typeof(Audit<,>))]
        public sealed record GetProduct(string Sku) : IQuery<string>;

        public sealed class GetProductHandler : IQueryHandler<GetProduct, string>
        {
            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
        }

        public sealed class Audit<TMessage, TResult> : IBehavior<TMessage, TResult> where TMessage : IAuditable
        {
            public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
        }
        """;

    public const string UseWithUnsatisfiedResultConstraint = Usings + """
        namespace Shop.Orders;

        public interface IAuditableResult { }

        [Use(typeof(AuditResult<,>))]
        public sealed record GetProduct(string Sku) : IQuery<string>;

        public sealed class GetProductHandler : IQueryHandler<GetProduct, string>
        {
            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
        }

        public sealed class AuditResult<TMessage, TResult> : IBehavior<TMessage, TResult>
            where TMessage : IMessage
            where TResult : IAuditableResult
        {
            public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
        }
        """;

    public const string ApplyBehaviorWithResultConstraint = Usings + """
        [assembly: ApplyBehavior(typeof(Shop.Orders.AuditResult<,>))]

        namespace Shop.Orders;

        public interface IAuditableResult { }

        public sealed record Receipt(string Id) : IAuditableResult;

        public sealed record GetProduct(string Sku) : IQuery<string>;

        public sealed class GetProductHandler : IQueryHandler<GetProduct, string>
        {
            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
        }

        public sealed record GetReceipt(string Id) : IQuery<Receipt>;

        public sealed class GetReceiptHandler : IQueryHandler<GetReceipt, Receipt>
        {
            public ValueTask<Receipt> HandleAsync(GetReceipt query, CancellationToken ct) => new(new Receipt(query.Id));
        }

        public sealed class AuditResult<TMessage, TResult> : IBehavior<TMessage, TResult>
            where TMessage : IMessage
            where TResult : IAuditableResult
        {
            public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
        }
        """;

    /// <summary>
    /// Events in <c>Shop.Events</c> and an event with a query in <c>Shop.Mixed</c>, under an assembly-wide behavior whose attribute has <paramref name="arguments"/> and whose <c>TMessage</c> has <paramref name="constraint"/>.
    /// </summary>
    public static string AssemblyBehaviorOverEventsAndQueries(string arguments, string constraint = "IMessage") => Usings + $$"""
        [assembly: ApplyBehavior(typeof(Shop.Audit<,>){{arguments}})]

        namespace Shop
        {
            public interface IAudited : IMessage { }

            public sealed class Audit<TMessage, TResult> : IBehavior<TMessage, TResult> where TMessage : {{constraint}}
            {
                public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
            }
        }

        namespace Shop.Events
        {
            public sealed record OrderPlaced(Guid OrderId) : IEvent;

            public sealed class SendReceipt : IEventHandler<OrderPlaced>
            {
                public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct) => default;
            }
        }

        namespace Shop.Events.Unhandled
        {
            public sealed record StockLow(string Sku) : IEvent;
        }

        namespace Shop.Mixed
        {
            public sealed record ProductAdded(string Sku) : IEvent, IAudited;

            public sealed record GetProduct(string Sku) : IQuery<string>;

            public sealed class GetProductHandler : IQueryHandler<GetProduct, string>
            {
                public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
            }
        }
        """;

    /// <summary>An event and a query in one namespace, for a project that handles both.</summary>
    public const string MixedContractsAssembly = Usings + """
        namespace Shop.Contracts;

        public sealed record OrderPlaced(Guid OrderId) : IEvent;

        public sealed record GetOrderStatus(Guid OrderId) : IQuery<string>;
        """;

    public const string AssemblyBehaviorOverAReferencedEventAndQuery = AssemblyBehaviorOverAReferencedEvent + """


        public sealed class GetOrderStatusHandler : IQueryHandler<Shop.Contracts.GetOrderStatus, string>
        {
            public ValueTask<string> HandleAsync(Shop.Contracts.GetOrderStatus query, CancellationToken ct) => new("packed");
        }
        """;

    /// <summary>A handler here for an event of <see cref="ContractsAssembly"/>, under an assembly-wide behavior over the namespace of that event.</summary>
    public const string AssemblyBehaviorOverAReferencedEvent = Usings + """
        [assembly: ApplyBehavior(typeof(Shop.Handlers.Audit<,>), Namespace = "Shop.Contracts")]

        namespace Shop.Handlers;

        public sealed class AuditTrail : IEventHandler<Shop.Contracts.OrderPlaced>
        {
            public ValueTask HandleAsync(Shop.Contracts.OrderPlaced evt, CancellationToken ct) => default;
        }

        public sealed class Audit<TMessage, TResult> : IBehavior<TMessage, TResult> where TMessage : IMessage
        {
            public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
        }
        """;

    /// <summary>A query that returns <paramref name="result"/> under an assembly-wide behavior with <paramref name="constraint"/> on <c>TResult</c>.</summary>
    public static string AssemblyBehaviorConstrainedOnTheResult(string constraint, string result) => Usings + $$"""
        [assembly: ApplyBehavior(typeof(Shop.Orders.Constrained<,>))]

        namespace Shop.Orders;

        public interface IAuditableResult { }

        public record Receipt(string Id) : IAuditableResult;

        public record GiftReceipt(string Id) : Receipt(Id);

        public sealed record Invoice { public required string Number { get; init; } }

        public record struct Parcel { public required string Number { get; init; } }

        public sealed record Draft
        {
            [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
            public Draft() => Number = "new";

            public required string Number { get; init; }
        }

        public readonly record struct Quantity(int Value);

        public readonly record struct Label(string Text);

        public sealed record GetResult(string Id) : IQuery<{{result}}>;

        public sealed class GetResultHandler : IQueryHandler<GetResult, {{result}}>
        {
            public ValueTask<{{result}}> HandleAsync(GetResult query, CancellationToken ct) => throw new NotSupportedException();
        }

        public sealed class Constrained<TMessage, TResult> : IBehavior<TMessage, TResult>
            where TMessage : IMessage
            where TResult : {{constraint}}
        {
            public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
        }
        """;

    /// <summary>A command without a result, whose route returns <see cref="Unit"/>, under an assembly-wide behavior that needs an auditable result.</summary>
    public const string ResultConstraintOverACommandWithoutResult = Usings + """
        [assembly: ApplyBehavior(typeof(Shop.Orders.AuditResult<,>))]

        namespace Shop.Orders;

        public interface IAuditableResult { }

        public sealed record CancelOrder(Guid OrderId) : ICommand;

        public sealed class CancelOrderHandler : ICommandHandler<CancelOrder>
        {
            public ValueTask HandleAsync(CancelOrder command, CancellationToken ct) => default;
        }

        public sealed class AuditResult<TMessage, TResult> : IBehavior<TMessage, TResult>
            where TMessage : IMessage
            where TResult : IAuditableResult
        {
            public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
        }
        """;

    public const string UseWithSwappedContractArguments = Usings + """
        namespace Shop.Orders;

        [Use(typeof(Swapped<,>))]
        public sealed record GetProduct(string Sku) : IQuery<string>;

        public sealed class GetProductHandler : IQueryHandler<GetProduct, string>
        {
            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
        }

        public sealed class Swapped<TResult, TMessage> : IBehavior<TMessage, TResult> where TMessage : IMessage
        {
            public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
        }
        """;

    public const string UseWithNewConstraint = Usings + """
        namespace Shop.Orders;

        [Use(typeof(Blank<,>))]
        public sealed record GetProduct(string Sku) : IQuery<string>;

        public sealed class GetProductHandler : IQueryHandler<GetProduct, string>
        {
            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
        }

        public sealed class Blank<TMessage, TResult> : IBehavior<TMessage, TResult> where TMessage : IMessage, new()
        {
            public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
        }
        """;

    // new() on a message with a public parameterless constructor and a required member, which the compiler refuses.
    public const string UseWithNewConstraintOnAMessageWithRequiredMembers = Usings + """
        namespace Shop.Orders;

        [Use(typeof(Blank<,>))]
        public sealed record GetProduct : IQuery<string>
        {
            public required string Sku { get; init; }
        }

        public sealed class GetProductHandler : IQueryHandler<GetProduct, string>
        {
            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
        }

        public sealed class Blank<TMessage, TResult> : IBehavior<TMessage, TResult> where TMessage : IMessage, new()
        {
            public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
        }
        """;

    // Satisfies new() on both type parameters: a message with a public parameterless constructor, a struct result.
    public const string NewConstraintSatisfied = Usings + """
        [assembly: ApplyBehavior(typeof(Shop.Orders.Blank<,>))]

        namespace Shop.Orders;

        public sealed record Ping : IQuery<int>
        {
            public Ping() { }
        }

        public sealed class PingHandler : IQueryHandler<Ping, int>
        {
            public ValueTask<int> HandleAsync(Ping query, CancellationToken ct) => new(1);
        }

        // No parameterless constructor: the assembly-wide behavior is skipped for it, as for any message it does not fit.
        public sealed record GetProduct(string Sku) : IQuery<int>;

        public sealed class GetProductHandler : IQueryHandler<GetProduct, int>
        {
            public ValueTask<int> HandleAsync(GetProduct query, CancellationToken ct) => new(2);
        }

        public sealed class Blank<TMessage, TResult> : IBehavior<TMessage, TResult> where TMessage : IMessage, new() where TResult : struct
        {
            public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
        }
        """;

    // Routes are found by the runtime type of the message, which is never abstract or an interface.
    public const string HandlerForAbstractMessage = Usings + """
        namespace Shop.Orders;

        public abstract record OrderCommand : ICommand;

        public sealed class OrderCommandHandler : ICommandHandler<OrderCommand>
        {
            public ValueTask HandleAsync(OrderCommand command, CancellationToken ct) => default;
        }
        """;

    public const string HandlerForInterfaceMessage = Usings + """
        namespace Shop.Orders;

        public interface IPriced : IQuery<decimal> { }

        public sealed class PricedHandler : IQueryHandler<IPriced, decimal>
        {
            public ValueTask<decimal> HandleAsync(IPriced query, CancellationToken ct) => new(1m);
        }
        """;

    public const string ContractsAssembly = Usings + """
        namespace Shop.Contracts;

        public interface IAuditable : IEvent { }

        public sealed record OrderPlaced(Guid OrderId) : IAuditable;

        public sealed record StockLow(string Sku) : IEvent;

        internal sealed record InternalOnly(string Note) : IAuditable;
        """;

    public const string HandlerForForeignInterface = Usings + """
        namespace Shop.Handlers;

        public sealed class AuditTrail : IEventHandler<Shop.Contracts.IAuditable>
        {
            public ValueTask HandleAsync(Shop.Contracts.IAuditable evt, CancellationToken ct) => default;
        }
        """;

    public const string EventWithoutHandlers = Usings + """
        namespace Shop.Orders;

        public sealed record ProductViewed(string Sku) : IEvent;
        """;

    public const string StreamWithHooksAndBehavior = Usings + """
        using System.Collections.Generic;

        namespace Shop.Orders;

        [Use(typeof(Throttle<,>))]
        public sealed record WatchStock(string Sku) : IStreamQuery<int>;

        public sealed class WatchStockHandler : IStreamQueryHandler<WatchStock, int>
        {
            public async IAsyncEnumerable<int> HandleAsync(WatchStock query, CancellationToken ct)
            {
                await Task.Yield();
                yield return 1;
            }
        }

        public sealed class WatchStockValidator : IValidator<WatchStock>
        {
            public ValueTask<ValidationResult> ValidateAsync(WatchStock message, CancellationToken ct) => new(ValidationResult.Valid);
        }

        public sealed class WatchStockGuard : IBeforeHandler<WatchStock>
        {
            public ValueTask<HookResult> BeforeAsync(WatchStock message, CancellationToken ct) => new(HookResult.Continue);
        }

        public sealed class WatchStockCleanup : IFinallyHandler<WatchStock>
        {
            public ValueTask FinallyAsync(WatchStock message, Exception? exception, CancellationToken ct) => default;
        }

        public sealed class Throttle<TQuery, TItem> : IStreamBehavior<TQuery, TItem> where TQuery : IStreamQuery<TItem>
        {
            public IAsyncEnumerable<TItem> HandleAsync(TQuery query, Func<TQuery, CancellationToken, IAsyncEnumerable<TItem>> next, CancellationToken ct) => next(query, ct);
        }
        """;

    public const string PlainStream = Usings + """
        using System.Collections.Generic;

        namespace Shop.Orders;

        public sealed record ListProducts(string Category) : IStreamQuery<string>;

        public sealed class ListProductsHandler : IStreamQueryHandler<ListProducts, string>
        {
            public IAsyncEnumerable<string> HandleAsync(ListProducts query, CancellationToken ct) => default!;
        }
        """;

    public const string StreamWithoutHandler = Usings + """
        namespace Shop.Orders;

        public sealed record ListProducts(string Category) : IStreamQuery<string>;
        """;

    public const string UseStreamBehaviorOnQuery = Usings + """
        using System.Collections.Generic;

        namespace Shop.Orders;

        [Use(typeof(Throttle<,>))]
        public sealed record GetProduct(string Sku) : IQuery<string>;

        public sealed class GetProductHandler : IQueryHandler<GetProduct, string>
        {
            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
        }

        public sealed class Throttle<TQuery, TItem> : IStreamBehavior<TQuery, TItem> where TQuery : IStreamQuery<TItem>
        {
            public IAsyncEnumerable<TItem> HandleAsync(TQuery query, Func<TQuery, CancellationToken, IAsyncEnumerable<TItem>> next, CancellationToken ct) => next(query, ct);
        }
        """;

    public const string UseRegularBehaviorOnStream = Usings + """
        using System.Collections.Generic;

        namespace Shop.Orders;

        [Use(typeof(Audit<,>))]
        public sealed record ListProducts(string Category) : IStreamQuery<string>;

        public sealed class ListProductsHandler : IStreamQueryHandler<ListProducts, string>
        {
            public IAsyncEnumerable<string> HandleAsync(ListProducts query, CancellationToken ct) => default!;
        }

        public sealed class Audit<TMessage, TResult> : IBehavior<TMessage, TResult> where TMessage : IMessage
        {
            public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
        }
        """;

    public const string AssemblyBehaviorsSkipOtherKind = Usings + """
        using System.Collections.Generic;

        [assembly: ApplyBehavior(typeof(Shop.Orders.Audit<,>))]
        [assembly: ApplyBehavior(typeof(Shop.Orders.Throttle<,>))]

        namespace Shop.Orders;

        public sealed record GetProduct(string Sku) : IQuery<string>;

        public sealed class GetProductHandler : IQueryHandler<GetProduct, string>
        {
            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
        }

        public sealed record ListProducts(string Category) : IStreamQuery<string>;

        public sealed class ListProductsHandler : IStreamQueryHandler<ListProducts, string>
        {
            public IAsyncEnumerable<string> HandleAsync(ListProducts query, CancellationToken ct) => default!;
        }

        public sealed class Audit<TMessage, TResult> : IBehavior<TMessage, TResult> where TMessage : IMessage
        {
            public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
        }

        public sealed class Throttle<TQuery, TItem> : IStreamBehavior<TQuery, TItem> where TQuery : IStreamQuery<TItem>
        {
            public IAsyncEnumerable<TItem> HandleAsync(TQuery query, Func<TQuery, CancellationToken, IAsyncEnumerable<TItem>> next, CancellationToken ct) => next(query, ct);
        }
        """;

    /// <summary>The message and its handler, in a project the one under test references.</summary>
    public const string ReferencedOrderContracts = Usings + """
        namespace Shop.Contracts;

        [Access(Callers = CallerKinds.All)]
        public sealed record GetOrderStatus(Guid OrderId) : IQuery<string>;

        public sealed class GetOrderStatusHandler : IQueryHandler<GetOrderStatus, string>
        {
            public ValueTask<string> HandleAsync(GetOrderStatus query, CancellationToken ct) => new("packed");
        }
        """;

    /// <summary>One of each kind of extension for a message whose handler is in another project.</summary>
    public const string ExtensionsWithoutTheHandler = Usings + """
        using Shop.Contracts;

        namespace Shop.WebApi;

        public sealed class StatusValidator : IValidator<GetOrderStatus>
        {
            public ValueTask<ValidationResult> ValidateAsync(GetOrderStatus message, CancellationToken ct) => new(ValidationResult.Valid);
        }

        public sealed class OwnOrdersOnly : IResourceAuthorizer<GetOrderStatus>
        {
            public ValueTask<AuthorizationOutcome> AuthorizeAsync(GetOrderStatus message, ICallerContext caller, CancellationToken ct) => new(AuthorizationOutcome.Deny);
        }

        public sealed class AuditStart : IBeforeHandler<GetOrderStatus>
        {
            public ValueTask<HookResult> BeforeAsync(GetOrderStatus message, CancellationToken ct) => new(HookResult.Continue);
        }

        public sealed class AuditResult : IAfterHandler<GetOrderStatus, string>
        {
            public ValueTask AfterAsync(GetOrderStatus message, string result, CancellationToken ct) => default;
        }

        public sealed class ReleaseLock : IFinallyHandler<GetOrderStatus>
        {
            public ValueTask FinallyAsync(GetOrderStatus message, Exception? exception, CancellationToken ct) => default;
        }
        """;

    /// <summary>An authorizer for a message declared here that has no handler: SNW0001 already says so.</summary>
    public const string AuthorizerForMessageWithoutAnyHandler = Usings + """
        namespace Shop.Orders;

        public sealed record GetOrderStatus(Guid OrderId) : IQuery<string>;

        public sealed class OwnOrdersOnly : IResourceAuthorizer<GetOrderStatus>
        {
            public ValueTask<AuthorizationOutcome> AuthorizeAsync(GetOrderStatus message, ICallerContext caller, CancellationToken ct) => new(AuthorizationOutcome.Deny);
        }
        """;

    /// <summary>An authorizer for a base type, with a route here whose message has that base type.</summary>
    public const string AuthorizerForABaseTypeWithARoute = Usings + """
        namespace Shop.Orders;

        public interface IOwnedByCustomer : IMessage
        {
            Guid CustomerId { get; }
        }

        public sealed record GetOrderStatus(Guid OrderId, Guid CustomerId) : IQuery<string>, IOwnedByCustomer;

        public sealed class GetOrderStatusHandler : IQueryHandler<GetOrderStatus, string>
        {
            public ValueTask<string> HandleAsync(GetOrderStatus query, CancellationToken ct) => new("packed");
        }

        public sealed class SameCustomer : IResourceAuthorizer<IOwnedByCustomer>
        {
            public ValueTask<AuthorizationOutcome> AuthorizeAsync(IOwnedByCustomer message, ICallerContext caller, CancellationToken ct) => new(AuthorizationOutcome.Allow);
        }
        """;
}
