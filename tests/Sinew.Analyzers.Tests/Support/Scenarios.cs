namespace Sinew.Analyzers.Tests.Support;

/// <summary>Source snippets in the e-commerce domain used across the analyzer tests.</summary>
internal static class Scenarios
{
    public const string Usings = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Sinew;

        """;

    /// <summary>The types the handlers below depend on.</summary>
    private const string Shop = """
        namespace Shop.Orders;

        public sealed record Cart(Guid CartId, int Lines);

        public sealed record OrderReceipt(Guid OrderId);

        public sealed record PlaceOrder(Guid CartId) : ICommand<OrderReceipt>;

        public sealed record GetCart(Guid CartId) : IQuery<Cart>;

        public sealed record WatchCart(Guid CartId) : IStreamQuery<Cart>;

        public sealed record OrderPlaced(Guid OrderId) : IEvent;

        public interface ICarts
        {
            Task<Cart> GetAsync(Guid id, CancellationToken ct);

            ValueTask<Cart> FindAsync(Guid id, CancellationToken ct);

            Task SaveAsync(Cart cart, CancellationToken ct);
        }


        """;

    /// <summary>A command handler class with the given members.</summary>
    public static string CommandHandler(string members) => Class("PlaceOrderHandler(ICarts carts) : ICommandHandler<PlaceOrder, OrderReceipt>", members);

    /// <summary>A public sealed class with the given header (name and base list) and members, next to the shop types.</summary>
    public static string Class(string header, string members) => Usings + Shop + $$"""
        public sealed class {{header}}
        {
        {{members}}
        }
        """;

    /// <summary>A blocking <c>HandleAsync</c> of <see cref="CommandHandler"/> with the given statements.</summary>
    public static string BlockingHandle(string statements) => $$"""
            public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
        {{statements}}
            }
        """;
}
