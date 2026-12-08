using System;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;

namespace DocSamples.Retention;

public static class RetentionSetup
{
    // #region retention-settings
    public static RetentionOptions Production()
    {
        // Nothing is deleted unless a kind is set. Each age is measured on the store's clock.
        var options = new RetentionOptions
        {
            // Sent outbox rows are history. Keep a week to investigate what was sent.
            SentOutbox = TimeSpan.FromDays(7),

            // The dedupe window. Longer than the longest time a broker can redeliver or a relay can resend.
            // The queue's message time to live is 14 days here, so the window is 21: 14 plus a week of relay outage.
            Inbox = TimeSpan.FromDays(21),

            // The record holds who replayed or discarded a message. Deleting it deletes that audit trail.
            ResolvedQuarantine = TimeSpan.FromDays(180),

            // Changes no behaviour, only space. On by default.
            ExpiredReceipts = true,

            // At most BatchSize rows per statement, MaxBatchesPerCycle statements per kind per cycle.
            Interval = TimeSpan.FromMinutes(5),
            BatchSize = 500,
            MaxBatchesPerCycle = 20,
        };
        return options;
    }
    // #endregion retention-settings

    // #region retention-enable
    public static void Enable(SinewMessagingBuilder messaging)
    {
        // Retention runs in the host's maintenance loop, so it needs UseHost() and stops where RunMaintenance is off.
        messaging.UseHost();
        messaging.UseRetention(retention =>
        {
            retention.SentOutbox = TimeSpan.FromDays(7);
            retention.Inbox = TimeSpan.FromDays(21);
        });
    }
    // #endregion retention-enable
}

public static class ObservabilitySetup
{
    // #region receiver-restart
    public static void TuneReceiverRestart(SinewMessagingBuilder messaging)
    {
        messaging.UseHost(host =>
        {
            // A receiver whose delivery loop died is replaced after 1 s, then 2 s, 4 s, up to 1 minute.
            host.ReceiverRestartMinDelay = TimeSpan.FromSeconds(1);
            host.ReceiverRestartMaxDelay = TimeSpan.FromMinutes(1);

            // The wait starts again from the minimum once a replacement ran this long without dying.
            host.ReceiverHealthyAfter = TimeSpan.FromMinutes(1);

            // How often the backlog gauges query the store and the broker. Zero turns the sampling off.
            host.BacklogSampleInterval = TimeSpan.FromSeconds(15);
        });
    }

    public static void AddHealthChecks(IServiceCollection services) =>
        services.AddHealthChecks().AddCheck<ReceiversHealthCheck>("receivers");
    // #endregion receiver-restart

    // #region baggage
    public static void PropagateBaggage(SinewMessagingBuilder messaging) =>
        // Baggage crosses the broker to every consumer of the message. Enable it only for values all of them may see.
        messaging.ConfigureTraceContext(trace => trace.PropagateBaggage = true);
    // #endregion baggage
}
