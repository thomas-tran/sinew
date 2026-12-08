using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Tests.Shop;

/// <summary>Lets a test know the handler is running and stop it from outside, without sleeping.</summary>
public sealed class CartSignal
{
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Started => _started.Task;

    public void MarkStarted() => _started.TrySetResult();
}

/// <summary>A command whose handler waits until the caller cancels, so cleanup after cancellation can be observed.</summary>
public sealed record AbandonCart(string CartId) : ICommand;

public sealed class AbandonCartHandler(CartSignal signal) : ICommandHandler<AbandonCart>
{
    public async ValueTask HandleAsync(AbandonCart command, CancellationToken ct)
    {
        signal.MarkStarted();
        await new TaskCompletionSource().Task.WaitAsync(ct);
    }
}

public sealed class AbandonCartCleanup(CallLog log) : IFinallyHandler<AbandonCart>
{
    public ValueTask FinallyAsync(AbandonCart message, Exception? exception, CancellationToken ct)
    {
        log.Add($"cleanup:cancelled-exception={exception is OperationCanceledException}:token-cancelled={ct.IsCancellationRequested}");
        return default;
    }
}
