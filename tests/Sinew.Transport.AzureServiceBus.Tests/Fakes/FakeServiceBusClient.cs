#pragma warning disable CA2215 // The fakes own no SDK resources, so there is nothing for the base DisposeAsync to release.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core.Amqp;
using Azure.Messaging.ServiceBus;

namespace Sinew.Transport.AzureServiceBus.Tests.Fakes;

/// <summary>A <see cref="ServiceBusClient"/> over a <see cref="FakeBroker"/>. The SDK types have protected constructors and virtual members for exactly this.</summary>
internal sealed class FakeServiceBusClient(FakeBroker broker) : ServiceBusClient
{
    public FakeBroker Broker { get; } = broker;

    public bool Disposed { get; private set; }

    /// <summary>Every receiver the adapter opened, so a test can see what it renewed.</summary>
    public List<FakeReceiver> Receivers { get; } = [];

    /// <summary>Every session receiver the adapter accepted.</summary>
    public List<FakeSessionReceiver> SessionReceivers { get; } = [];

    public override string FullyQualifiedNamespace => "fake.servicebus.local";

    public override ServiceBusSender CreateSender(string queueOrTopicName) => new FakeSender(Broker, queueOrTopicName);

    public override ServiceBusSender CreateSender(string queueOrTopicName, ServiceBusSenderOptions options) => new FakeSender(Broker, queueOrTopicName);

    public override ServiceBusReceiver CreateReceiver(string queueName, ServiceBusReceiverOptions options) =>
        Track(new FakeReceiver(Broker, queueName));

    public override ServiceBusReceiver CreateReceiver(string topicName, string subscriptionName, ServiceBusReceiverOptions options) =>
        Track(new FakeReceiver(Broker, topicName + "/" + subscriptionName));

    public override Task<ServiceBusSessionReceiver> AcceptNextSessionAsync(string queueName, ServiceBusSessionReceiverOptions options, CancellationToken cancellationToken) =>
        AcceptAsync(queueName, cancellationToken);

    public override Task<ServiceBusSessionReceiver> AcceptNextSessionAsync(string topicName, string subscriptionName, ServiceBusSessionReceiverOptions options, CancellationToken cancellationToken) =>
        AcceptAsync(topicName + "/" + subscriptionName, cancellationToken);

    public override ValueTask DisposeAsync()
    {
        Disposed = true;
        return default;
    }

    private FakeReceiver Track(FakeReceiver receiver)
    {
        lock (Receivers)
        {
            Receivers.Add(receiver);
        }

        return receiver;
    }

    private async Task<ServiceBusSessionReceiver> AcceptAsync(string path, CancellationToken ct)
    {
        var entity = Broker.Find(path)
            ?? throw new ServiceBusException($"The entity '{path}' was not found.", ServiceBusFailureReason.MessagingEntityNotFound);
        if (!entity.RequiresSession)
        {
            throw new InvalidOperationException("A sessionful message receiver cannot be created on an entity that does not require sessions.");
        }

        var holder = new object();
        // The real service waits for a session to become available and then reports a timeout; a short wait keeps tests quick.
        for (var waited = 0; waited < 20; waited++)
        {
            if (entity.TryLockSession(holder) is { } session)
            {
                var receiver = new FakeSessionReceiver(Broker, entity, session, holder);
                lock (SessionReceivers)
                {
                    SessionReceivers.Add(receiver);
                }

                return receiver;
            }

            await Task.Delay(10, ct).ConfigureAwait(false);
        }

        throw new ServiceBusException("No session available.", ServiceBusFailureReason.ServiceTimeout);
    }
}

internal static class FakeTokens
{
    public static Guid Of(ServiceBusReceivedMessage message) => Guid.Parse(message.LockToken);
}

internal sealed class FakeSender(FakeBroker broker, string destination) : ServiceBusSender
{
    // The SDK keeps a batch's messages internal, so the fake remembers them by batch.
    private readonly ConditionalWeakTable<ServiceBusMessageBatch, List<ServiceBusMessage>> _batches = [];

    public List<(ServiceBusMessage Message, DateTimeOffset? Scheduled)> Sent { get; } = [];

    public override string EntityPath => destination;

    public override ValueTask<ServiceBusMessageBatch> CreateMessageBatchAsync(CancellationToken cancellationToken = default)
    {
        // The real client opens the sender's link to learn the batch size limit, so a missing entity fails here, before any message is added.
        if (!broker.DestinationExists(destination))
        {
            throw new ServiceBusException($"The entity '{destination}' was not found.", ServiceBusFailureReason.MessagingEntityNotFound);
        }

        var store = new List<ServiceBusMessage>();
        var size = 0;
        var batch = ServiceBusModelFactory.ServiceBusMessageBatch(
            FakeBroker.MaxMessageBytes,
            store,
            tryAddCallback: message =>
            {
                var next = FakeBroker.SizeOf(message);
                if (size + next > FakeBroker.MaxMessageBytes)
                {
                    return false;
                }

                // The SDK's batch adds an accepted message to the store itself.
                size += next;
                return true;
            });
        _batches.Add(batch, store);
        return new ValueTask<ServiceBusMessageBatch>(batch);
    }

    public override Task SendMessagesAsync(ServiceBusMessageBatch messageBatch, CancellationToken cancellationToken = default)
    {
        foreach (var message in _batches.TryGetValue(messageBatch, out var messages) ? messages : [])
        {
            broker.Enqueue(destination, message);
        }

        return Task.CompletedTask;
    }

    public override Task SendMessageAsync(ServiceBusMessage message, CancellationToken cancellationToken = default)
    {
        broker.Enqueue(destination, message);
        return Task.CompletedTask;
    }

    public override Task<long> ScheduleMessageAsync(ServiceBusMessage message, DateTimeOffset scheduledEnqueueTime, CancellationToken cancellationToken = default)
    {
        broker.Enqueue(destination, message, scheduledEnqueueTime);
        return Task.FromResult(broker.NextSequence());
    }

    public override ValueTask DisposeAsync() => default;
}


/// <summary>
/// The receiving logic both fake receivers share. <see cref="ServiceBusSessionReceiver"/> is a sibling of the plain receiver in the
/// SDK, not a subclass of it, so the logic lives here and each fake delegates to it.
/// </summary>
internal sealed class ReceiverCore(FakeBroker broker, string path, FakeEntity? entity, string? sessionId, object? holder)
{
    public int Renewals { get; private set; }

    public bool Closed { get; private set; }

    public FakeBroker Broker { get; } = broker;

    private FakeEntity Entity => entity ?? Broker.Find(path)
        ?? throw new ServiceBusException($"The entity '{path}' was not found.", ServiceBusFailureReason.MessagingEntityNotFound);

    public async Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveAsync(object owner, int maxMessages, TimeSpan? maxWaitTime, CancellationToken cancellationToken)
    {
        var realDeadline = DateTime.UtcNow + (maxWaitTime ?? TimeSpan.FromSeconds(1));
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = Entity;
            if (sessionId is null && current.RequiresSession)
            {
                throw new InvalidOperationException("It is not possible for an entity that requires sessions to create a non-sessionful message receiver.");
            }

            if (current.TakeReceiveFailure() is { } failure)
            {
                throw failure;
            }

            if (Broker.ReturnNullBatches)
            {
                return null!;
            }

            var taken = current.Lock(maxMessages, owner, sessionId);
            if (taken.Count > 0)
            {
                await (current.HoldReceived ?? Task.CompletedTask).ConfigureAwait(false);
                return taken.Select(ToReceived).ToArray();
            }

            // Real time bounds the wait; the broker's clock (possibly a fake one) decides what is due.
            if (DateTime.UtcNow >= realDeadline || Closed)
            {
                return [];
            }

            await Task.Delay(5, cancellationToken).ConfigureAwait(false);
        }
    }

    public void Complete(ServiceBusReceivedMessage message)
    {
        AssertUsable();
        Entity.Settle(FakeTokens.Of(message), FakeState.Completed);
    }

    public async Task AbandonAsync(ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify)
    {
        await (Entity.HoldAbandon ?? Task.CompletedTask).ConfigureAwait(false);
        AssertUsable();
        Entity.Settle(FakeTokens.Of(message), FakeState.Active, m =>
        {
            m.LockToken = Guid.Empty;
            foreach (var (key, value) in propertiesToModify ?? new Dictionary<string, object>())
            {
                m.Properties[key] = value;
            }
        });
    }

    public void DeadLetter(ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify, string reason, string? description)
    {
        AssertUsable();
        Entity.Settle(FakeTokens.Of(message), FakeState.DeadLettered, m =>
        {
            m.DeadLetterReason = reason;
            m.DeadLetterDescription = description;
            m.DeadLetterProperties = new Dictionary<string, object>(propertiesToModify ?? new Dictionary<string, object>());
        });
    }

    public void RenewMessageLock(ServiceBusReceivedMessage message)
    {
        if (sessionId is not null)
        {
            throw new InvalidOperationException("Message locks cannot be renewed on a session receiver; renew the session lock.");
        }

        Entity.AssertLocked(FakeTokens.Of(message));
        Renewals++;
    }

    public void RenewSessionLock()
    {
        AssertUsable();
        Renewals++;
    }

    public DateTimeOffset SessionLockedUntil => Broker.Time.GetUtcNow() + Entity.LockDuration;

    public void Close()
    {
        Closed = true;
        if (sessionId is not null)
        {
            Entity.UnlockSession(sessionId);
        }
    }

    /// <summary>Simulates the session lock running out as the SDK reports it: the client closes the receiver by itself.</summary>
    public void LoseSessionLock()
    {
        Close();
        Entity.ExpireSessionLock(sessionId!);
    }

    // The SDK refuses to settle or renew on a receiver that was closed.
    private void AssertUsable()
    {
        ObjectDisposedException.ThrowIf(Closed, typeof(ServiceBusReceiver));
        AssertSessionLocked();
    }

    private void AssertSessionLocked()
    {
        if (sessionId is not null && !Entity.SessionLockedBy(sessionId, holder!))
        {
            throw new ServiceBusException("The session lock was lost.", ServiceBusFailureReason.SessionLockLost);
        }
    }

    private ServiceBusReceivedMessage ToReceived(FakeStored m)
    {
        var received = Binary(m);
        if (m.Properties.ContainsKey(FakeBroker.ValueBody))
        {
            received.GetRawAmqpMessage().Body = AmqpMessageBody.FromValue("text");
        }

        return received;
    }

    private ServiceBusReceivedMessage Binary(FakeStored m) => ServiceBusModelFactory.ServiceBusReceivedMessage(
        body: BinaryData.FromBytes(m.Body),
        messageId: m.MessageId,
        sessionId: m.SessionId,
        correlationId: m.CorrelationId,
        subject: m.Subject,
        contentType: m.ContentType,
        properties: new Dictionary<string, object>(m.Properties),
        lockTokenGuid: m.LockToken,
        deliveryCount: m.DeliveryCount,
        lockedUntil: Broker.Time.GetUtcNow() + Entity.LockDuration,
        sequenceNumber: m.Sequence,
        enqueuedTime: m.Enqueued);
}

internal sealed class FakeReceiver(FakeBroker broker, string path) : ServiceBusReceiver
{
    private readonly ReceiverCore _core = new(broker, path, null, null, null);

    public override string EntityPath => path;

    public override string FullyQualifiedNamespace => "fake.servicebus.local";

    public int Renewals => _core.Renewals;

    public bool Closed => _core.Closed;

    public override bool IsClosed => _core.Closed;

    public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveMessagesAsync(int maxMessages, TimeSpan? maxWaitTime, CancellationToken cancellationToken = default) =>
        _core.ReceiveAsync(this, maxMessages, maxWaitTime, cancellationToken);

    public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
    {
        _core.Complete(message);
        return Task.CompletedTask;
    }

    public override Task AbandonMessageAsync(ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify = null, CancellationToken cancellationToken = default) =>
        _core.AbandonAsync(message, propertiesToModify);

    public override Task DeadLetterMessageAsync(ServiceBusReceivedMessage message, IDictionary<string, object> propertiesToModify, string deadLetterReason, string? deadLetterErrorDescription = null, CancellationToken cancellationToken = default)
    {
        _core.DeadLetter(message, propertiesToModify, deadLetterReason, deadLetterErrorDescription);
        return Task.CompletedTask;
    }

    public override Task DeadLetterMessageAsync(ServiceBusReceivedMessage message, string deadLetterReason, string? deadLetterErrorDescription = null, CancellationToken cancellationToken = default) =>
        DeadLetterMessageAsync(message, new Dictionary<string, object>(), deadLetterReason, deadLetterErrorDescription, cancellationToken);

    public override Task RenewMessageLockAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
    {
        _core.RenewMessageLock(message);
        return Task.CompletedTask;
    }

    public override Task CloseAsync(CancellationToken cancellationToken = default)
    {
        _core.Close();
        return Task.CompletedTask;
    }

    public override ValueTask DisposeAsync()
    {
        _core.Close();
        return default;
    }
}

internal sealed class FakeSessionReceiver : ServiceBusSessionReceiver
{
    private readonly ReceiverCore _core;
    private readonly string _entityPath;
    private readonly string _sessionId;

    public FakeSessionReceiver(FakeBroker broker, FakeEntity entity, string sessionId, object holder)
    {
        _core = new ReceiverCore(broker, entity.Path, entity, sessionId, holder);
        _entityPath = entity.Path;
        _sessionId = sessionId;
    }

    public int SessionRenewals { get; private set; }

    public void LoseLock() => _core.LoseSessionLock();

    public override string EntityPath => _entityPath;

    public override string FullyQualifiedNamespace => "fake.servicebus.local";

    public override string SessionId => _sessionId;

    public override DateTimeOffset SessionLockedUntil => _core.SessionLockedUntil;

    public override bool IsClosed => _core.Closed;

    public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveMessagesAsync(int maxMessages, TimeSpan? maxWaitTime, CancellationToken cancellationToken = default) =>
        _core.ReceiveAsync(this, maxMessages, maxWaitTime, cancellationToken);

    public override Task RenewSessionLockAsync(CancellationToken cancellationToken = default)
    {
        _core.RenewSessionLock();
        SessionRenewals++;
        return Task.CompletedTask;
    }

    public override Task RenewMessageLockAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
    {
        _core.RenewMessageLock(message);
        return Task.CompletedTask;
    }

    public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
    {
        _core.Complete(message);
        return Task.CompletedTask;
    }

    public override Task AbandonMessageAsync(ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify = null, CancellationToken cancellationToken = default) =>
        _core.AbandonAsync(message, propertiesToModify);

    public override Task DeadLetterMessageAsync(ServiceBusReceivedMessage message, IDictionary<string, object> propertiesToModify, string deadLetterReason, string? deadLetterErrorDescription = null, CancellationToken cancellationToken = default)
    {
        _core.DeadLetter(message, propertiesToModify, deadLetterReason, deadLetterErrorDescription);
        return Task.CompletedTask;
    }

    public override Task DeadLetterMessageAsync(ServiceBusReceivedMessage message, string deadLetterReason, string? deadLetterErrorDescription = null, CancellationToken cancellationToken = default) =>
        DeadLetterMessageAsync(message, new Dictionary<string, object>(), deadLetterReason, deadLetterErrorDescription, cancellationToken);

    public override Task CloseAsync(CancellationToken cancellationToken = default)
    {
        _core.Close();
        return Task.CompletedTask;
    }

    public override ValueTask DisposeAsync()
    {
        _core.Close();
        return default;
    }
}
