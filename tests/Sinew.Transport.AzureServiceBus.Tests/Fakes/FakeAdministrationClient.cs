using System.Collections.Generic;
using System;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace Sinew.Transport.AzureServiceBus.Tests.Fakes;

/// <summary>The management API over a <see cref="FakeBroker"/>. Reads and changes are recorded so a test can assert that existing-topology mode created nothing.</summary>
internal sealed class FakeAdministrationClient(FakeBroker broker) : ServiceBusAdministrationClient
{
    /// <summary>When set, every call throws it, as an identity without the management right does.</summary>
    public Exception? FailWith { get; set; }

    /// <summary>Runs just before a create call is processed, so a test can make another client win the race to create the entity.</summary>
    public Action? OnBeforeCreate { get; set; }

    public override Task<Response<bool>> QueueExistsAsync(string queueName, CancellationToken cancellationToken = default)
    {
        Record(broker.Reads, "queue-exists:" + queueName);
        return Task.FromResult(Response.FromValue(broker.QueueExists(queueName), null!));
    }

    public override Task<Response<bool>> TopicExistsAsync(string topicName, CancellationToken cancellationToken = default)
    {
        Record(broker.Reads, "topic-exists:" + topicName);
        return Task.FromResult(Response.FromValue(broker.TopicExists(topicName), null!));
    }

    public override Task<Response<bool>> SubscriptionExistsAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default)
    {
        Record(broker.Reads, "subscription-exists:" + topicName + "/" + subscriptionName);
        return Task.FromResult(Response.FromValue(broker.SubscriptionExists(topicName, subscriptionName), null!));
    }

    public override Task<Response<QueueProperties>> GetQueueAsync(string queueName, CancellationToken cancellationToken = default)
    {
        Record(broker.Reads, "get-queue:" + queueName);
        var entity = broker.Find(queueName) ?? throw NotFound(queueName);
        return Task.FromResult(Response.FromValue(
            ServiceBusModelFactory.QueueProperties(
                name: queueName,
                lockDuration: entity.LockDuration,
                requiresDuplicateDetection: entity.DuplicateWindow is not null,
                requiresSession: entity.RequiresSession,
                duplicateDetectionHistoryTimeWindow: entity.DuplicateWindow ?? TimeSpan.FromMinutes(10),
                maxDeliveryCount: entity.MaxDeliveryCount,
                defaultMessageTimeToLive: TimeSpan.FromDays(14),
                autoDeleteOnIdle: TimeSpan.MaxValue,
                userMetadata: string.Empty),
            null!));
    }

    public override Task<Response<TopicProperties>> GetTopicAsync(string topicName, CancellationToken cancellationToken = default)
    {
        Record(broker.Reads, "get-topic:" + topicName);
        if (!broker.TopicExists(topicName))
        {
            throw NotFound(topicName);
        }

        var window = broker.TopicDuplicateWindows.GetValueOrDefault(topicName);
        return Task.FromResult(Response.FromValue(
            ServiceBusModelFactory.TopicProperties(
                name: topicName,
                requiresDuplicateDetection: window is not null,
                duplicateDetectionHistoryTimeWindow: window ?? TimeSpan.FromMinutes(10),
                defaultMessageTimeToLive: TimeSpan.FromDays(14),
                autoDeleteOnIdle: TimeSpan.MaxValue),
            null!));
    }

    public override Task<Response<SubscriptionProperties>> GetSubscriptionAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default)
    {
        Record(broker.Reads, "get-subscription:" + topicName + "/" + subscriptionName);
        var entity = broker.Find(topicName + "/" + subscriptionName) ?? throw NotFound(topicName + "/" + subscriptionName);
        return Task.FromResult(Response.FromValue(
            ServiceBusModelFactory.SubscriptionProperties(
                topicName: topicName,
                subscriptionName: subscriptionName,
                lockDuration: entity.LockDuration,
                requiresSession: entity.RequiresSession,
                maxDeliveryCount: entity.MaxDeliveryCount,
                defaultMessageTimeToLive: TimeSpan.FromDays(14),
                autoDeleteOnIdle: TimeSpan.MaxValue,
                userMetadata: string.Empty),
            null!));
    }

    public override Task<Response<QueueProperties>> CreateQueueAsync(CreateQueueOptions options, CancellationToken cancellationToken = default)
    {
        OnBeforeCreate?.Invoke();
        Record(broker.Mutations, "create-queue:" + options.Name);
        if (broker.QueueExists(options.Name))
        {
            throw new ServiceBusException("Already exists.", ServiceBusFailureReason.MessagingEntityAlreadyExists);
        }

        var entity = broker.AddQueue(
            options.Name,
            options.RequiresSession,
            options.RequiresDuplicateDetection ? options.DuplicateDetectionHistoryTimeWindow : null,
            options.LockDuration);
        entity.MaxDeliveryCount = options.MaxDeliveryCount;
        return GetQueueAsync(options.Name, cancellationToken);
    }

    public override Task<Response<TopicProperties>> CreateTopicAsync(CreateTopicOptions options, CancellationToken cancellationToken = default)
    {
        OnBeforeCreate?.Invoke();
        Record(broker.Mutations, "create-topic:" + options.Name);
        if (broker.TopicExists(options.Name))
        {
            throw new ServiceBusException("Already exists.", ServiceBusFailureReason.MessagingEntityAlreadyExists);
        }

        broker.AddTopic(options.Name, options.RequiresDuplicateDetection ? options.DuplicateDetectionHistoryTimeWindow : null);
        return GetTopicAsync(options.Name, cancellationToken);
    }

    public override Task<Response<SubscriptionProperties>> CreateSubscriptionAsync(CreateSubscriptionOptions options, CancellationToken cancellationToken = default)
    {
        OnBeforeCreate?.Invoke();
        Record(broker.Mutations, "create-subscription:" + options.TopicName + "/" + options.SubscriptionName);
        if (broker.SubscriptionExists(options.TopicName, options.SubscriptionName))
        {
            throw new ServiceBusException("Already exists.", ServiceBusFailureReason.MessagingEntityAlreadyExists);
        }

        var entity = broker.AddSubscription(options.TopicName, options.SubscriptionName, options.RequiresSession, options.LockDuration);
        entity.MaxDeliveryCount = options.MaxDeliveryCount;
        return GetSubscriptionAsync(options.TopicName, options.SubscriptionName, cancellationToken);
    }

    private static ServiceBusException NotFound(string name) => new($"The entity '{name}' was not found.", ServiceBusFailureReason.MessagingEntityNotFound);

    private void Record(System.Collections.Generic.List<string> log, string entry)
    {
        if (FailWith is { } failure)
        {
            throw failure;
        }

        lock (log)
        {
            log.Add(entry);
        }
    }
}
