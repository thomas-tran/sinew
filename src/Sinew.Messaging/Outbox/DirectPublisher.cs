using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Sinew.Infrastructure;

namespace Sinew.Messaging;

/// <summary>
/// Sends an integration event to the transport and returns when the broker accepts it, without writing an outbox row. For a service
/// that has no database transaction to join, such as a function that reacts to a request and tells another system.
/// </summary>
/// <remarks>
/// <para>
/// There is no atomicity with any database write. If the caller writes to a database and then calls this, a crash between the two
/// loses the message or, in the other order, announces something that never committed. Use <c>PublishAsync</c> with the outbox when
/// the message must follow a database change.
/// </para>
/// <para>
/// A failed send is thrown to the caller, and nothing is kept for a later attempt. An exception does not say whether the broker
/// accepted the message (a timeout can follow an accept), so a caller that retries should pass the same
/// <see cref="StageOptions.MessageId"/> each time and rely on the receiver to deduplicate by it. A delayed message
/// (<see cref="StageOptions.DeliverAt"/>) is refused: nothing holds it, so use <see cref="IMessageScheduler"/>.
/// </para>
/// </remarks>
public interface IDirectPublisher
{
    /// <summary>Encodes a message, applies the wire profile of its route and sends it. The tenant of the current caller is used unless <paramref name="options"/> sets one.</summary>
    /// <typeparam name="T">The message type. It must be registered with <c>AddContract</c>.</typeparam>
    /// <param name="message">The message.</param>
    /// <param name="options">Per-message context, or <see langword="null"/>.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The message ID, after the broker accepted the message.</returns>
    /// <exception cref="InvalidOperationException">The type has no contract, the route's wire profile cannot write the message, or the message is delayed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before or during the send.</exception>
    ValueTask<string> PublishAsync<T>(T message, StageOptions? options = null, CancellationToken ct = default)
        where T : notnull;
}

/// <summary>The destinations whose <c>PublishAsync</c> events go straight to the transport (<c>SinewMessagingBuilder.PublishDirect</c>).</summary>
internal sealed class DirectRoutes(ContractRegistry contracts, IReadOnlySet<string> destinations)
{
    public bool Includes(Type eventType) =>
        destinations.Count > 0 && contracts.TryGetByType(eventType, out var entry) && destinations.Contains(entry.Destination);
}

/// <summary>Serialises, validates, writes and sends one message. Shared by every scope; it keeps one sender per destination.</summary>
internal sealed class DirectSender(
    MessageSerializer serializer,
    ITransport transport,
    WireProfiles profiles,
    int shards,
    IReadOnlySet<string> orderedDestinations,
    MessagingTelemetry telemetry,
    ILogger? logger = null,
    ClaimCheck? claimCheck = null) : IDisposable
{
    private readonly Dictionary<string, ITransportSender> _senders = new(StringComparer.Ordinal);

    // Protects _senders: callers are concurrent, and two creations for one destination would leak a sender.
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async ValueTask<string> SendAsync<T>(T message, StageOptions? options, CancellationToken ct)
        where T : notnull
    {
        ct.ThrowIfCancellationRequested();
        var serialized = await serializer.SerializeAsync(message, options, ct).ConfigureAwait(false);
        if (serialized.DueAt > serialized.Header.Time)
        {
            throw new InvalidOperationException(
                $"A direct publish cannot delay a message: nothing holds it until {serialized.DueAt:O}. Remove StageOptions.DeliverAt, or call IMessageScheduler.ScheduleAsync, which stages the message in the outbox.");
        }

        var destination = serialized.Destination;
        using var logScope = MessagingLogScope.Begin(logger, serialized.Header);
        using var activity = MessagingActivities.StartPublish(destination, serialized.Header);
        var header = MessagingActivities.WithTraceContext(serialized.Header, activity);

        // Refused before any send, like at staging: the caller can fix it, and no relay is blocked by it.
        var profile = profiles.For(destination);
        if (profile.Validate(header, serialized.Payload) is { } problem)
        {
            throw new InvalidOperationException(
                $"Wire profile '{profile.Name}' of destination '{destination}' cannot send contract '{header.Contract.Name}': {problem}");
        }

        OutgoingEnvelope[] batch = [OutgoingEnvelopes.From(header, profile.Write(header, serialized.Payload))];
        try
        {
            var sender = await GetSenderAsync(destination, ct).ConfigureAwait(false);
            if (claimCheck is not null)
            {
                await claimCheck.StoreLargeAsync(destination, batch, transport.Capabilities.MaxMessageBytes, ct).ConfigureAwait(false);
            }

            await sender.SendBatchAsync(batch, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller gave up. Whether the broker saw the message is unknown, so it is neither a sent nor a failed send.
            throw;
        }
#pragma warning disable CA1031 // Rethrown after it is recorded; the caller decides what a failed send means.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.GetType().Name);
            activity?.AddException(ex);
            telemetry.DirectPublished(destination, "failed");
            throw;
        }

        telemetry.DirectPublished(destination, "sent");
        return header.Id;
    }

    public void Dispose() => _gate.Dispose();

    private async ValueTask<ITransportSender> GetSenderAsync(string destination, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_senders.TryGetValue(destination, out var sender))
            {
                sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = destination, Destination = destination, Shards = shards, Ordered = orderedDestinations.Contains(destination) }, ct).ConfigureAwait(false);
                _senders[destination] = sender;
            }

            return sender;
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>The <see cref="IDirectPublisher"/> of a scope: the shared sender plus the tenant of the scope's caller.</summary>
internal sealed class DirectPublisher(DirectSender sender, ICallerContextAccessor caller) : IDirectPublisher
{
    public ValueTask<string> PublishAsync<T>(T message, StageOptions? options = null, CancellationToken ct = default)
        where T : notnull
    {
        // The user identity is not copied, as in PublishAsync: the design leaves open whether it may travel in clear.
        var effective = options is { Tenant: not null } ? options : (options ?? new StageOptions()) with { Tenant = caller.Current.Tenant };
        return sender.SendAsync(message, effective, ct);
    }
}

/// <summary>Builds the transport envelope of a message from its Sinew envelope and what its wire profile wrote.</summary>
internal static class OutgoingEnvelopes
{
    public static OutgoingEnvelope From(EnvelopeHeader header, WireOutput wire) =>
        new(
            header.Id,
            header.Contract.Name,
            header.Source,
            header.Tenant,
            header.OrderingKey,
            header.Subject,
            DeliverAt: null,
            header.ExpiresAt,
            header.ContentType,
            wire.Headers,
            wire.Payload,
            wire.Subject,
            wire.CorrelationId);
}
