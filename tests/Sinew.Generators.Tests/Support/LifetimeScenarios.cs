namespace Sinew.Generators.Tests.Support;

/// <summary>Sources for the handler lifetime tests, kept apart from <see cref="Scenarios"/> so the two sets evolve independently.</summary>
internal static class LifetimeScenarios
{
    private const string Usings = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Sinew;

        """;

    public const string MixedLifetimes = Usings + """
        namespace Shop.Orders;

        public sealed record GetProduct(string Sku) : IQuery<string>;

        [HandlerLifetime(HandlerLifetime.Singleton)]
        public sealed class GetProductHandler : IQueryHandler<GetProduct, string>
        {
            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
        }

        public sealed record PlaceOrder(Guid CartId) : ICommand<Guid>;

        public sealed class PlaceOrderHandler : ICommandHandler<PlaceOrder, Guid>
        {
            public ValueTask<Guid> HandleAsync(PlaceOrder command, CancellationToken ct) => new(command.CartId);
        }

        public sealed record CancelOrder(Guid OrderId) : ICommand;

        [HandlerLifetime(HandlerLifetime.Transient)]
        public sealed class CancelOrderHandler : ICommandHandler<CancelOrder>
        {
            public ValueTask HandleAsync(CancelOrder command, CancellationToken ct) => default;
        }

        public sealed record OrderShipped(Guid OrderId) : IEvent;

        [HandlerLifetime(HandlerLifetime.Singleton)]
        public sealed class NotifyCustomer : IEventHandler<OrderShipped>
        {
            public ValueTask HandleAsync(OrderShipped evt, CancellationToken ct) => default;
        }

        [HandlerLifetime(HandlerLifetime.Scoped)]
        public sealed class UpdateStock : IEventHandler<OrderShipped>
        {
            public ValueTask HandleAsync(OrderShipped evt, CancellationToken ct) => default;
        }
        """;

    /// <summary>A singleton query handler whose constructor takes <paramref name="dependency"/>; <paramref name="extraTypes"/> are declared next to it.</summary>
    public static string SingletonWith(string dependency, string extraTypes = "") => Usings + $$"""
        namespace Shop.Orders;

        public sealed record GetProduct(string Sku) : IQuery<string>;

        public sealed class StockCache { }

        {{extraTypes}}

        [HandlerLifetime(HandlerLifetime.Singleton)]
        public sealed class GetProductHandler({{dependency}} dependency) : IQueryHandler<GetProduct, string>
        {
            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
        }
        """;

    public const string ScopedValidatorType = """
        public sealed class SkuValidator : IValidator<GetProduct>
        {
            public ValueTask<ValidationResult> ValidateAsync(GetProduct message, CancellationToken ct) => new(ValidationResult.Valid);
        }
        """;

    public const string SingletonWithSeveralConstructors = Usings + """
        namespace Shop.Orders;

        public sealed record GetProduct(string Sku) : IQuery<string>;

        public sealed class StockCache { }

        [HandlerLifetime(HandlerLifetime.Singleton)]
        public sealed class GetProductHandler : IQueryHandler<GetProduct, string>
        {
            public GetProductHandler() { }

            public GetProductHandler(StockCache cache, IDispatcher dispatcher) { }

            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
        }
        """;

    public const string TransientWithScopedDependency = Usings + """
        namespace Shop.Orders;

        public sealed record GetProduct(string Sku) : IQuery<string>;

        [HandlerLifetime(HandlerLifetime.Transient)]
        public sealed class GetProductHandler(IDispatcher dispatcher) : IQueryHandler<GetProduct, string>
        {
            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
        }
        """;

    public const string TransientDisposableHandler = Usings + """
        namespace Shop.Orders;

        public sealed record GetProduct(string Sku) : IQuery<string>;

        [HandlerLifetime(HandlerLifetime.Transient)]
        public sealed class GetProductHandler : IQueryHandler<GetProduct, string>, IDisposable
        {
            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);

            public void Dispose() { }
        }
        """;

    public const string ScopedDisposableHandler = Usings + """
        namespace Shop.Orders;

        public sealed record GetProduct(string Sku) : IQuery<string>;

        public sealed class GetProductHandler : IQueryHandler<GetProduct, string>, IAsyncDisposable
        {
            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);

            public ValueTask DisposeAsync() => default;
        }
        """;

    public const string LifetimeOnValidatorOnly = Usings + """
        namespace Shop.Orders;

        public sealed record GetProduct(string Sku) : IQuery<string>;

        public sealed class GetProductHandler : IQueryHandler<GetProduct, string>
        {
            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
        }

        [HandlerLifetime(HandlerLifetime.Singleton)]
        public sealed class SkuValidator : IValidator<GetProduct>
        {
            public ValueTask<ValidationResult> ValidateAsync(GetProduct message, CancellationToken ct) => new(ValidationResult.Valid);
        }
        """;

    public const string UndefinedLifetimeValue = Usings + """
        namespace Shop.Orders;

        public sealed record GetProduct(string Sku) : IQuery<string>;

        [HandlerLifetime((HandlerLifetime)9)]
        public sealed class GetProductHandler : IQueryHandler<GetProduct, string>
        {
            public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new(query.Sku);
        }
        """;
}
