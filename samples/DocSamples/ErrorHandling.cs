using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Sinew;

namespace DocSamples.ErrorHandling;

public sealed record GatewayResponse(bool Approved, string? AuthorizationId, string? DeclineReason);

/// <summary>The payment provider. It throws <see cref="HttpRequestException"/> when it cannot be reached.</summary>
public interface IPaymentGateway
{
    ValueTask<GatewayResponse> AuthorizeAsync(Guid orderId, decimal amount, CancellationToken ct);
}

// #region authorize-payment
public sealed record AuthorizePayment(Guid OrderId, decimal Amount) : ICommand<PaymentReceipt>;

public sealed record PaymentReceipt(string AuthorizationId);

public sealed class AuthorizePaymentHandler(IPaymentGateway gateway) : ICommandHandler<AuthorizePayment, PaymentReceipt>
{
    public async ValueTask<PaymentReceipt> HandleAsync(AuthorizePayment command, CancellationToken ct)
    {
        // An HttpRequestException from the gateway is not caught: it is unexpected, and it reaches the caller unchanged
        var response = await gateway.AuthorizeAsync(command.OrderId, command.Amount, ct);

        // A declined card is an expected outcome, so it is a failure value and not a crash
        return response.Approved
            ? new PaymentReceipt(response.AuthorizationId!)
            : throw new DispatchFailedException(
                new DispatchProblem(FailureKind.Conflict, "card-declined", response.DeclineReason));
    }
}
// #endregion authorize-payment

// #region finally-hook
public sealed class PaymentAudit
{
    private readonly ConcurrentQueue<string> _entries = new();

    public IReadOnlyCollection<string> Entries => _entries;

    public void Add(string entry) => _entries.Enqueue(entry);
}

// Runs last on every dispatch. Its own failures are logged and never replace the outcome
public sealed class RecordPaymentOutcome(PaymentAudit audit) : IFinallyHandler<AuthorizePayment>
{
    public ValueTask FinallyAsync(AuthorizePayment command, Exception? exception, CancellationToken ct)
    {
        audit.Add($"{command.OrderId}:{exception?.GetType().Name ?? "none"}");
        return default;
    }
}
// #endregion finally-hook

public static class Payments
{
    // #region describe
    public static async ValueTask<string> TryAuthorizeAsync(IDispatcher dispatcher, AuthorizePayment command, CancellationToken ct)
    {
        var result = await dispatcher.TrySendAsync(command, ct);

        return result.Failure switch
        {
            null => $"Authorized {result.Value!.AuthorizationId}",
            FailureKind.Conflict => $"Declined: {result.Problem!.Detail}",     // expected: tell the shopper
            FailureKind.Shed => "Busy, try again shortly",                      // expected: the caller's deadline had passed
            _ => $"Error {result.Problem!.Code}",                               // unexpected: the details are in the log
        };
    }
    // #endregion describe

    // #region retry
    public static async ValueTask<PaymentReceipt> AuthorizeWithRetryAsync(
        IDispatcher dispatcher,
        AuthorizePayment command,
        int attempts,
        TimeSpan delay,
        TimeProvider clock,
        CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // Each call is a new dispatch: a fresh pipeline run, with every hook and behavior running again
                return await dispatcher.SendAsync(command, ct);
            }
            catch (HttpRequestException) when (attempt < attempts)
            {
                await Task.Delay(delay, clock, ct);
            }
        }
    }
    // #endregion retry
}
