using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;

namespace Sinew.Transport.AzureServiceBus.Tests.Fakes;

/// <summary>
/// An in-memory stand-in for a Service Bus namespace, behind the SDK's own mockable client types. It models what the adapter relies
/// on: peek-lock with a delivery count, lock loss, scheduled enqueue time, duplicate detection by message ID, dead-lettering with
/// reason, description and properties, sessions with a session lock, and message size. It is not Service Bus: it has no throttling,
/// no partitions, no real lock clock, and it was written from the documentation, so a difference from the service is possible.
/// </summary>
internal sealed class FakeBroker(TimeProvider time)
{
    // Total of body and application properties; the Standard tier limit is 256 KB.
    public const int MaxMessageBytes = 256 * 1024;

    /// <summary>A property a test sets to have the message arrive with an AMQP value body, which <see cref="ServiceBusMessage"/> cannot send.</summary>
    public const string ValueBody = "test-value-body";

    /// <summary>Makes every receive answer null, which breaks a receive loop outside the call it retries.</summary>
    public bool ReturnNullBatches { get; set; }

    private readonly object _gate = new();
    private readonly Dictionary<string, FakeEntity> _entities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _topics = new(StringComparer.Ordinal);
    private long _sequence;

    public TimeProvider Time { get; } = time;

    /// <summary>Calls the adapter made to the management API that change the namespace, in order, such as <c>create-queue:orders</c>.</summary>
    public List<string> Mutations { get; } = [];

    /// <summary>Calls the adapter made to the management API that only read, such as <c>get-queue:orders</c>.</summary>
    public List<string> Reads { get; } = [];

    public Dictionary<string, TimeSpan?> TopicDuplicateWindows { get; } = new(StringComparer.Ordinal);

    public FakeEntity AddQueue(string name, bool requiresSession = false, TimeSpan? duplicateWindow = null, TimeSpan? lockDuration = null)
    {
        lock (_gate)
        {
            var entity = new FakeEntity(this, name, name, requiresSession, duplicateWindow, lockDuration ?? TimeSpan.FromSeconds(60));
            _entities[name] = entity;
            return entity;
        }
    }

    public void AddTopic(string name, TimeSpan? duplicateWindow = null)
    {
        lock (_gate)
        {
            _topics[name] = [];
            TopicDuplicateWindows[name] = duplicateWindow;
        }
    }

    public FakeEntity AddSubscription(string topic, string subscription, bool requiresSession = false, TimeSpan? lockDuration = null)
    {
        lock (_gate)
        {
            var path = topic + "/" + subscription;
            var entity = new FakeEntity(this, path, topic, requiresSession, TopicDuplicateWindows.GetValueOrDefault(topic), lockDuration ?? TimeSpan.FromSeconds(60));
            _entities[path] = entity;
            _topics[topic].Add(subscription);
            return entity;
        }
    }

    public bool QueueExists(string name) => Find(name) is not null;

    /// <summary>True for a queue or a topic: what a sender can be opened on.</summary>
    public bool DestinationExists(string name) => QueueExists(name) || TopicExists(name);

    public bool TopicExists(string name)
    {
        lock (_gate)
        {
            return _topics.ContainsKey(name);
        }
    }

    public bool SubscriptionExists(string topic, string subscription) => Find(topic + "/" + subscription) is not null;

    public FakeEntity? Find(string path)
    {
        lock (_gate)
        {
            return _entities.GetValueOrDefault(path);
        }
    }

    public FakeEntity Get(string path) => Find(path) ?? throw new InvalidOperationException($"The test broker has no entity '{path}'.");

    public long NextSequence() => Interlocked.Increment(ref _sequence);

    /// <summary>Delivers a message to a queue, or to every subscription of a topic.</summary>
    public void Enqueue(string destination, ServiceBusMessage message, DateTimeOffset? scheduledAt = null)
    {
        FakeEntity[] targets;
        lock (_gate)
        {
            if (_entities.TryGetValue(destination, out var queue) && !destination.Contains('/', StringComparison.Ordinal))
            {
                targets = [queue];
            }
            else if (_topics.TryGetValue(destination, out var subscriptions))
            {
                targets = subscriptions.Select(s => _entities[destination + "/" + s]).ToArray();
            }
            else
            {
                throw new ServiceBusException($"The entity '{destination}' was not found.", ServiceBusFailureReason.MessagingEntityNotFound);
            }
        }

        foreach (var target in targets)
        {
            target.Add(message, scheduledAt ?? (message.ScheduledEnqueueTime == default ? null : message.ScheduledEnqueueTime));
        }
    }

    public static int SizeOf(ServiceBusMessage message) =>
        message.Body.ToMemory().Length + message.ApplicationProperties.Sum(p => p.Key.Length + (p.Value?.ToString()?.Length ?? 0)) + 100;
}

internal enum FakeState
{
    Active,
    Locked,
    Completed,
    DeadLettered,
}

internal sealed class FakeStored
{
    public required string MessageId { get; init; }

    public required byte[] Body { get; init; }

    public string? ContentType { get; init; }

    public string? Subject { get; init; }

    public string? CorrelationId { get; init; }

    public string? SessionId { get; init; }

    public required Dictionary<string, object> Properties { get; init; }

    public DateTimeOffset? ScheduledAt { get; init; }

    public DateTimeOffset Enqueued { get; init; }

    public long Sequence { get; init; }

    public int DeliveryCount { get; set; }

    public FakeState State { get; set; }

    public Guid LockToken { get; set; }

    public object? Holder { get; set; }

    public string? DeadLetterReason { get; set; }

    public string? DeadLetterDescription { get; set; }

    public Dictionary<string, object> DeadLetterProperties { get; set; } = [];
}

internal sealed class FakeEntity(FakeBroker broker, string path, string parent, bool requiresSession, TimeSpan? duplicateWindow, TimeSpan lockDuration)
{
    private readonly object _gate = new();
    private readonly List<FakeStored> _messages = [];
    private readonly Dictionary<string, DateTimeOffset> _seenIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object> _lockedSessions = new(StringComparer.Ordinal);

    public string Path { get; } = path;

    public string Parent { get; } = parent;

    public bool RequiresSession { get; set; } = requiresSession;

    public TimeSpan? DuplicateWindow { get; set; } = duplicateWindow;

    public TimeSpan LockDuration { get; set; } = lockDuration;

    public int MaxDeliveryCount { get; set; } = 10;

    /// <summary>When set, the next receive fails with this exception once, as a broken link does.</summary>
    public Exception? FailNextReceive { get; set; }

    /// <summary>When set, a receive that locked messages hands them over only once this completes, even when it is cancelled meanwhile, as an answer already on the wire does.</summary>
    public Task? HoldReceived { get; set; }

    /// <summary>When set, an abandon reaches the entity only once this completes, as over a slow link.</summary>
    public Task? HoldAbandon { get; set; }

    /// <summary>When set, the next settlement (complete, abandon or dead-letter) fails with this exception once and leaves the message locked, as an unreachable service does.</summary>
    public Exception? FailNextSettle { get; set; }

    /// <summary>While set, every send, receive and settlement on this entity fails with this exception and nothing changes, as an unreachable namespace does. Set it to null to end the outage.</summary>
    public Exception? Outage { get; set; }

    public IReadOnlyList<FakeStored> Snapshot()
    {
        lock (_gate)
        {
            return _messages.ToArray();
        }
    }

    public FakeStored[] DeadLetters() => Snapshot().Where(m => m.State == FakeState.DeadLettered).ToArray();

    public FakeStored[] Pending() => Snapshot().Where(m => m.State is FakeState.Active or FakeState.Locked).ToArray();

    public void Add(ServiceBusMessage message, DateTimeOffset? scheduledAt)
    {
        if (Outage is { } outage)
        {
            throw outage;
        }

        var size = FakeBroker.SizeOf(message);
        if (size > FakeBroker.MaxMessageBytes)
        {
            throw new ServiceBusException("The message is larger than the maximum size.", ServiceBusFailureReason.MessageSizeExceeded);
        }

        if (RequiresSession && string.IsNullOrEmpty(message.SessionId))
        {
            throw new InvalidOperationException("The entity requires sessions, so every message needs a session ID.");
        }

        lock (_gate)
        {
            var now = broker.Time.GetUtcNow();
            if (DuplicateWindow is { } window && message.MessageId is { Length: > 0 } id)
            {
                if (_seenIds.TryGetValue(id, out var seenAt) && now - seenAt < window)
                {
                    return;
                }

                _seenIds[id] = now;
            }

            _messages.Add(new FakeStored
            {
                MessageId = message.MessageId,
                Body = message.Body.ToArray(),
                ContentType = message.ContentType,
                Subject = message.Subject,
                CorrelationId = message.CorrelationId,
                SessionId = message.SessionId,
                Properties = new Dictionary<string, object>(message.ApplicationProperties, StringComparer.Ordinal),
                ScheduledAt = scheduledAt,
                Enqueued = now,
                Sequence = broker.NextSequence(),
            });
        }
    }

    /// <summary>Takes up to <paramref name="max"/> deliverable messages (of one session when <paramref name="session"/> is set) and locks them for <paramref name="holder"/>.</summary>
    public List<FakeStored> Lock(int max, object holder, string? session)
    {
        var taken = new List<FakeStored>();
        lock (_gate)
        {
            var now = broker.Time.GetUtcNow();
            foreach (var m in _messages.OrderBy(m => m.Sequence))
            {
                if (taken.Count == max)
                {
                    break;
                }

                var due = m.ScheduledAt is not { } at || at <= now;
                if (m.State != FakeState.Active || !due || (session is not null && m.SessionId != session) || (session is null && RequiresSession))
                {
                    continue;
                }

                m.DeliveryCount++;
                if (m.DeliveryCount > MaxDeliveryCount)
                {
                    m.State = FakeState.DeadLettered;
                    m.DeadLetterReason = "MaxDeliveryCountExceeded";
                    m.DeadLetterDescription = $"Message could not be consumed after {MaxDeliveryCount} delivery attempts.";
                    continue;
                }

                m.State = FakeState.Locked;
                m.LockToken = Guid.NewGuid();
                m.Holder = holder;
                taken.Add(m);
            }
        }

        return taken;
    }

    public string? TryLockSession(object holder)
    {
        lock (_gate)
        {
            var now = broker.Time.GetUtcNow();
            var candidate = _messages
                .Where(m => m.State == FakeState.Active && (m.ScheduledAt is not { } at || at <= now) && m.SessionId is not null && !_lockedSessions.ContainsKey(m.SessionId))
                .OrderBy(m => m.Sequence)
                .Select(m => m.SessionId)
                .FirstOrDefault();
            if (candidate is not null)
            {
                _lockedSessions[candidate] = holder;
            }

            return candidate;
        }
    }

    public void UnlockSession(string session)
    {
        lock (_gate)
        {
            _lockedSessions.Remove(session);
        }
    }

    public bool SessionLockedBy(string session, object holder)
    {
        lock (_gate)
        {
            return _lockedSessions.TryGetValue(session, out var h) && ReferenceEquals(h, holder);
        }
    }

    /// <summary>Simulates the lock running out: the message is deliverable again and the old lock token is invalid.</summary>
    public void ExpireLock(string messageId)
    {
        lock (_gate)
        {
            foreach (var m in _messages.Where(m => m.MessageId == messageId && m.State == FakeState.Locked))
            {
                m.State = FakeState.Active;
                m.LockToken = Guid.Empty;
                m.Holder = null;
            }
        }
    }

    /// <summary>Simulates the session lock running out: the session is free and its locked messages are deliverable again.</summary>
    public void ExpireSessionLock(string session)
    {
        lock (_gate)
        {
            _lockedSessions.Remove(session);
            foreach (var m in _messages.Where(m => m.SessionId == session && m.State == FakeState.Locked))
            {
                m.State = FakeState.Active;
                m.LockToken = Guid.Empty;
                m.Holder = null;
            }
        }
    }

    public void Settle(Guid lockToken, FakeState to, Action<FakeStored>? update = null)
    {
        lock (_gate)
        {
            if (Outage is { } down)
            {
                throw down;
            }

            if (FailNextSettle is { } outage)
            {
                FailNextSettle = null;
                throw outage;
            }

            var m = _messages.FirstOrDefault(m => m.LockToken == lockToken && m.State == FakeState.Locked)
                ?? throw new ServiceBusException("The lock supplied is invalid.", ServiceBusFailureReason.MessageLockLost);
            m.State = to;
            m.Holder = null;
            update?.Invoke(m);
        }
    }

    public void AssertLocked(Guid lockToken)
    {
        lock (_gate)
        {
            if (!_messages.Any(m => m.LockToken == lockToken && m.State == FakeState.Locked))
            {
                throw new ServiceBusException("The lock supplied is invalid.", ServiceBusFailureReason.MessageLockLost);
            }
        }
    }

    public Exception? TakeReceiveFailure()
    {
        lock (_gate)
        {
            if (Outage is { } down)
            {
                return down;
            }

            var failure = FailNextReceive;
            FailNextReceive = null;
            return failure;
        }
    }
}
