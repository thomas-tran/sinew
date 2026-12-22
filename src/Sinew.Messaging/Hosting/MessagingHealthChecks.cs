using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

/// <summary>Reports whether this process's outbox relay is running and what it holds. Register with <c>AddCheck&lt;OutboxRelayHealthCheck&gt;</c>.</summary>
public sealed class OutboxRelayHealthCheck : IHealthCheck
{
    private readonly OutboxRelay _relay;

    /// <summary>Creates the check.</summary>
    /// <param name="relay">The relay of this process.</param>
    public OutboxRelayHealthCheck(OutboxRelay relay)
    {
        ArgumentNullException.ThrowIfNull(relay);
        _relay = relay;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Unhealthy: no cycle has completed yet, the last cycles failed, a shard is blocked by a row it cannot prepare for sending
    /// (the other shards keep sending), or none completed within the lease lifetime (a stalled relay holds leases it no longer renews). Degraded: a shard is backing off after a failed send, or this host's clock
    /// is further from the database clock than <see cref="MessagingHostOptions.MaxClockSkew"/>. Holding no lease because another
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
            ["shards_failing"] = status.ShardsFailing,
        };

        if (status.ClockSkew is { } measured)
        {
            data["clock_skew_seconds"] = measured.Skew.TotalSeconds;
        }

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

        if (status.ShardsFailing > 0)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy(
                $"{status.ShardsFailing} outbox shards are blocked by a row the relay cannot prepare for sending. Other shards keep sending. See the outbox runbook.", data: data));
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

        if (status.ClockSkew is { IsOverLimit: true } skew)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                string.Create(System.Globalization.CultureInfo.InvariantCulture, $"The clock of this host is {skew.Skew.TotalSeconds:0.0} seconds from the database clock, more than {skew.Limit.TotalSeconds:0.0}. Messages can be sent early, late or twice."), data: data));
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
    private readonly IMessageStore _store;
    private readonly ILogger<MessageStoreHealthCheck>? _logger;

    /// <summary>Creates the check.</summary>
    /// <param name="store">The message store.</param>
    /// <param name="logger">Receives the exception when the store cannot be reached. Resolved from dependency injection. Without one the exception is not recorded anywhere.</param>
    public MessageStoreHealthCheck(IMessageStore store, ILogger<MessageStoreHealthCheck>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _logger = logger;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Opens a transaction and rolls it back, which needs a working connection without writing anything. A failure is reported with a
    /// fixed description and the exception type name, and the exception itself is logged and not attached: a driver error can quote the
    /// connection string, and a response writer that prints <see cref="HealthCheckResult.Exception"/> would send it to whoever can
    /// call the health endpoint.
    /// </remarks>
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
            if (_logger is not null)
            {
                HealthLog.StoreUnreachable(_logger, ex);
            }

            return HealthCheckResult.Unhealthy(
                "The message store is not reachable.",
                data: new Dictionary<string, object> { ["failure"] = ex.GetType().Name });
        }
    }
}

internal static partial class HealthLog
{
    [LoggerMessage(EventId = 350, Level = LogLevel.Warning, Message = "The message store health check could not open a transaction.")]
    public static partial void StoreUnreachable(ILogger logger, Exception exception);
}
