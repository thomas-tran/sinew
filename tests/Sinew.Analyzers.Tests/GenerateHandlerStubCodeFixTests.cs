using System.Threading.Tasks;
using Sinew.Analyzers.CodeFixes;
using Sinew.Analyzers.Tests.Support;

namespace Sinew.Analyzers.Tests;

public class GenerateHandlerStubCodeFixTests
{
    private const string Usings = Scenarios.Usings;

    private static Task<string?> Fix(string source) =>
        CodeFixRun.FixGeneratorDiagnosticAsync<GenerateHandlerStubCodeFixProvider>(source, "SNW0001");

    [Fact]
    public async Task A_query_without_a_handler_gets_a_handler_after_it_in_the_same_file()
    {
        var fixedSource = await Fix(Usings + """
            namespace Shop.Orders;

            public sealed record Cart(Guid CartId);

            public sealed record GetCart(Guid CartId) : IQuery<Cart>;

            public sealed record Unrelated(int Value);
            """);

        Assert.Equal(Usings + """
            namespace Shop.Orders;

            public sealed record Cart(Guid CartId);

            public sealed record GetCart(Guid CartId) : IQuery<Cart>;

            public sealed class GetCartHandler : IQueryHandler<GetCart, Cart>
            {
                public ValueTask<Cart> HandleAsync(GetCart query, CancellationToken ct)
                {
                    throw new NotImplementedException();
                }
            }

            public sealed record Unrelated(int Value);
            """, fixedSource);
    }

    [Fact]
    public async Task A_command_with_a_result_gets_a_command_handler_with_that_result()
    {
        var fixedSource = await Fix(Usings + """
            namespace Shop.Orders
            {
                public sealed record OrderReceipt(Guid OrderId);

                public sealed record PlaceOrder(Guid CartId) : ICommand<OrderReceipt>;
            }
            """);

        Assert.Equal(Usings + """
            namespace Shop.Orders
            {
                public sealed record OrderReceipt(Guid OrderId);

                public sealed record PlaceOrder(Guid CartId) : ICommand<OrderReceipt>;

                public sealed class PlaceOrderHandler : ICommandHandler<PlaceOrder, OrderReceipt>
                {
                    public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
                    {
                        throw new NotImplementedException();
                    }
                }
            }
            """, fixedSource);
    }

    [Fact]
    public async Task A_command_without_a_result_gets_a_handler_that_returns_a_plain_ValueTask()
    {
        var fixedSource = await Fix(Usings + """
            namespace Shop.Orders;

            public sealed record CancelOrder(Guid OrderId) : ICommand;
            """);

        Assert.Equal(Usings + """
            namespace Shop.Orders;

            public sealed record CancelOrder(Guid OrderId) : ICommand;

            public sealed class CancelOrderHandler : ICommandHandler<CancelOrder>
            {
                public ValueTask HandleAsync(CancelOrder command, CancellationToken ct)
                {
                    throw new NotImplementedException();
                }
            }
            """, fixedSource);
    }

    [Fact]
    public async Task An_internal_message_gets_an_internal_handler()
    {
        var fixedSource = await Fix(Usings + """
            namespace Shop.Orders;

            internal sealed record Ping(Guid Id) : IQuery<string?>;
            """);

        Assert.Equal(Usings + """
            namespace Shop.Orders;

            internal sealed record Ping(Guid Id) : IQuery<string?>;

            internal sealed class PingHandler : IQueryHandler<Ping, string?>
            {
                public ValueTask<string?> HandleAsync(Ping query, CancellationToken ct)
                {
                    throw new NotImplementedException();
                }
            }
            """, fixedSource);
    }

    [Fact]
    public async Task Types_the_file_does_not_import_stay_qualified()
    {
        var fixedSource = await Fix("""
            namespace Shop.Orders
            {
                public sealed record GetTags(string Sku) : Sinew.IQuery<System.Collections.Generic.List<string>>;
            }
            """);

        Assert.Equal("""
            namespace Shop.Orders
            {
                public sealed record GetTags(string Sku) : Sinew.IQuery<System.Collections.Generic.List<string>>;

                public sealed class GetTagsHandler : Sinew.IQueryHandler<GetTags, System.Collections.Generic.List<string>>
                {
                    public System.Threading.Tasks.ValueTask<System.Collections.Generic.List<string>> HandleAsync(GetTags query, System.Threading.CancellationToken ct)
                    {
                        throw new System.NotImplementedException();
                    }
                }
            }
            """, fixedSource);
    }

    [Fact]
    public async Task A_message_nested_in_a_class_gets_a_nested_handler()
    {
        var fixedSource = await Fix(Usings + """
            namespace Shop.Orders;

            public static class Carts
            {
                public sealed record Count(Guid CartId) : IQuery<int>;
            }
            """);

        Assert.Equal(Usings + """
            namespace Shop.Orders;

            public static class Carts
            {
                public sealed record Count(Guid CartId) : IQuery<int>;

                public sealed class CountHandler : IQueryHandler<Count, int>
                {
                    public ValueTask<int> HandleAsync(Count query, CancellationToken ct)
                    {
                        throw new NotImplementedException();
                    }
                }
            }
            """, fixedSource);
    }

    [Fact]
    public async Task A_handler_whose_result_type_does_not_match_has_no_stub_fix()
    {
        var fixedSource = await Fix(Usings + """
            namespace Shop.Orders;

            public sealed record GetCart(Guid CartId) : IQuery<string>;

            public sealed class GetCartHandler : IQueryHandler<GetCart, object>
            {
                public ValueTask<object> HandleAsync(GetCart query, CancellationToken ct) => new(new object());
            }
            """);

        Assert.Null(fixedSource);
    }

    [Fact]
    public async Task A_name_that_is_already_taken_in_the_scope_has_no_stub_fix()
    {
        var fixedSource = await Fix(Usings + """
            namespace Shop.Orders;

            public sealed record GetCart(Guid CartId) : IQuery<string>;

            public sealed class GetCartHandler;
            """);

        Assert.Null(fixedSource);
    }

    [Fact]
    public void The_provider_fixes_only_SNW0001()
    {
        Assert.Equal(["SNW0001"], new GenerateHandlerStubCodeFixProvider().FixableDiagnosticIds);
    }
}
