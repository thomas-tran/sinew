using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Sinew;
using Sinew.Messaging;

namespace DocSamples.DirectPublish;

/// <summary>Tells the carrier integration to print a label. No database write goes with it.</summary>
[Message("shipping.label-requested", Version = 1)]
public sealed record LabelRequested(string OrderNumber, string Carrier) : IIntegrationEvent;

[JsonSerializable(typeof(LabelRequested))]
public sealed partial class DirectPublishJsonContext : JsonSerializerContext
{
}

public static class DirectPublishSetup
{
    // #region direct-route
    public static void SendLabelRequestsWithoutTheOutbox(SinewMessagingBuilder messaging)
    {
        messaging.AddContract(DirectPublishJsonContext.Default.LabelRequested, destination: "labels");

        // PublishAsync for any event of this destination now sends and returns when the broker accepts.
        // Events of other destinations still go through the outbox.
        messaging.PublishDirect("labels");
    }
    // #endregion direct-route
}

public static class DirectPublishCalls
{
    // #region direct-call
    public static ValueTask<string> RequestLabelAsync(IDirectPublisher direct, string orderNumber, CancellationToken ct) =>
        direct.PublishAsync(
            new LabelRequested(orderNumber, "post"),
            // A fixed ID lets a retry carry the same ID, so a receiver that deduplicates by ID runs it once.
            new StageOptions { MessageId = orderNumber + "/label-requested" },
            ct);
    // #endregion direct-call

    // #region direct-retry
    public static async Task<bool> RequestLabelWithRetryAsync(IDirectPublisher direct, string orderNumber, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                await RequestLabelAsync(direct, orderNumber, ct);
                return true;
            }
            catch (InvalidOperationException)
            {
                // The message itself is wrong (no contract, the profile cannot write it). Another attempt fails the same way.
                throw;
            }
#pragma warning disable CA1031 // A transport failure can be anything; the next attempt reuses the message ID.
            catch (Exception) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                // The broker may have accepted the message before the failure. The same ID makes the repeat harmless to a deduplicating receiver.
            }
        }

        return false;
    }
    // #endregion direct-retry
}
