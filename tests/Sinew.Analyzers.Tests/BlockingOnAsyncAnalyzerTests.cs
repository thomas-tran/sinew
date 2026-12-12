using System;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Sinew.Analyzers.Tests.Support;

namespace Sinew.Analyzers.Tests;

public class BlockingOnAsyncAnalyzerTests
{
    private const string ReturnReceipt = "\n        return new(new OrderReceipt(command.CartId));";

    [Theory]
    [InlineData("var cart = carts.GetAsync(command.CartId, ct).Result;")]
    [InlineData("var cart = carts.FindAsync(command.CartId, ct).Result;")]
    [InlineData("var cart = carts.GetAsync(command.CartId, ct).GetAwaiter().GetResult();")]
    [InlineData("var cart = carts.FindAsync(command.CartId, ct).GetAwaiter().GetResult();")]
    [InlineData("var cart = carts.GetAsync(command.CartId, ct).ConfigureAwait(false).GetAwaiter().GetResult();")]
    [InlineData("var cart = carts.FindAsync(command.CartId, ct).ConfigureAwait(false).GetAwaiter().GetResult();")]
    [InlineData("var cart = carts.FindAsync(command.CartId, ct).AsTask().Result;")]
    [InlineData("carts.SaveAsync(null!, ct).Wait();")]
    [InlineData("carts.SaveAsync(null!, ct).Wait(ct);")]
    [InlineData("carts.SaveAsync(null!, ct).GetAwaiter().GetResult();")]
    [InlineData("Task.WaitAll(carts.SaveAsync(null!, ct), carts.SaveAsync(null!, ct));")]
    [InlineData("var first = Task.WaitAny(carts.SaveAsync(null!, ct));")]
    public async Task Blocking_on_a_task_in_a_command_handler_is_reported(string statement)
    {
        var source = Scenarios.CommandHandler(Scenarios.BlockingHandle(statement + ReturnReceipt));

        var diagnostics = await AnalyzerRun.DiagnosticsAsync<BlockingOnAsyncAnalyzer>(source);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("SNW0201", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("'PlaceOrderHandler'", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_diagnostic_covers_the_whole_blocking_expression()
    {
        var source = Scenarios.CommandHandler(Scenarios.BlockingHandle(
            "var cart = carts.GetAsync(command.CartId, ct).GetAwaiter().GetResult();" + ReturnReceipt));

        var diagnostics = await AnalyzerRun.DiagnosticsAsync<BlockingOnAsyncAnalyzer>(source);

        var span = Assert.Single(diagnostics).Location.SourceSpan;
        Assert.Equal("carts.GetAsync(command.CartId, ct).GetAwaiter().GetResult()", source.Substring(span.Start, span.Length));
    }

    [Theory]
    [InlineData("ICommandHandler<PlaceOrder, OrderReceipt>", "public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct) { Block(); return default; }")]
    [InlineData("IEventHandler<OrderPlaced>", "public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct) { Block(); return default; }")]
    [InlineData("IQueryHandler<GetCart, Cart>", "public ValueTask<Cart> HandleAsync(GetCart query, CancellationToken ct) { Block(); return default; }")]
    [InlineData("IStreamQueryHandler<WatchCart, Cart>", "public System.Collections.Generic.IAsyncEnumerable<Cart> HandleAsync(WatchCart query, CancellationToken ct) { Block(); return default!; }")]
    [InlineData("IStreamBehavior<WatchCart, Cart>", "public System.Collections.Generic.IAsyncEnumerable<Cart> HandleAsync(WatchCart query, Func<WatchCart, CancellationToken, System.Collections.Generic.IAsyncEnumerable<Cart>> next, CancellationToken ct) { Block(); return next(query, ct); }")]
    [InlineData("IBehavior<PlaceOrder, OrderReceipt>", "public ValueTask<OrderReceipt> HandleAsync(PlaceOrder message, Next<PlaceOrder, OrderReceipt> next, CancellationToken ct) { Block(); return next.InvokeAsync(message, ct); }")]
    [InlineData("IBeforeHandler<PlaceOrder>", "public ValueTask<HookResult> BeforeAsync(PlaceOrder message, CancellationToken ct) { Block(); return default; }")]
    [InlineData("IAfterHandler<PlaceOrder, OrderReceipt>", "public ValueTask AfterAsync(PlaceOrder message, OrderReceipt result, CancellationToken ct) { Block(); return default; }")]
    [InlineData("IFinallyHandler<PlaceOrder>", "public ValueTask FinallyAsync(PlaceOrder message, Exception? exception, CancellationToken ct) { Block(); return default; }")]
    [InlineData("IValidator<PlaceOrder>", "public ValueTask<ValidationResult> ValidateAsync(PlaceOrder message, CancellationToken ct) { Block(); return default; }")]
    [InlineData("IResourceAuthorizer<PlaceOrder>", "public ValueTask<AuthorizationOutcome> AuthorizeAsync(PlaceOrder message, ICallerContext caller, CancellationToken ct) { Block(); return default; }")]
    public async Task Blocking_is_reported_for_every_handler_behavior_and_hook_contract(string contract, string method)
    {
        var source = Scenarios.Class("Stage : " + contract, method + "\n    private static void Block() => Task.Delay(1).Wait();");

        var diagnostics = await AnalyzerRun.DiagnosticsAsync<BlockingOnAsyncAnalyzer>(source);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("'Stage'", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Blocking_inside_a_lambda_of_a_handler_is_reported()
    {
        var source = Scenarios.CommandHandler(Scenarios.BlockingHandle(
            "Func<Cart> load = () => carts.GetAsync(command.CartId, ct).Result;\n        return new(new OrderReceipt(load().CartId));"));

        var diagnostics = await AnalyzerRun.DiagnosticsAsync<BlockingOnAsyncAnalyzer>(source);

        Assert.Equal("SNW0201", Assert.Single(diagnostics).Id);
    }

    [Fact]
    public async Task A_handler_implemented_only_explicitly_is_still_a_handler()
    {
        var source = Scenarios.Class(
            "Explicit : ICommandHandler<PlaceOrder, OrderReceipt>",
            "    ValueTask<OrderReceipt> ICommandHandler<PlaceOrder, OrderReceipt>.HandleAsync(PlaceOrder command, CancellationToken ct) => new(new OrderReceipt(Task.FromResult(command.CartId).Result));");

        var diagnostics = await AnalyzerRun.DiagnosticsAsync<BlockingOnAsyncAnalyzer>(source);

        Assert.Equal("SNW0201", Assert.Single(diagnostics).Id);
    }

    [Theory]
    [InlineData("var cart = carts.GetAsync(id, ct).Result;")]
    [InlineData("carts.SaveAsync(null!, ct).Wait();")]
    [InlineData("var cart = carts.GetAsync(id, ct).GetAwaiter().GetResult();")]
    [InlineData("Task.WaitAll(carts.SaveAsync(null!, ct));")]
    public async Task The_same_code_outside_a_handler_is_not_reported(string statement)
    {
        var source = Scenarios.Class(
            "CartImporter(ICarts carts)",
            $"    public void Import(Guid id, CancellationToken ct)\n    {{\n        {statement}\n    }}");

        var diagnostics = await AnalyzerRun.DiagnosticsAsync<BlockingOnAsyncAnalyzer>(source);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task A_type_named_like_a_Sinew_contract_in_another_namespace_is_not_a_handler()
    {
        var source = Scenarios.Usings + """
            namespace Other
            {
                public interface ICommandHandler<TCommand, TResult> { }
            }

            namespace Shop.Orders
            {
                public sealed class NotSinew : Other.ICommandHandler<string, string>
                {
                    public void Run() => Task.Delay(1).Wait();
                }
            }
            """;

        var diagnostics = await AnalyzerRun.DiagnosticsAsync<BlockingOnAsyncAnalyzer>(source);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task A_Result_property_that_is_not_a_task_is_not_reported()
    {
        var source = Scenarios.CommandHandler("""
                public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
                {
                    var outcome = new Outcome();
                    outcome.Wait();
                    return new(new OrderReceipt(outcome.Result));
                }

                private sealed class Outcome
                {
                    public Guid Result => Guid.Empty;

                    public void Wait() { }
                }
            """);

        var diagnostics = await AnalyzerRun.DiagnosticsAsync<BlockingOnAsyncAnalyzer>(source);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task A_stream_handler_and_behavior_that_do_not_block_are_not_reported()
    {
        var source = Scenarios.Class(
            "Stage : IStreamQueryHandler<WatchCart, Cart>, IStreamBehavior<WatchCart, Cart>",
            """
                public System.Collections.Generic.IAsyncEnumerable<Cart> HandleAsync(WatchCart query, CancellationToken ct) => default!;

                public System.Collections.Generic.IAsyncEnumerable<Cart> HandleAsync(WatchCart query, Func<WatchCart, CancellationToken, System.Collections.Generic.IAsyncEnumerable<Cart>> next, CancellationToken ct) => next(query, ct);
            """);

        var diagnostics = await AnalyzerRun.DiagnosticsAsync<BlockingOnAsyncAnalyzer>(source);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task Awaiting_in_a_handler_is_not_reported()
    {
        var source = Scenarios.CommandHandler("""
                public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
                {
                    var cart = await carts.GetAsync(command.CartId, ct);
                    await Task.WhenAll(carts.SaveAsync(cart, ct), Task.Delay(1, ct));
                    return new OrderReceipt(cart.CartId);
                }
            """);

        var diagnostics = await AnalyzerRun.DiagnosticsAsync<BlockingOnAsyncAnalyzer>(source);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task Generated_code_is_not_analyzed()
    {
        var source = "// <auto-generated/>\n" + Scenarios.CommandHandler(Scenarios.BlockingHandle(
            "var cart = carts.GetAsync(command.CartId, ct).Result;" + ReturnReceipt));

        var diagnostics = await AnalyzerRun.DiagnosticsAsync<BlockingOnAsyncAnalyzer>(source);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void The_rule_is_a_warning_with_a_stable_id()
    {
        var descriptor = Assert.Single(new BlockingOnAsyncAnalyzer().SupportedDiagnostics);

        Assert.Equal("SNW0201", descriptor.Id);
        Assert.Equal(DiagnosticSeverity.Warning, descriptor.DefaultSeverity);
        Assert.True(descriptor.IsEnabledByDefault);
    }
}
