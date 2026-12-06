using System.Threading.Tasks;
using Sinew.Analyzers.CodeFixes;
using Sinew.Analyzers.Tests.Support;

namespace Sinew.Analyzers.Tests;

public class AwaitInsteadOfBlockingCodeFixTests
{
    private static Task<string?> Fix(string source) =>
        CodeFixRun.FixAnalyzerDiagnosticAsync<BlockingOnAsyncAnalyzer, AwaitInsteadOfBlockingCodeFixProvider>(source);

    private static async Task AssertFixes(string members, string expectedMembers)
    {
        var fixedSource = await Fix(Scenarios.CommandHandler(members));

        Assert.Equal(Scenarios.CommandHandler(expectedMembers), fixedSource);
    }

    private static async Task AssertFixes(string className, string members, string expectedMembers)
    {
        var fixedSource = await Fix(Scenarios.Class(className, members));

        Assert.Equal(Scenarios.Class(className, expectedMembers), fixedSource);
    }

    private static async Task AssertNoFix(string members)
    {
        var fixedSource = await Fix(Scenarios.CommandHandler(members));

        Assert.Null(fixedSource);
    }

    [Fact]
    public Task Result_becomes_await_and_the_method_becomes_async() => AssertFixes(
        """
            public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                var cart = carts.GetAsync(command.CartId, ct).Result;
                return new(new OrderReceipt(cart.CartId));
            }
        """,
        """
            public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                var cart = await carts.GetAsync(command.CartId, ct);
                return new OrderReceipt(cart.CartId);
            }
        """);

    [Fact]
    public Task GetAwaiter_GetResult_becomes_await() => AssertFixes(
        """
            public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                var cart = carts.FindAsync(command.CartId, ct).GetAwaiter().GetResult();
                return new(new OrderReceipt(cart.CartId));
            }
        """,
        """
            public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                var cart = await carts.FindAsync(command.CartId, ct);
                return new OrderReceipt(cart.CartId);
            }
        """);

    [Fact]
    public Task ConfigureAwait_is_kept_when_GetAwaiter_GetResult_becomes_await() => AssertFixes(
        """
            public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                var cart = carts.GetAsync(command.CartId, ct).ConfigureAwait(false).GetAwaiter().GetResult();
                return new(new OrderReceipt(cart.CartId));
            }
        """,
        """
            public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                var cart = await carts.GetAsync(command.CartId, ct).ConfigureAwait(false);
                return new OrderReceipt(cart.CartId);
            }
        """);

    [Fact]
    public Task Wait_statement_becomes_await_and_a_trailing_completed_return_is_dropped() => AssertFixes(
        "Saver : IEventHandler<OrderPlaced>",
        """
            public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
            {
                Task.Delay(1, ct).Wait();
                return default;
            }
        """,
        """
            public async ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
            {
                await Task.Delay(1, ct);
            }
        """);

    [Fact]
    public Task An_early_completed_return_becomes_a_bare_return() => AssertFixes(
        "Saver(ICarts carts) : IEventHandler<OrderPlaced>",
        """
            public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
            {
                if (evt.OrderId == Guid.Empty)
                {
                    return ValueTask.CompletedTask;
                }

                carts.SaveAsync(null!, ct).Wait();
                return ValueTask.CompletedTask;
            }
        """,
        """
            public async ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
            {
                if (evt.OrderId == Guid.Empty)
                {
                    return;
                }

                await carts.SaveAsync(null!, ct);
            }
        """);

    [Fact]
    public Task WaitAll_statement_becomes_await_WhenAll() => AssertFixes(
        "Saver(ICarts carts) : IEventHandler<OrderPlaced>",
        """
            public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
            {
                Task.WaitAll(carts.SaveAsync(null!, ct), Task.Delay(1, ct));
                return default;
            }
        """,
        """
            public async ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
            {
                await Task.WhenAll(carts.SaveAsync(null!, ct), Task.Delay(1, ct));
            }
        """);

    [Fact]
    public Task A_result_used_through_member_access_is_parenthesized() => AssertFixes(
        """
            public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                var lines = carts.GetAsync(command.CartId, ct).Result.Lines;
                return new(new OrderReceipt(Guid.NewGuid()));
            }
        """,
        """
            public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                var lines = (await carts.GetAsync(command.CartId, ct)).Lines;
                return new OrderReceipt(Guid.NewGuid());
            }
        """);

    [Fact]
    public Task Returned_FromResult_and_new_ValueTask_are_unwrapped() => AssertFixes(
        "Loader(ICarts carts) : IQueryHandler<GetCart, Cart>",
        """
            public ValueTask<Cart> HandleAsync(GetCart query, CancellationToken ct)
            {
                if (query.CartId == Guid.Empty)
                {
                    return ValueTask.FromResult(new Cart(Guid.Empty, 0));
                }

                var cart = carts.GetAsync(query.CartId, ct).Result;
                return new ValueTask<Cart>(cart);
            }
        """,
        """
            public async ValueTask<Cart> HandleAsync(GetCart query, CancellationToken ct)
            {
                if (query.CartId == Guid.Empty)
                {
                    return new Cart(Guid.Empty, 0);
                }

                var cart = await carts.GetAsync(query.CartId, ct);
                return cart;
            }
        """);

    [Fact]
    public Task An_expression_bodied_method_stays_expression_bodied() => AssertFixes(
        """
            public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct) =>
                new(new OrderReceipt(carts.GetAsync(command.CartId, ct).Result.CartId));
        """,
        """
            public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct) =>
                new OrderReceipt((await carts.GetAsync(command.CartId, ct)).CartId);
        """);

    [Fact]
    public Task A_task_returning_method_with_FromResult_is_converted() => AssertFixes(
        "Loader(ICarts carts) : IEventHandler<OrderPlaced>",
        """
            public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct) => Run(ct);

            private Task<int> Count(CancellationToken ct)
            {
                var cart = carts.GetAsync(Guid.Empty, ct).Result;
                return Task.FromResult(cart.Lines);
            }

            private ValueTask Run(CancellationToken ct) => default;
        """,
        """
            public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct) => Run(ct);

            private async Task<int> Count(CancellationToken ct)
            {
                var cart = await carts.GetAsync(Guid.Empty, ct);
                return cart.Lines;
            }

            private ValueTask Run(CancellationToken ct) => default;
        """);

    [Fact]
    public Task An_async_method_only_gets_the_await() => AssertFixes(
        """
            public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                var cart = carts.GetAsync(command.CartId, ct).Result;
                await Task.Yield();
                return new OrderReceipt(cart.CartId);
            }
        """,
        """
            public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                var cart = await carts.GetAsync(command.CartId, ct);
                await Task.Yield();
                return new OrderReceipt(cart.CartId);
            }
        """);

    [Fact]
    public Task A_local_function_is_converted_like_a_method() => AssertFixes(
        """
            public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                return Load();

                ValueTask<OrderReceipt> Load()
                {
                    var cart = carts.GetAsync(command.CartId, ct).Result;
                    return new(new OrderReceipt(cart.CartId));
                }
            }
        """,
        """
            public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                return Load();

                async ValueTask<OrderReceipt> Load()
                {
                    var cart = await carts.GetAsync(command.CartId, ct);
                    return new OrderReceipt(cart.CartId);
                }
            }
        """);

    [Fact]
    public Task An_async_lambda_only_gets_the_await() => AssertFixes(
        """
            public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                Func<Task<Guid>> load = async () => carts.GetAsync(command.CartId, ct).Result.CartId;
                return new OrderReceipt(await load());
            }
        """,
        """
            public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                Func<Task<Guid>> load = async () => (await carts.GetAsync(command.CartId, ct)).CartId;
                return new OrderReceipt(await load());
            }
        """);

    [Fact]
    public Task Async_goes_after_the_other_modifiers_and_comments_and_line_breaks_are_kept() => AssertFixes(
        "Loader(ICarts carts) : IEventHandler<OrderPlaced>",
        """
            public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct) => new(Count(ct));

            // Reads the cart before counting.
            private static Task<int> Count(CancellationToken ct)
            {
                var cart = LoadCart(ct)
                    .Result; // blocks
                return Task.FromResult(cart.Lines);
            }

            private static Task<Cart> LoadCart(CancellationToken ct) => Task.FromResult(new Cart(Guid.Empty, 0));
        """,
        """
            public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct) => new(Count(ct));

            // Reads the cart before counting.
            private static async Task<int> Count(CancellationToken ct)
            {
                var cart = await LoadCart(ct); // blocks
                return cart.Lines;
            }

            private static Task<Cart> LoadCart(CancellationToken ct) => Task.FromResult(new Cart(Guid.Empty, 0));
        """);

    [Fact]
    public Task A_method_that_returns_a_value_synchronously_has_no_fix() => AssertNoFix(
        """
            public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct) => new(new OrderReceipt(Latest(ct)));

            private Guid Latest(CancellationToken ct) => carts.GetAsync(Guid.Empty, ct).Result.CartId;
        """);

    [Fact]
    public Task A_returned_task_that_is_not_a_known_wrapper_has_no_fix() => AssertNoFix(
        """
            public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                var cart = carts.GetAsync(command.CartId, ct).Result;
                return Receipt(cart);
            }

            private static ValueTask<OrderReceipt> Receipt(Cart cart) => new(new OrderReceipt(cart.CartId));
        """);

    [Theory]
    [InlineData("carts.SaveAsync(null!, ct).Wait(ct);")]
    [InlineData("carts.SaveAsync(null!, ct).Wait(100);")]
    [InlineData("Task.WaitAll([carts.SaveAsync(null!, ct)], 100);")]
    [InlineData("var any = Task.WaitAny(carts.SaveAsync(null!, ct));")]
    [InlineData("var awaiter = carts.SaveAsync(null!, ct).GetAwaiter(); awaiter.GetResult();")]
    public Task Blocking_that_has_no_equivalent_await_has_no_fix(string statement) => AssertNoFix(
        $$"""
            public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                {{statement}}
                return new(new OrderReceipt(command.CartId));
            }
        """);

    [Fact]
    public Task A_blocking_call_inside_a_lock_has_no_fix_because_await_is_not_allowed_there() => AssertNoFix(
        """
            private readonly object _gate = new();

            public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                lock (_gate)
                {
                    carts.SaveAsync(null!, ct).Wait();
                }

                return new(new OrderReceipt(command.CartId));
            }
        """);

    [Fact]
    public Task A_method_with_an_out_parameter_has_no_fix_because_it_cannot_be_async() => AssertNoFix(
        """
            public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct) => Load(command, out _);

            private ValueTask<OrderReceipt> Load(PlaceOrder command, out int lines)
            {
                lines = carts.GetAsync(command.CartId, CancellationToken.None).Result.Lines;
                return new(new OrderReceipt(command.CartId));
            }
        """);

    [Fact]
    public Task A_non_async_lambda_has_no_fix() => AssertNoFix(
        """
            public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                Func<Task<Guid>> load = () => Task.FromResult(carts.GetAsync(command.CartId, ct).Result.CartId);
                return new(new OrderReceipt(command.CartId));
            }
        """);

    [Fact]
    public Task A_constructor_has_no_fix() => AssertNoFix(
        """
            private readonly int _lines = carts.GetAsync(Guid.Empty, CancellationToken.None).Result.Lines;

            public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct) => new(new OrderReceipt(command.CartId));
        """);

    [Fact]
    public Task A_blocking_call_in_a_conditional_access_has_no_fix() => AssertNoFix(
        """
            private ICarts? _fallback;

            public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
            {
                var cart = _fallback?.GetAsync(command.CartId, ct).Result;
                return new(new OrderReceipt(cart?.CartId ?? Guid.Empty));
            }
        """);
}
