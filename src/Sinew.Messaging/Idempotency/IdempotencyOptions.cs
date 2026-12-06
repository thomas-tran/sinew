using System;

namespace Sinew.Messaging;

/// <summary>Settings for <see cref="IdempotentExecutor"/>.</summary>
public sealed class IdempotencyOptions
{
    /// <summary>
    /// How long a receipt is kept after the work commits, measured on the store clock. A repeat inside the window gets the stored
    /// result; after it the key runs again. Default 24 hours.
    /// </summary>
    public TimeSpan DefaultWindow { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// How long a duplicate waits for the first request with the same key to finish before it gives up with
    /// <see cref="IdempotencyStatus.InProgress"/>. Default 10 seconds. Applies only when the executor owns the transaction.
    /// </summary>
    public TimeSpan ConcurrentWait { get; set; } = TimeSpan.FromSeconds(10);
}
