using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

/// <summary>Where a receiver of the consumer host is in its life.</summary>
public enum ReceiverState
{
    /// <summary>The receiver is being created for the first time.</summary>
    Starting,

    /// <summary>The receiver is delivering.</summary>
    Running,

    /// <summary>The delivery loop died and the host is waiting to replace it, or replacing it. Nothing is delivered meanwhile.</summary>
    Restarting,

    /// <summary>The host stopped the receiver.</summary>
    Stopped,

    /// <summary>The handlers kept failing, so the host stopped receiving for a while (<see cref="SubscriptionOptions.CircuitBreaker"/>).</summary>
    Paused,
}

/// <summary>What the host knows about the receiver of one consumer.</summary>
/// <param name="Consumer">The consumer name.</param>
/// <param name="State">Where the receiver is.</param>
/// <param name="Restarts">How many times the host replaced it since the host started.</param>
/// <param name="LastFaultAt">When its delivery loop last died, on the host's clock.</param>
/// <param name="LastFault">The type and message of the exception that last killed it.</param>
public readonly record struct ReceiverStatus(string Consumer, ReceiverState State, int Restarts, DateTimeOffset? LastFaultAt, string? LastFault);

/// <summary>
/// The state of this host's receivers, for health checks and gauges. Registered by <c>UseHost()</c>; empty where receivers do not run.
/// </summary>
public sealed class ReceiverMonitor
{
    private readonly ConcurrentDictionary<string, ReceiverStatus> _statuses = new(StringComparer.Ordinal);

    internal ReceiverMonitor(MessagingTelemetry telemetry) => telemetry.ObserveReceivers(Snapshot);

    /// <summary>The receivers of this host, in no particular order.</summary>
    /// <returns>One status per consumer.</returns>
    public IReadOnlyList<ReceiverStatus> Snapshot() => [.. _statuses.Values];

    internal void Set(ReceiverStatus status) => _statuses[status.Consumer] = status;
}

/// <summary>
/// Reports whether this host's receivers are delivering. Register with <c>AddCheck&lt;ReceiversHealthCheck&gt;</c>.
/// </summary>
public sealed class ReceiversHealthCheck : IHealthCheck
{
    private readonly ReceiverMonitor _monitor;

    /// <summary>Creates the check.</summary>
    /// <param name="monitor">The monitor of this host.</param>
    public ReceiversHealthCheck(ReceiverMonitor monitor)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        _monitor = monitor;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Unhealthy: a receiver is waiting to be replaced after its delivery loop died, so its consumer receives nothing. Degraded: a
    /// circuit breaker paused a receiver because its handlers kept failing; restarting the process would not help. Healthy
    /// otherwise, including after a restart: the data lists restarts per consumer. A receiver that does not implement
    /// <see cref="IFaultReportingReceiver"/> cannot report that it died, so this check cannot see it.
    /// </remarks>
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var statuses = _monitor.Snapshot();
        var data = statuses.ToDictionary(s => s.Consumer, s => (object)$"{s.State}, {s.Restarts} restarts", StringComparer.Ordinal);
        var down = statuses.Where(s => s.State == ReceiverState.Restarting).Select(s => s.Consumer).Order(StringComparer.Ordinal).ToArray();
        var paused = statuses.Where(s => s.State == ReceiverState.Paused).Select(s => s.Consumer).Order(StringComparer.Ordinal).ToArray();
        return Task.FromResult(down.Length > 0
            ? HealthCheckResult.Unhealthy($"No messages are received for: {string.Join(", ", down)}. The receiver is being replaced after a fault.", data: data)
            : paused.Length > 0
            ? HealthCheckResult.Degraded($"Receiving is paused for: {string.Join(", ", paused)}. Its handlers kept failing; it is tried again after the break duration.", data: data)
            : HealthCheckResult.Healthy($"{statuses.Count} receivers.", data));
    }
}

/// <summary>
/// Runs the receiver of one subscription and replaces it, after a growing wait, when its delivery loop dies. The first start still
/// fails the host: a missing queue or wrong credentials is a configuration error, and retrying it would hide it. Only a receiver that
/// was running and then died is replaced. It also stops the receiver for a while when the subscription's circuit breaker opens.
/// </summary>
internal sealed class SupervisedReceiver(
    string consumer,
    Func<CancellationToken, ValueTask<IReceiver>> create,
    MessagingHostOptions options,
    ReceiverMonitor monitor,
    MessagingTelemetry telemetry,
    TimeProvider time,
    ILogger? logger,
    CircuitBreaker? breaker = null) : IDisposable, IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private IReceiver? _current;
    private Task? _supervisor;
    private int _restarts;
    private DateTimeOffset? _lastFaultAt;
    private string? _lastFault;

    public void Dispose() => _stop.Dispose();

    /// <summary>Stops and disposes a receiver that still runs, with no wait for its handlers. A failure is logged, so the rest of the host is still disposed.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync(new DrainOptions(TimeSpan.Zero, RetryUnfinished: true), CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The receiver was disposed all the same, and an exception here would hide why the host failed to start.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (logger is not null)
            {
                ReceiverLog.DisposeFailed(logger, ex, consumer);
            }
        }
    }

    public string Consumer => consumer;

    /// <summary>The backlog the current receiver reports, or null when it cannot report one or is being replaced.</summary>
    public ValueTask<long?> GetBacklogAsync(CancellationToken ct) =>
        _current is IBacklogReportingReceiver reporting ? reporting.GetBacklogAsync(ct) : new ValueTask<long?>((long?)null);

    public async ValueTask StartAsync(CancellationToken ct)
    {
        Report(ReceiverState.Starting);
        _current = await create(ct).ConfigureAwait(false);
        await _current.StartAsync(ct).ConfigureAwait(false);
        Report(ReceiverState.Running);

        // Without a fault to report or a breaker that can open there is nothing to wait on, so the receiver is left to run.
        if (_current is IFaultReportingReceiver || breaker is not null)
        {
            _supervisor = Task.Run(() => SuperviseAsync(_stop.Token), CancellationToken.None);
        }
    }

    public async ValueTask StopAsync(DrainOptions drain, CancellationToken ct)
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_supervisor is not null)
        {
            await _supervisor.ConfigureAwait(false);
        }

        var receiver = Interlocked.Exchange(ref _current, null);
        try
        {
            if (receiver is not null)
            {
                await StopAndDisposeAsync(receiver, drain, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            Report(ReceiverState.Stopped);
        }
    }

    // A stop that ran out of time or failed must still dispose the receiver: disposing is what cancels the handlers still running, and a
    // second stop finds no receiver, because it was taken out above.
    private static async Task StopAndDisposeAsync(IReceiver receiver, DrainOptions drain, CancellationToken ct)
    {
        var stopped = false;
        try
        {
            await receiver.StopAsync(drain, ct).ConfigureAwait(false);
            stopped = true;
        }
        finally
        {
            if (stopped)
            {
                await receiver.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                await DisposeQuietlyAsync(receiver).ConfigureAwait(false);
            }
        }
    }

    private async Task SuperviseAsync(CancellationToken stop)
    {
        var delay = options.ReceiverRestartMinDelay;
        var runningSince = time.GetUtcNow();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var faulted = (_current as IFaultReportingReceiver)?.Faulted;
                if (faulted is null && breaker is null)
                {
                    return;
                }

                if (faulted is null || await FirstAsync(faulted, breaker, stop).ConfigureAwait(false) != faulted)
                {
                    await PauseAsync(breaker!, stop).ConfigureAwait(false);
                    continue;
                }

                var fault = await faulted.ConfigureAwait(false);
                _lastFaultAt = time.GetUtcNow();
                _lastFault = $"{fault.GetType().Name}: {fault.Message}";
                if (_lastFaultAt - runningSince >= options.ReceiverHealthyAfter)
                {
                    delay = options.ReceiverRestartMinDelay;
                }

                Report(ReceiverState.Restarting);
                if (logger is not null)
                {
                    ReceiverLog.Faulted(logger, fault, consumer, delay);
                }

                await DisposeFaultedAsync().ConfigureAwait(false);

                // Retries until a receiver runs again or the host stops. Each failed attempt waits longer, so an outage that lasts
                // does not turn into a request storm against a broker that is already struggling.
                while (!await TryReplaceAsync(delay, stop).ConfigureAwait(false))
                {
                    delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, options.ReceiverRestartMaxDelay.Ticks));
                }

                runningSince = time.GetUtcNow();
                _restarts++;
                telemetry.ReceiverRestarted(consumer);
                Report(ReceiverState.Running);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, options.ReceiverRestartMaxDelay.Ticks));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Stopping is the normal end of supervision.
        }
#pragma warning disable CA1031 // Anything else ends supervision for good. It is logged here because StopAsync, which awaits this task, must still stop and dispose the receiver.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (logger is not null)
            {
                ReceiverLog.SupervisionFailed(logger, ex, consumer);
            }
        }
    }

    private static async Task<Task> FirstAsync(Task<Exception> faulted, CircuitBreaker? breaker, CancellationToken stop) =>
        breaker is null
            ? await Task.WhenAny(faulted).WaitAsync(stop).ConfigureAwait(false)
            : await Task.WhenAny(faulted, breaker.Opened).WaitAsync(stop).ConfigureAwait(false);

    // Stopping the receiver, not holding its messages, keeps them in the broker: a held message would lose its lease and an attempt.
    private async Task PauseAsync(CircuitBreaker breaker, CancellationToken stop)
    {
        await breaker.Opened.WaitAsync(stop).ConfigureAwait(false);
        Report(ReceiverState.Paused);
        telemetry.ReceiverPaused(consumer);
        if (logger is not null)
        {
            ReceiverLog.Paused(logger, consumer, breaker.BreakDuration);
        }

        // Not cancelled by a host stop: it ends within the shutdown timeout, and a stop waits that long for handlers anyway.
        await StopCurrentAsync().ConfigureAwait(false);
        await Task.Delay(breaker.BreakDuration, time, stop).ConfigureAwait(false);
        breaker.BeginTrial();
        var delay = TimeSpan.Zero;
        while (!await TryReplaceAsync(delay, stop).ConfigureAwait(false))
        {
            Report(ReceiverState.Restarting);
            delay = delay == TimeSpan.Zero
                ? options.ReceiverRestartMinDelay
                : TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, options.ReceiverRestartMaxDelay.Ticks));
        }

        Report(ReceiverState.Running);
        if (logger is not null)
        {
            ReceiverLog.Resumed(logger, consumer);
        }
    }

    private async Task StopCurrentAsync()
    {
        if (Interlocked.Exchange(ref _current, null) is not { } receiver)
        {
            return;
        }

        try
        {
            await StopAndDisposeAsync(receiver, new DrainOptions(options.ShutdownTimeout, RetryUnfinished: true), CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The receiver was disposed all the same, and the pause must go on.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (logger is not null)
            {
                ReceiverLog.DisposeFailed(logger, ex, consumer);
            }
        }
    }

    private async Task DisposeFaultedAsync()
    {
        var dead = Interlocked.Exchange(ref _current, null);
        if (dead is null)
        {
            return;
        }

        try
        {
            await dead.DisposeAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The receiver is already dead; a failure to clean it up must not stop its replacement.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (logger is not null)
            {
                ReceiverLog.DisposeFailed(logger, ex, consumer);
            }
        }
    }

    private async Task<bool> TryReplaceAsync(TimeSpan delay, CancellationToken stop)
    {
        await Task.Delay(delay, time, stop).ConfigureAwait(false);
        IReceiver? receiver = null;
        try
        {
            receiver = await create(stop).ConfigureAwait(false);
            await receiver.StartAsync(stop).ConfigureAwait(false);
            _current = receiver;
            return true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            await DisposeQuietlyAsync(receiver).ConfigureAwait(false);
            throw;
        }
#pragma warning disable CA1031 // A failed replacement is retried after a longer wait; the broker may still be down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            await DisposeQuietlyAsync(receiver).ConfigureAwait(false);
            if (logger is not null)
            {
                ReceiverLog.RestartFailed(logger, ex, consumer);
            }

            return false;
        }
    }

    private static async Task DisposeQuietlyAsync(IReceiver? receiver)
    {
        if (receiver is null)
        {
            return;
        }

        try
        {
            await receiver.DisposeAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Cleanup of a receiver that never ran.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private void Report(ReceiverState state) => monitor.Set(new ReceiverStatus(consumer, state, _restarts, _lastFaultAt, _lastFault));
}

internal static partial class ReceiverLog
{
    [LoggerMessage(EventId = 324, Level = LogLevel.Warning, Message = "Deliveries of consumer {Consumer} kept failing. Its circuit breaker pauses receiving for {Duration}.")]
    public static partial void Paused(ILogger logger, string consumer, TimeSpan duration);

    [LoggerMessage(EventId = 325, Level = LogLevel.Information, Message = "Consumer {Consumer} receives again after a pause of its circuit breaker.")]
    public static partial void Resumed(ILogger logger, string consumer);

    [LoggerMessage(EventId = 320, Level = LogLevel.Error, Message = "The receiver of consumer {Consumer} stopped delivering. It is replaced in {Delay}.")]
    public static partial void Faulted(ILogger logger, Exception exception, string consumer, TimeSpan delay);

    [LoggerMessage(EventId = 321, Level = LogLevel.Warning, Message = "Replacing the receiver of consumer {Consumer} failed; it is tried again after a longer wait.")]
    public static partial void RestartFailed(ILogger logger, Exception exception, string consumer);

    [LoggerMessage(EventId = 323, Level = LogLevel.Error, Message = "Supervision of the receiver of consumer {Consumer} ended with an error. The receiver is no longer replaced if its delivery loop dies.")]
    public static partial void SupervisionFailed(ILogger logger, Exception exception, string consumer);

    [LoggerMessage(EventId = 322, Level = LogLevel.Warning, Message = "Stopping or disposing the receiver of consumer {Consumer} failed.")]
    public static partial void DisposeFailed(ILogger logger, Exception exception, string consumer);
}
