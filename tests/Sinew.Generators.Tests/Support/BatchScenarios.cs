namespace Sinew.Generators.Tests.Support;

/// <summary>Sources with batch handlers. The generator knows <c>IBatchHandler</c> by name only, so a stub stands in for the messaging package.</summary>
internal static class BatchScenarios
{
    public const string MessagingStub = """
        namespace Sinew.Messaging;

        public sealed class MessageBatch<T> where T : notnull { }

        public interface IBatchHandler<T> where T : notnull
        {
            System.Threading.Tasks.ValueTask HandleAsync(MessageBatch<T> batch, System.Threading.CancellationToken ct);
        }
        """;

    private const string Usings = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.DependencyInjection.Extensions;
        using Sinew;
        using Sinew.Messaging;

        namespace Shop.Orders;

        """;

    public const string MixedLifetimes = Usings + """
        public sealed record OrderPlaced(Guid OrderId) : IIntegrationEvent;

        public sealed class ImportOrders : IBatchHandler<OrderPlaced>
        {
            public ValueTask HandleAsync(MessageBatch<OrderPlaced> batch, CancellationToken ct) => default;
        }

        public sealed record StockCounted(string Sku);

        [HandlerLifetime(HandlerLifetime.Transient)]
        public sealed class ImportStock : IBatchHandler<StockCounted>
        {
            public ValueTask HandleAsync(MessageBatch<StockCounted> batch, CancellationToken ct) => default;
        }

        public sealed record ReturnReceived(Guid OrderId) : IIntegrationEvent;

        [HandlerLifetime(HandlerLifetime.Singleton)]
        public sealed class ImportReturns : IBatchHandler<ReturnReceived>
        {
            public ValueTask HandleAsync(MessageBatch<ReturnReceived> batch, CancellationToken ct) => default;
        }

        public sealed record PriceChanged(string Sku) : IIntegrationEvent;

        [HandlerLifetime(HandlerLifetime.Singleton)]
        public sealed class PriceCache : IBatchHandler<PriceChanged>, IEventHandler<PriceChanged>
        {
            public ValueTask HandleAsync(MessageBatch<PriceChanged> batch, CancellationToken ct) => default;

            public ValueTask HandleAsync(PriceChanged evt, CancellationToken ct) => default;
        }
        """;

    /// <summary>A contract, one batch handler named <c>ImportOrders</c> with <paramref name="attribute"/>, <paramref name="constructor"/> and <paramref name="bases"/>, and <paramref name="more"/>.</summary>
    public static string OneHandler(string attribute = "", string constructor = "()", string bases = "", string members = "", string more = "") => Usings + $$"""
        public sealed record OrderPlaced(Guid OrderId) : IIntegrationEvent;

        {{attribute}}
        public sealed class ImportOrders{{constructor}} : IBatchHandler<OrderPlaced>{{bases}}
        {
            public ValueTask HandleAsync(MessageBatch<OrderPlaced> batch, CancellationToken ct) => default;

            {{members}}
        }

        {{more}}
        """;

    /// <summary>Two batch handlers for one contract, and a setup method with <paramref name="registration"/> as its body.</summary>
    public static string TwoHandlers(string registration = "") => OneHandler(more: $$"""
        public sealed class ArchiveOrders : IBatchHandler<OrderPlaced>
        {
            public ValueTask HandleAsync(MessageBatch<OrderPlaced> batch, CancellationToken ct) => default;
        }

        public static class Setup
        {
            public static void Configure(IServiceCollection services, IServiceProvider provider) { {{registration}} }
        }
        """);

    public static string Setup(string registration) => OneHandler(more: $$"""
        public static class Setup
        {
            public static void Configure(IServiceCollection services, IServiceProvider provider) { {{registration}} }
        }
        """);

    /// <summary>Batch handlers that generated code cannot name or create. A project that has them compiles today and has to go on compiling.</summary>
    public const string NotDiscoverable = Usings + """
        public sealed record OrderPlaced(Guid OrderId) : IIntegrationEvent;

        public abstract class ImportBase<T> : IBatchHandler<T> where T : notnull
        {
            public ValueTask HandleAsync(MessageBatch<T> batch, CancellationToken ct) => default;
        }

        public sealed class ImportAny<T> : IBatchHandler<T> where T : notnull
        {
            public ValueTask HandleAsync(MessageBatch<T> batch, CancellationToken ct) => default;
        }

        public struct ImportStruct : IBatchHandler<OrderPlaced>
        {
            public ValueTask HandleAsync(MessageBatch<OrderPlaced> batch, CancellationToken ct) => default;
        }

        file sealed record Local(int Id);

        file sealed class ImportLocal : IBatchHandler<Local>
        {
            public ValueTask HandleAsync(MessageBatch<Local> batch, CancellationToken ct) => default;
        }

        file static class LocalOuter
        {
            internal sealed class Import : IBatchHandler<OrderPlaced>
            {
                public ValueTask HandleAsync(MessageBatch<OrderPlaced> batch, CancellationToken ct) => default;
            }
        }

        public static class Outer
        {
            private sealed record Hidden(int Id);

            private sealed class ImportNested : IBatchHandler<OrderPlaced>
            {
                public ValueTask HandleAsync(MessageBatch<OrderPlaced> batch, CancellationToken ct) => default;
            }

            internal sealed class ImportHidden
            {
                private sealed class Inner : IBatchHandler<Hidden>
                {
                    public ValueTask HandleAsync(MessageBatch<Hidden> batch, CancellationToken ct) => default;
                }
            }
        }
        """;

    public const string InheritedContract = Usings + """
        public sealed record OrderPlaced(Guid OrderId) : IIntegrationEvent;

        public abstract class ImportBase<T> : IBatchHandler<T> where T : notnull
        {
            public ValueTask HandleAsync(MessageBatch<T> batch, CancellationToken ct) => default;
        }

        public sealed class ImportOrders : ImportBase<OrderPlaced> { }
        """;

    /// <summary>Another library's interface with the same name.</summary>
    public const string OtherLibrary = """
        namespace Other
        {
            public interface IBatchHandler<T> { }
        }

        namespace Shop.Orders
        {
            public sealed class ImportOrders : Other.IBatchHandler<string> { }
        }
        """;
}
