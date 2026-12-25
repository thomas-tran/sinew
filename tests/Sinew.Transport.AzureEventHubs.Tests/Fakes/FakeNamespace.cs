using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Primitives;
using Azure.Messaging.EventHubs.Processor;
using Azure.Messaging.EventHubs.Producer;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace Sinew.Transport.AzureEventHubs.Tests.Fakes;

/// <summary>Event hubs in memory: partitions are append-only lists, and a consumer group is a set of saved checkpoints.</summary>
internal sealed class FakeNamespace(TimeProvider time)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, FakeHub> _hubs = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Hub, string Group, string Partition), long> _checkpoints = [];

    /// <summary>Creates every hub and consumer group on first use, for tests that do not name them up front.</summary>
    public bool CreateOnUse { get; init; }

    public int DefaultPartitions { get; init; } = 1;

    /// <summary>When set, the next sends fail with it.</summary>
    public Func<IReadOnlyList<EventData>, Exception?>? FailSend { get; set; }

    /// <summary>When set, opening a batch for a partition key fails with it.</summary>
    public Func<string?, Exception?>? FailOpen { get; set; }

    /// <summary>When set, saving a checkpoint fails with it.</summary>
    public Exception? FailCheckpoint { get; set; }

    public int CheckpointAttempts { get; private set; }

    /// <summary>The batches as sent, with their partition key.</summary>
    public List<(string Hub, string? Key, string[] MessageIds)> Batches { get; } = [];

    public FakeHub AddHub(string name, int partitions = 1, params string[] consumerGroups)
    {
        lock (_gate)
        {
            var hub = new FakeHub(name, partitions, consumerGroups);
            _hubs.Add(name, hub);
            return hub;
        }
    }

    public FakeHub Hub(string name)
    {
        lock (_gate)
        {
            if (_hubs.TryGetValue(name, out var hub))
            {
                return hub;
            }

            if (!CreateOnUse)
            {
                throw new EventHubsException(false, name, "The messaging entity could not be found.", EventHubsException.FailureReason.ResourceNotFound);
            }

            return _hubs[name] = new FakeHub(name, DefaultPartitions, []);
        }
    }

    public void RequireGroup(string hub, string group)
    {
        if (!CreateOnUse && !Hub(hub).ConsumerGroups.Contains(group))
        {
            throw new EventHubsException(false, hub, "The consumer group could not be found.", EventHubsException.FailureReason.ResourceNotFound);
        }
    }

    /// <summary>The sequence number saved for a partition, or null.</summary>
    public long? Checkpoint(string hub, string group, string partition = "0")
    {
        lock (_gate)
        {
            return _checkpoints.TryGetValue((hub, group, partition), out var saved) ? saved : null;
        }
    }

    public void SaveCheckpoint(string hub, string group, string partition, long sequenceNumber)
    {
        lock (_gate)
        {
            CheckpointAttempts++;
            if (FailCheckpoint is { } failure)
            {
                throw failure;
            }

            _checkpoints[(hub, group, partition)] = sequenceNumber;
        }
    }

    public void Append(string hub, string? partitionKey, IReadOnlyList<EventData> events)
    {
        if (FailSend?.Invoke(events) is { } failure)
        {
            throw failure;
        }

        lock (_gate)
        {
            Batches.Add((hub, partitionKey, events.Select(e => e.MessageId).ToArray()));
        }

        Hub(hub).Append(partitionKey, events, time.GetUtcNow());
    }
}

internal sealed class FakeHub(string name, int partitions, IEnumerable<string> consumerGroups)
{
    private readonly Lock _gate = new();
    private readonly List<EventData>[] _partitions = Enumerable.Range(0, partitions).Select(_ => new List<EventData>()).ToArray();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _next;

    public string Name { get; } = name;

    public HashSet<string> ConsumerGroups { get; } = new(consumerGroups, StringComparer.Ordinal);

    public string[] PartitionIds => Enumerable.Range(0, _partitions.Length).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();

    public void Append(string? partitionKey, IEnumerable<EventData> events, DateTimeOffset now)
    {
        lock (_gate)
        {
            var partition = partitionKey is null
                ? _next++ % _partitions.Length
                : (int)((uint)StringComparer.Ordinal.GetHashCode(partitionKey) % (uint)_partitions.Length);
            foreach (var sent in events)
            {
                _partitions[partition].Add(Received(sent, partitionKey, _partitions[partition].Count, now));
            }

            var changed = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            changed.SetResult();
        }
    }

    public long Count(string partition)
    {
        lock (_gate)
        {
            return List(partition).Count;
        }
    }

    public async Task<List<EventData>> ReadAsync(string partition, long from, int max, CancellationToken ct)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                var events = List(partition);
                if (events.Count > from)
                {
                    return events.Skip((int)from).Take(max).ToList();
                }

                changed = _changed.Task;
            }

            await changed.WaitAsync(ct);
        }
    }

    private List<EventData> List(string partition) => _partitions[int.Parse(partition, System.Globalization.CultureInfo.InvariantCulture)];

    private static EventData Received(EventData sent, string? partitionKey, long sequenceNumber, DateTimeOffset now)
    {
        var received = EventHubsModelFactory.EventData(
            BinaryData.FromBytes(ReadOnlyMemory<byte>.Empty), new Dictionary<string, object>(sent.Properties), new Dictionary<string, object>(), partitionKey, sequenceNumber,
            (sequenceNumber * 100).ToString(System.Globalization.CultureInfo.InvariantCulture), now);
        var source = sent.GetRawAmqpMessage();
        var target = received.GetRawAmqpMessage();
        target.Body = source.Body;
        target.Properties.MessageId = source.Properties.MessageId;
        target.Properties.CorrelationId = source.Properties.CorrelationId;
        target.Properties.ContentType = source.Properties.ContentType;
        target.Properties.Subject = source.Properties.Subject;
        return received;
    }
}

internal sealed class FakeConnector(FakeNamespace ns, AzureEventHubsOptions options, FakeContainer? container) : IEventHubsConnector
{
    public List<FakeProducer> Producers { get; } = [];

    public List<FakeSource> Sources { get; } = [];

    public BlobContainerClient? Checkpoints => container;

    /// <summary>What opening a consumer group fails with although the group exists.</summary>
    public Exception? FailReader { get; set; }

    public EventHubProducerClient CreateProducer(string hub)
    {
        var producer = new FakeProducer(ns, hub);
        Producers.Add(producer);
        return producer;
    }

    public PartitionReceiver CreateReader(string hub, string consumerGroup, string partition) => new FakeReader(ns, hub, consumerGroup, FailReader);

    public IPartitionSource CreateSource(string hub, string consumerGroup, IPartitionListener listener)
    {
        var source = new FakeSource(ns, hub, consumerGroup, options.StartFrom, listener);
        Sources.Add(source);
        return source;
    }
}

internal sealed class FakeProducer(FakeNamespace ns, string hub) : EventHubProducerClient
{
    // The size of one batch in payload bytes, as the service limits it.
    public const int BatchBytes = 1024 * 1024;

    private readonly Dictionary<EventDataBatch, (string? Key, List<EventData> Events)> _open = new(ReferenceEqualityComparer.Instance);

    public bool Disposed { get; private set; }

    public override Task<EventHubProperties> GetEventHubPropertiesAsync(CancellationToken cancellationToken = default)
    {
        var found = ns.Hub(hub);
        return Task.FromResult(EventHubsModelFactory.EventHubProperties(found.Name, DateTimeOffset.UnixEpoch, found.PartitionIds));
    }

    public override Task<PartitionProperties> GetPartitionPropertiesAsync(string partitionId, CancellationToken cancellationToken = default)
    {
        var count = ns.Hub(hub).Count(partitionId);
        return Task.FromResult(EventHubsModelFactory.PartitionProperties(hub, partitionId, count == 0, 0, count - 1, "0", DateTimeOffset.UnixEpoch));
    }

    public override ValueTask<EventDataBatch> CreateBatchAsync(CreateBatchOptions options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ns.FailOpen?.Invoke(options.PartitionKey) is { } failure)
        {
            throw failure;
        }

        var events = new List<EventData>();
        var size = 0L;
        var batch = EventHubsModelFactory.EventDataBatch(0, events, options, e =>
        {
            var length = e.EventBody.ToMemory().Length;
            if (size + length > BatchBytes)
            {
                return false;
            }

            size += length;
            return true;
        });
        _open[batch] = (options.PartitionKey, events);
        return new(batch);
    }

    public override Task SendAsync(EventDataBatch eventBatch, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (key, events) = _open[eventBatch];
        ns.Append(hub, key, events);
        return Task.CompletedTask;
    }

    // Disposing the base class closes it.
    public override Task CloseAsync(CancellationToken cancellationToken = default)
    {
        Disposed = true;
        return Task.CompletedTask;
    }
}

internal sealed class FakeReader(FakeNamespace ns, string hub, string group, Exception? failure) : PartitionReceiver
{
    public override Task<IEnumerable<EventData>> ReceiveBatchAsync(int maximumEventCount, TimeSpan maximumWaitTime, CancellationToken cancellationToken = default)
    {
        ns.RequireGroup(hub, group);
        return failure is null ? Task.FromResult<IEnumerable<EventData>>([]) : Task.FromException<IEnumerable<EventData>>(failure);
    }

    public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

internal sealed class FakeContainer(bool exists = true) : BlobContainerClient
{
    public bool Present { get; private set; } = exists;

    public override string Name => "checkpoints";

    public override Task<Response<bool>> ExistsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Response.FromValue(Present, null!));

    public override Task<Response<BlobContainerInfo>> CreateIfNotExistsAsync(
        PublicAccessType publicAccessType = PublicAccessType.None, IDictionary<string, string>? metadata = null,
        BlobContainerEncryptionScopeOptions? encryptionScopeOptions = null, CancellationToken cancellationToken = default) => Create();

    public override Task<Response<BlobContainerInfo>> CreateIfNotExistsAsync(
        PublicAccessType publicAccessType, IDictionary<string, string>? metadata, CancellationToken cancellationToken) => Create();

    private Task<Response<BlobContainerInfo>> Create()
    {
        Present = true;
        return Task.FromResult(Response.FromValue(BlobsModelFactory.BlobContainerInfo(default, default), null!));
    }
}

/// <summary>Owns every partition of a hub, as the SDK's processor does when it is the only instance.</summary>
internal sealed class FakeSource(FakeNamespace ns, string hub, string group, EventHubsStartPosition startFrom, IPartitionListener listener) : IPartitionSource
{
    private readonly Dictionary<string, (CancellationTokenSource Stop, Task Loop, PartitionPump Pump)> _partitions = [];

    public bool IsRunning { get; private set; }

    public bool Stopped { get; private set; }

    public Exception? FailStop { get; set; }

    public Task StartAsync(CancellationToken ct)
    {
        IsRunning = true;
        foreach (var partition in ns.Hub(hub).PartitionIds)
        {
            Assign(partition);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        foreach (var partition in _partitions.Keys.ToArray())
        {
            await TakeAwayAsync(partition);
        }

        IsRunning = false;
        Stopped = true;
        if (FailStop is { } failure)
        {
            throw failure;
        }
    }

    public Task SaveCheckpointAsync(string partition, CheckpointPosition position, CancellationToken ct)
    {
        ns.SaveCheckpoint(hub, group, partition, position.SequenceNumber);
        return Task.CompletedTask;
    }

    /// <summary>Reads a partition from its checkpoint, as after a load balancing cycle assigned it.</summary>
    public void Assign(string partition)
    {
        var from = ns.Checkpoint(hub, group, partition) is { } saved ? saved + 1 : startFrom == EventHubsStartPosition.Latest ? ns.Hub(hub).Count(partition) : 0;
        var stop = new CancellationTokenSource();
        var pump = listener.Open(partition);
        _partitions[partition] = (stop, Task.Run(() => ReadAsync(partition, from, pump, stop.Token)), pump);
    }

    /// <summary>What the processor does when another instance claims the partition.</summary>
    public async Task TakeAwayAsync(string partition)
    {
        var (stop, loop, pump) = _partitions[partition];
        _partitions.Remove(partition);
        await stop.CancelAsync();
        await loop;
        await listener.CloseAsync(pump);
        stop.Dispose();
    }

    /// <summary>What the processor does when its own loop dies: it stops running and nobody is told.</summary>
    public void Crash() => IsRunning = false;

    public void Report(Exception exception) => listener.Failed(exception, null, "load balancing");

    private async Task ReadAsync(string partition, long next, PartitionPump pump, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var events = await ns.Hub(hub).ReadAsync(partition, next, 10, ct);
                await pump.AcceptAsync(events, ct);
                next += events.Count;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }
}
