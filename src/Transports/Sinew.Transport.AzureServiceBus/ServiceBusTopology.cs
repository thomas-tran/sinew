using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.Logging;

namespace Sinew.Transport.AzureServiceBus;

/// <summary>
/// Checks (and, when asked to, creates) the queues, topics and subscriptions the transport uses, once per entity and role. In
/// <see cref="ServiceBusTopologyMode.Existing"/> mode no call here changes the namespace: a missing entity is a failure that names it.
/// </summary>
/// <remarks>
/// A successful check is cached so that every sender and receiver of an entity does not read it again. A failed check is not cached:
/// the next sender or receiver for the entity reads it again. The concurrent dictionary protects only the cache of in-flight and
/// finished checks.
/// </remarks>
internal sealed class ServiceBusTopology(
    ServiceBusAdministrationClient? administration, AzureServiceBusOptions options, string fullyQualifiedNamespace, ILogger logger)
{
    private readonly ConcurrentDictionary<string, Task> _checks = new(StringComparer.Ordinal);

    internal enum Role
    {
        Send,
        Receive,
    }

    private bool Checks => options.Topology != ServiceBusTopologyMode.ExistingUnchecked;

    private ServiceBusAdministrationClient Admin => administration
        ?? throw new InvalidOperationException("The topology needs the management API, but no administration client was given.");

    public Task EnsureQueueAsync(ServiceBusDestination destination, Role role, CancellationToken ct) =>
        Checks ? Cached($"queue:{destination.EntityName}:{role}", () => CheckQueueAsync(destination, role, ct)) : Task.CompletedTask;

    public Task EnsureTopicAsync(ServiceBusDestination destination, CancellationToken ct) =>
        Checks ? Cached($"topic:{destination.EntityName}", () => CheckTopicAsync(destination, ct)) : Task.CompletedTask;

    public Task EnsureSubscriptionAsync(ServiceBusDestination destination, string subscription, CancellationToken ct) =>
        Checks ? Cached($"subscription:{destination.EntityName}/{subscription}", () => CheckSubscriptionAsync(destination, subscription, ct)) : Task.CompletedTask;

    private async Task Cached(string key, Func<Task> check)
    {
        var task = _checks.GetOrAdd(key, _ => check());
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            _checks.TryRemove(new KeyValuePair<string, Task>(key, task));
            throw;
        }
    }

    private async Task CheckQueueAsync(ServiceBusDestination destination, Role role, CancellationToken ct)
    {
        var entity = new Entity("queue", destination.EntityName, $"queue '{destination.EntityName}'");
        if (!await ExistsAsync(entity, () => Admin.QueueExistsAsync(entity.Path, ct)).ConfigureAwait(false))
        {
            await CreateAsync(entity, () => Admin.CreateQueueAsync(
                new CreateQueueOptions(entity.Path)
                {
                    RequiresSession = destination.RequiresSession,
                    RequiresDuplicateDetection = options.DuplicateDetectionWindow is not null,
                    DuplicateDetectionHistoryTimeWindow = options.DuplicateDetectionWindow ?? TimeSpan.FromMinutes(10),
                    LockDuration = options.LockDuration,
                    MaxDeliveryCount = options.MaxDeliveryCount,
                },
                ct)).ConfigureAwait(false);
        }

        var properties = await ReadAsync(entity, () => Admin.GetQueueAsync(entity.Path, ct)).ConfigureAwait(false);
        CheckSessions(entity, destination, properties.RequiresSession);
        if (role == Role.Send)
        {
            CheckDuplicateDetection(entity, properties.RequiresDuplicateDetection, properties.DuplicateDetectionHistoryTimeWindow);
        }
        else
        {
            CheckLockDuration(entity, properties.LockDuration);
        }
    }

    private async Task CheckTopicAsync(ServiceBusDestination destination, CancellationToken ct)
    {
        var entity = new Entity("topic", destination.EntityName, $"topic '{destination.EntityName}'");
        if (!await ExistsAsync(entity, () => Admin.TopicExistsAsync(entity.Path, ct)).ConfigureAwait(false))
        {
            await CreateAsync(entity, () => Admin.CreateTopicAsync(
                new CreateTopicOptions(entity.Path)
                {
                    RequiresDuplicateDetection = options.DuplicateDetectionWindow is not null,
                    DuplicateDetectionHistoryTimeWindow = options.DuplicateDetectionWindow ?? TimeSpan.FromMinutes(10),
                },
                ct)).ConfigureAwait(false);
        }

        var properties = await ReadAsync(entity, () => Admin.GetTopicAsync(entity.Path, ct)).ConfigureAwait(false);
        CheckDuplicateDetection(entity, properties.RequiresDuplicateDetection, properties.DuplicateDetectionHistoryTimeWindow);
    }

    private async Task CheckSubscriptionAsync(ServiceBusDestination destination, string subscription, CancellationToken ct)
    {
        var topic = destination.EntityName;
        await EnsureTopicAsync(destination, ct).ConfigureAwait(false);
        var entity = new Entity("subscription", topic + "/" + subscription, $"subscription '{subscription}' of topic '{topic}'");
        if (!await ExistsAsync(entity, () => Admin.SubscriptionExistsAsync(topic, subscription, ct)).ConfigureAwait(false))
        {
            await CreateAsync(entity, () => Admin.CreateSubscriptionAsync(
                new CreateSubscriptionOptions(topic, subscription)
                {
                    RequiresSession = destination.RequiresSession,
                    LockDuration = options.LockDuration,
                    MaxDeliveryCount = options.MaxDeliveryCount,
                },
                ct)).ConfigureAwait(false);
        }

        var properties = await ReadAsync(entity, () => Admin.GetSubscriptionAsync(topic, subscription, ct)).ConfigureAwait(false);
        CheckSessions(entity, destination, properties.RequiresSession);
        CheckLockDuration(entity, properties.LockDuration);
    }

    private async Task<bool> ExistsAsync(Entity entity, Func<Task<Response<bool>>> exists)
    {
        try
        {
            return (await exists().ConfigureAwait(false)).Value;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ManagementFailure(entity, ex);
        }
    }

    private async Task<T> ReadAsync<T>(Entity entity, Func<Task<Response<T>>> read)
    {
        try
        {
            return (await read().ConfigureAwait(false)).Value;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ManagementFailure(entity, ex);
        }
    }

    /// <summary>In <see cref="ServiceBusTopologyMode.Existing"/> mode a missing entity is the failure; in create mode it is created, and losing a race to create it is not a failure.</summary>
    private async Task CreateAsync<T>(Entity entity, Func<Task<Response<T>>> create)
    {
        if (options.Topology != ServiceBusTopologyMode.CreateMissing)
        {
            throw new ServiceBusTopologyException(
                entity.Path,
                $"Service Bus {entity.Description} does not exist in namespace '{fullyQualifiedNamespace}'. The transport is in {options.Topology} mode and creates nothing. " +
                $"Create it, or set {nameof(AzureServiceBusOptions.Topology)} to {nameof(ServiceBusTopologyMode.CreateMissing)} for an environment where the application may create entities.");
        }

        try
        {
            await create().ConfigureAwait(false);
            ServiceBusLog.EntityCreated(logger, entity.Kind, entity.Path);
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessagingEntityAlreadyExists)
        {
            // Another instance created it between the existence check and the create call; the settings are checked next.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ManagementFailure(entity, ex);
        }
    }

    private ServiceBusTopologyException ManagementFailure(Entity entity, Exception inner) =>
        inner is ArgumentException ? RejectedSetting(entity, inner) : new(
            entity.Path,
            $"Service Bus {entity.Description} in namespace '{fullyQualifiedNamespace}' could not be checked: {inner.Message} " +
            "The check uses the management API, which needs the 'Azure Service Bus Data Owner' role (or a custom role with the management actions) for the identity. " +
            $"Grant it for the deployment check, or set {nameof(AzureServiceBusOptions.Topology)} to {nameof(ServiceBusTopologyMode.ExistingUnchecked)} to skip the check and learn of a missing entity from the first send or receive.",
            inner);

    // The administration client turns a 400 from the service into an ArgumentException that carries the service's text. A missing role is
    // a 401 or 403 and never takes this path, so naming the role here would send the reader to the wrong place.
    private ServiceBusTopologyException RejectedSetting(Entity entity, Exception inner) => new(
        entity.Path,
        $"Service Bus {entity.Description} in namespace '{fullyQualifiedNamespace}' was rejected by the service: {inner.Message} " +
        $"A setting in {nameof(AzureServiceBusOptions)} is outside what this namespace accepts (the emulator, for one, allows a duplicate detection window of at most 5 minutes). " +
        $"Change the setting, or create the entity yourself and set {nameof(AzureServiceBusOptions.Topology)} to {nameof(ServiceBusTopologyMode.Existing)}.",
        inner);

    private static void CheckSessions(Entity entity, ServiceBusDestination destination, bool entityRequiresSession)
    {
        if (entityRequiresSession && !destination.RequiresSession)
        {
            throw new ServiceBusTopologyException(
                entity.Path,
                $"Service Bus {entity.Description} requires sessions, but destination '{destination.Destination}' is not configured for them. The service refuses a message without a session ID, and a receiver that is not a session receiver fails with an InvalidOperationException (seen on the emulator). " +
                "Map the destination with requiresSession: true, which uses the ordering key as the session ID.");
        }

        if (!entityRequiresSession && destination.RequiresSession)
        {
            throw new ServiceBusTopologyException(
                entity.Path,
                $"Service Bus {entity.Description} does not require sessions, but destination '{destination.Destination}' is configured with requiresSession: true, so per-key ordering would not hold. " +
                "Enable sessions on the entity (this cannot be changed after it is created), or map the destination without sessions.");
        }
    }

    private void CheckDuplicateDetection(Entity entity, bool entityHasDetection, TimeSpan entityWindow)
    {
        if (options.DuplicateDetectionWindow is not { } wanted)
        {
            return;
        }

        if (!entityHasDetection)
        {
            throw new ServiceBusTopologyException(
                entity.Path,
                $"Service Bus {entity.Description} has duplicate detection off, but {nameof(AzureServiceBusOptions.DuplicateDetectionWindow)} is {Format(wanted)}. " +
                "Enable duplicate detection on the entity (this cannot be changed after it is created), or leave the option unset so the transport does not rely on it.");
        }

        if (entityWindow < wanted)
        {
            throw new ServiceBusTopologyException(
                entity.Path,
                $"Service Bus {entity.Description} has a duplicate detection window of {Format(entityWindow)}, shorter than the {Format(wanted)} that {nameof(AzureServiceBusOptions.DuplicateDetectionWindow)} relies on. " +
                "Lengthen the window of the entity or shorten the option.");
        }
    }

    private void CheckLockDuration(Entity entity, TimeSpan lockDuration)
    {
        if (lockDuration >= options.LockRenewInterval * 2)
        {
            return;
        }

        throw new ServiceBusTopologyException(
            entity.Path,
            $"Service Bus {entity.Description} has a lock duration of {Format(lockDuration)}, too short for {nameof(AzureServiceBusOptions.LockRenewInterval)} of {Format(options.LockRenewInterval)}: " +
            "the lock is renewed at that interval and must last at least twice as long, or one slow renewal loses the message. Lengthen the lock duration or shorten the interval.");
    }

    private static string Format(TimeSpan value) => value.ToString("c", CultureInfo.InvariantCulture);

    private readonly record struct Entity(string Kind, string Path, string Description);
}
