using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>An envelope with its payload back in place, or the reason it is refused.</summary>
internal readonly record struct RestoredEnvelope(IncomingEnvelope? Envelope, string? Reason = null, string? Detail = null);

/// <summary>Moves large payloads to the store on the way out and back into the envelope on the way in.</summary>
internal sealed class ClaimCheck(IClaimCheckStore store, ClaimCheckOptions options, int maxPayloadBytes, MessagingTelemetry telemetry)
{
    public const int MaxParallelCalls = 8;

    private const int HeaderReserve = 16 * 1024;

    /// <summary>Replaces the large payloads of a batch with references, in place. Every payload is stored when this returns.</summary>
    public async ValueTask StoreLargeAsync(string destination, OutgoingEnvelope[] batch, int maxMessageBytes, CancellationToken ct)
    {
        if (options.Excluded.Contains(destination))
        {
            return;
        }

        var carried = Math.Max(0, maxMessageBytes - HeaderReserve);
        var threshold = Math.Min(options.Threshold ?? carried, carried);
        var large = Enumerable.Range(0, batch.Length).Where(i => batch[i].Payload.Length > threshold).ToArray();
        if (large.Length == 0)
        {
            return;
        }

        await Parallel.ForEachAsync(
            large,
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallelCalls, CancellationToken = ct },
            async (i, token) => batch[i] = await StoreAsync(batch[i], token).ConfigureAwait(false)).ConfigureAwait(false);
    }

    public static bool IsReferenced(IncomingEnvelope envelope) => ClaimCheckReference.IsIn(envelope.Headers);

    /// <summary>Fetches the payload an envelope refers to. A refusal is final; an exception means the store could not answer.</summary>
    /// <param name="claimCheck">The claim check of this service, or <see langword="null"/> when it has none.</param>
    /// <param name="envelope">An envelope for which <see cref="IsReferenced"/> is <see langword="true"/>.</param>
    /// <param name="ct">Cancels the call.</param>
    public static ValueTask<RestoredEnvelope> RestoreAsync(ClaimCheck? claimCheck, IncomingEnvelope envelope, CancellationToken ct) =>
        claimCheck?.RestoreAsync(envelope, ct)
        ?? new(new RestoredEnvelope(null, RejectReason.ClaimCheckNotConfigured, "The payload is in a claim-check store, and this service has none. Call UseClaimCheck with the store the sender uses, then replay the message."));

    private async ValueTask<OutgoingEnvelope> StoreAsync(OutgoingEnvelope envelope, CancellationToken ct)
    {
        var reference = ClaimCheckReference.To(envelope.Payload);
        await CountFailureAsync("store", async () => { await store.PutAsync(reference.Name, envelope.Payload, ct).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);
        telemetry.ClaimCheck("store", "success");
        var headers = new Dictionary<string, string>(envelope.Headers, StringComparer.Ordinal) { [ClaimCheckReference.Header] = reference.ToString() };
        return envelope with { Headers = headers, Payload = ReadOnlyMemory<byte>.Empty };
    }

    private async ValueTask<RestoredEnvelope> RestoreAsync(IncomingEnvelope envelope, CancellationToken ct)
    {
        if (!envelope.Payload.IsEmpty)
        {
            return Refuse(RejectReason.InvalidClaimCheck, $"The message has a {ClaimCheckReference.Header} header and also a payload of {envelope.Payload.Length} bytes.");
        }

        if (!ClaimCheckReference.TryParse(envelope.Headers[ClaimCheckReference.Header], out var reference))
        {
            return Refuse(RejectReason.InvalidClaimCheck, $"The {ClaimCheckReference.Header} header is not a SHA-256 and a length.");
        }

        if (reference.Length > maxPayloadBytes)
        {
            return Refuse(RejectReason.Oversize, $"The stored payload is {reference.Length} bytes; the receive limit is {maxPayloadBytes}.");
        }

        var stored = await CountFailureAsync("restore", () => store.GetAsync(reference.Name, reference.Length, ct), ct).ConfigureAwait(false);
        if (stored is not { } payload)
        {
            return Refuse(RejectReason.ClaimCheckMissing, $"The claim-check store has no payload {reference.Name}. It expired, or the sender uses another store.");
        }

        if (!reference.Matches(payload))
        {
            return Refuse(RejectReason.ClaimCheckMismatch, $"The {payload.Length} bytes stored as {reference.Name} are not the {reference.Length} bytes the sender stored.");
        }

        telemetry.ClaimCheck("restore", "success");
        var headers = envelope.Headers.Where(h => h.Key != ClaimCheckReference.Header).ToDictionary(StringComparer.Ordinal);
        return new RestoredEnvelope(envelope.With(headers, payload));
    }

    private RestoredEnvelope Refuse(string reason, string detail)
    {
        telemetry.ClaimCheck("restore", "refused");
        return new RestoredEnvelope(null, reason, detail);
    }

    private async ValueTask<T> CountFailureAsync<T>(string operation, Func<ValueTask<T>> call, CancellationToken ct)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            telemetry.ClaimCheck(operation, "failed");
            throw;
        }
    }
}
