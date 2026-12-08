using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Tests.Shop;

[Use(typeof(Outer<,>), Order = 1)]
[Use(typeof(Inner<,>), Order = 2)]
public sealed record RefundOrder(string OrderId) : ICommand<string>;

public sealed class RefundOrderHandler(CallLog log) : ICommandHandler<RefundOrder, string>
{
    public ValueTask<string> HandleAsync(RefundOrder command, CancellationToken ct)
    {
        log.Add("handler");
        return new("refunded:" + command.OrderId);
    }
}

public sealed class Outer<TMessage, TResult>(CallLog log) : IBehavior<TMessage, TResult>
    where TMessage : IMessage
{
    public async ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct)
    {
        log.Add("outer:before");
        var result = await next.InvokeAsync(message, ct);
        log.Add("outer:after");
        return result;
    }
}

public sealed class Inner<TMessage, TResult>(CallLog log) : IBehavior<TMessage, TResult>
    where TMessage : IMessage
{
    public async ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct)
    {
        log.Add("inner:before");
        var result = await next.InvokeAsync(message, ct);
        log.Add("inner:after");
        return result;
    }
}
