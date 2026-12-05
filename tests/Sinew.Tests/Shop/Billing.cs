using System;
using System.Threading;
using System.Threading.Tasks;

[assembly: Sinew.ApplyBehavior(typeof(Sinew.Tests.Shop.Billing.ResultOnly<,>), Order = 10, Namespace = "Sinew.Tests.Shop.Billing")]

namespace Sinew.Tests.Shop.Billing;

public sealed record ChargeCard(string Token) : ICommand<string>;

public sealed class ChargeCardHandler(CallLog log) : ICommandHandler<ChargeCard, string>
{
    public ValueTask<string> HandleAsync(ChargeCard command, CancellationToken ct)
    {
        log.Add("handler");
        return command.Token == "boom"
            ? throw new InvalidOperationException("Card processor is down.")
            : new("charged:" + command.Token);
    }
}

public sealed record VoidCharge(string Token) : ICommand;

public sealed class VoidChargeHandler(CallLog log) : ICommandHandler<VoidCharge>
{
    public ValueTask HandleAsync(VoidCharge command, CancellationToken ct)
    {
        log.Add("handler");
        return default;
    }
}

/// <summary>Applies by convention to routes in the Billing namespace whose message is a command with a result.</summary>
public sealed class ResultOnly<TMessage, TResult>(CallLog log) : IBehavior<TMessage, TResult>
    where TMessage : ICommand<TResult>
{
    public async ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct)
    {
        log.Add("result-only");
        return await next.InvokeAsync(message, ct);
    }
}
