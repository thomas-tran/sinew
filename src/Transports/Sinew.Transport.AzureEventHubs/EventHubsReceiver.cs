using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using Sinew.Messaging;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>
/// Reads one consumer group: a <see cref="PartitionPump"/> per partition this instance owns, and one loop that saves their positions and
/// notices when the client stopped reading.
/// </summary>
internal sealed class EventHubsReceiver : IFaultReportingReceiver, IBacklogReportingReceiver, IPartitionListener
{
    // How long a stop waits for the network after the handlers are done. Partitions that could not be given up expire by themselves.
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(10);

    private readonly ConsumerContext _context;
    private readonly IPartitionSource _source;
    private readonly EventHubProducerClient _hub;
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource<Exception> _faulted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Protects _pumps and _stop.
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PartitionPump> _pumps = new(StringComparer.Ordinal);
    private Task? _stop;
    private Task _watch = Task.CompletedTask;
    private int _started;
    private volatile bool _givingUp;

    public EventHubsReceiver(ConsumerContext context, Func<IPartitionListener, IPartitionSource> createSource, EventHubProducerClient hub)
    {
        _context = context;
        _hub = hub;
        _source = createSource(this);
    }

    public Task<Exception> Faulted => _faulted.Task;

    public async ValueTask StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            throw new InvalidOperationException("The receiver is already started.");
        }

        try
        {
            await _source.StartAsync(ct).ConfigureAwait(false);
        }
        catch (AggregateException ex) when (EventHubsEntities.ConsumerGroupError(_context.Hub, _context.ConsumerGroup, ex) is { } error)
        {
            throw error;
        }

        _watch = Task.Run(() => WatchAsync(_stopping.Token), CancellationToken.None);
    }

    public async ValueTask StopAsync(DrainOptions drain, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(drain);
        if (Volatile.Read(ref _started) == 0)
        {
            return;
        }

        Task stop;
        lock (_gate)
        {
            if (_stop is null)
            {
                // Before this call returns, so a slot that becomes free from here on starts nothing.
                foreach (var pump in _pumps.Values)
                {
                    pump.StartNoMore();
                }

                _stop = Task.Run(() => StopCoreAsync(drain.Timeout, ct), CancellationToken.None);
            }

            stop = _stop;
        }

        await stop.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    public async ValueTask DisposeAsync() => await StopAsync(new DrainOptions(TimeSpan.Zero), CancellationToken.None).ConfigureAwait(false);

    public async ValueTask<long?> GetBacklogAsync(CancellationToken ct)
    {
        var backlog = 0L;
        foreach (var pump in Pumps())
        {
            // Nothing arrived yet, so the partition has nothing after the checkpoint, or it is about to arrive.
            if (pump.Progress() is not { } progress)
            {
                continue;
            }

            var properties = await _hub.GetPartitionPropertiesAsync(pump.Partition, ct).ConfigureAwait(false);
            backlog += Math.Max(0, properties.LastEnqueuedSequenceNumber - progress.SequenceNumber) + progress.Waiting;
        }

        return backlog;
    }

    PartitionPump IPartitionListener.Open(string partition)
    {
        var pump = new PartitionPump(_context, partition, ex => Fault("delivering events failed", ex));
        PartitionPump? replaced;
        bool stopping;
        lock (_gate)
        {
            _pumps.Remove(partition, out replaced);
            _pumps.Add(partition, pump);
            stopping = _stop is not null;
        }

        // The partition is read again from its checkpoint, so what the earlier pump still does is repeated by this one.
        if (replaced is not null)
        {
            _ = LoseAsync(replaced);
        }

        // Assigned while the receiver stops: the events stay for the next owner.
        if (stopping)
        {
            _ = pump.StopDispatchingAsync();
        }

        return pump;
    }

    async Task IPartitionListener.CloseAsync(PartitionPump pump)
    {
        // A stop has drained the pump and saved its position, and closes it itself.
        if (_givingUp)
        {
            return;
        }

        lock (_gate)
        {
            if (_pumps.TryGetValue(pump.Partition, out var current) && ReferenceEquals(current, pump))
            {
                _pumps.Remove(pump.Partition);
            }
        }

        await LoseAsync(pump).ConfigureAwait(false);
    }

    void IPartitionListener.Failed(Exception exception, string? partition, string operation)
    {
        if (_stopping.IsCancellationRequested)
        {
            return;
        }

        EventHubsLog.ReceiveFailed(_context.Logger, exception, _context.Entity, partition ?? "(any)", operation);
        if (IsPermanent(exception))
        {
            Fault("the event hub, the consumer group or the checkpoint container is missing, or access to it was refused", exception);
        }
    }

    private async Task LoseAsync(PartitionPump pump)
    {
        var running = await pump.CloseAsync().ConfigureAwait(false);
        if (running > 0)
        {
            _context.Telemetry.LeaseLost(_context.Hub);
            EventHubsLog.PartitionLost(_context.Logger, _context.Entity, pump.Partition, running);
        }
    }

    private PartitionPump[] Pumps()
    {
        lock (_gate)
        {
            return [.. _pumps.Values];
        }
    }

    private async Task StopCoreAsync(TimeSpan timeout, CancellationToken ct)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _watch.ConfigureAwait(false);
        var pumps = Pumps();
        await Task.WhenAll(pumps.Select(p => p.StopDispatchingAsync())).ConfigureAwait(false);
        try
        {
            // The partitions stay assigned to this instance until here, so nobody else gets the events that are being finished.
            await Task.WhenAll(pumps.Select(p => p.DrainedAsync())).WaitAsync(timeout, _context.Time, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            await Task.WhenAll(pumps.Select(p => p.CancelHandlersAsync())).ConfigureAwait(false);
        }

        using var closing = new CancellationTokenSource(CloseTimeout, _context.Time);
        await SavePositionsAsync(pumps, closing.Token).ConfigureAwait(false);
        _givingUp = true;
        await StopSourceAsync(closing.Token).ConfigureAwait(false);
        await Task.WhenAll(Pumps().Select(p => p.CloseAsync())).ConfigureAwait(false);
    }

    private async Task StopSourceAsync(CancellationToken ct)
    {
        try
        {
            // The token is not passed on: a cancelled stop leaves the SDK's processor running.
            await _source.StopAsync(CancellationToken.None).WaitAsync(ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The client reports here what ended its loop, or that the network is gone. Neither may fail a shutdown or a replacement.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            EventHubsLog.StopFailed(_context.Logger, ex, _context.Entity);
        }
    }

    private async Task WatchAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(_context.Options.CheckpointInterval, _context.Time);
        try
        {
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                await SavePositionsAsync(Pumps(), stop).ConfigureAwait(false);
                if (!_source.IsRunning)
                {
                    Fault("the client stopped reading", null);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Stopping is the normal end of the loop.
        }
    }

    private Task SavePositionsAsync(PartitionPump[] pumps, CancellationToken ct) => Task.WhenAll(pumps.Select(p => SavePositionAsync(p, ct)));

    private async Task SavePositionAsync(PartitionPump pump, CancellationToken ct)
    {
        if (pump.UnsavedPosition() is not { } position)
        {
            return;
        }

        try
        {
            await _source.SaveCheckpointAsync(pump.Partition, position, ct).ConfigureAwait(false);
            pump.Saved(position);
        }
        catch (OperationCanceledException) when (ct == _stopping.Token && ct.IsCancellationRequested)
        {
            // The stop saves the position itself, after the handlers finished.
        }
#pragma warning disable CA1031 // A checkpoint that is not saved only repeats events, so delivery goes on and the next interval tries again.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            EventHubsLog.CheckpointFailed(_context.Logger, ex, _context.Entity, pump.Partition);
        }
    }

    private void Fault(string reason, Exception? exception)
    {
        if (!_stopping.IsCancellationRequested
            && _faulted.TrySetResult(new InvalidOperationException($"The Event Hubs consumer of '{_context.Entity}' stopped: {reason}.", exception)))
        {
            EventHubsLog.ConsumerFaulted(_context.Logger, _context.Entity, reason);
        }
    }

    private static bool IsPermanent(Exception? exception) => exception switch
    {
        null => false,
        UnauthorizedAccessException => true,
        EventHubsException { Reason: EventHubsException.FailureReason.ResourceNotFound } => true,
        RequestFailedException { Status: 401 or 403 or 404 } => true,
        _ => IsPermanent(exception.InnerException),
    };
}
