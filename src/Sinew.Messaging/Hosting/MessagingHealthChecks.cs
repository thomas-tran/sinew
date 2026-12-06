using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Sinew.Messaging;

/// <summary>Reports whether this process's outbox relay is running and what it holds. Register with <c>AddCheck&lt;OutboxRelayHealthCheck&gt;</c>.</summary>
public sealed class OutboxRelayHealthCheck : IHealthCheck
{
    /// <summary>Creates the check.</summary>
    /// <param name="relay">The relay of this process.</param>
    public OutboxRelayHealthCheck(OutboxRelay relay)
    {
        ArgumentNullException.ThrowIfNull(relay);
        _relay = relay;
    }

    private readonly OutboxRelay _relay;

    /// <inheritdoc />
    /// <remarks>
    /// Unhealthy: no cycle has completed yet, the last cycles failed, or none completed within the lease lifetime (a stalled relay
    /// holds leases it no longer renews). Degraded: a shard is backing off after a failed send. Holding no lease because another
    /// instance holds them is a healthy standby, not a fault. Messages waiting in the outbox are not measured here.
    /// </remarks>
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var status = _relay.GetStatus();
        var data = new Dictionary<string, object>
        {
            ["shards"] = status.Shards,
            ["leases_held"] = status.LeasesHeld,
            ["shards_backing_off"] = status.ShardsBackingOff,
        };

        if (status.LastCycleCompletedAt is not { } last)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy("The outbox relay has not completed a cycle yet.", data: data));
        }

        data["seconds_since_last_cycle"] = (status.Now - last).TotalSeconds;
        if (status.ConsecutiveCycleFailures > 0)
        {
            data["consecutive_cycle_failures"] = status.ConsecutiveCycleFailures;
            return Task.FromResult(HealthCheckResult.Unhealthy(
                $"The outbox relay is failing: {status.ConsecutiveCycleFailures} cycles in a row ended in an error ({status.LastCycleFailure}).", data: data));
        }

        if (status.Now - last > status.LeaseTtl)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy(
                $"The outbox relay has stalled: no cycle completed in the last {status.LeaseTtl.TotalSeconds:0} seconds.", data: data));
        }

        if (status.ShardsBackingOff > 0)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                $"{status.ShardsBackingOff} outbox shards are backing off after a failed send.", data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy(
            status.LeasesHeld == 0
                ? "The outbox relay is on standby: another instance holds the shard leases."
                : $"The outbox relay holds {status.LeasesHeld} of {status.Shards} shard leases.",
            data));
    }
}

/// <summary>Reports whether the message store can be reached. Register with <c>AddCheck&lt;MessageStoreHealthCheck&gt;</c>.</summary>
public sealed class MessageStoreHealthCheck : IHealthCheck
{
    /// <summary>Creates the check.</summary>
    /// <param name="store">The message store.</param>
    public MessageStoreHealthCheck(IMessageStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    private readonly IMessageStore _store;

    /// <inheritdoc />
    /// <remarks>Opens a transaction and rolls it back, which needs a working connection without writing anything.</remarks>
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var transaction = await _store.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                return HealthCheckResult.Healthy("The message store accepted a transaction.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The health check service's timeout or the caller gave up; that is not evidence about the store.
            throw;
        }
#pragma warning disable CA1031 // Any failure to open a transaction means the store is not usable.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return HealthCheckResult.Unhealthy("The message store is not reachable.", ex);
        }
    }
}
