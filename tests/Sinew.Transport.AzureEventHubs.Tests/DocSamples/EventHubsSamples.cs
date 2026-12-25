using System;
using Azure.Core;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;

namespace Sinew.Transport.AzureEventHubs.Tests.DocSamples;

/// <summary>Samples that the Event Hubs guide page includes. They are compiled and run by <see cref="EventHubsSamplesTests"/>.</summary>
internal static class EventHubsSamples
{
    #region register-event-hubs
    public static IServiceCollection AddReadingMessaging(IServiceCollection services, TokenCredential credential) =>
        services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseAzureEventHubs(
                "contoso.servicebus.windows.net",
                new Uri("https://contosocheckpoints.blob.core.windows.net/sinew"),
                credential,
                options =>
                {
                    // Destination "readings" is the event hub "device-readings", and consumer "billing" reads through the group "billing-v2".
                    options.Hub("readings", "device-readings");
                    options.ConsumerGroup("readings", "billing", "billing-v2");
                });
            messaging.AddContract(ReadingsJsonContext.Default.ReadingTaken, destination: "readings");
            messaging.Subscribe("readings", "billing", subscription =>
            {
                subscription.OrderedByKey = true;
                subscription.QuarantineRejected = true;
            });
            messaging.UseHost();
        });
    #endregion register-event-hubs

    #region emulator
    public static SinewMessagingBuilder UseLocalEventHubs(SinewMessagingBuilder messaging, string emulatorConnectionString) =>
        messaging.UseAzureEventHubsEmulator(emulatorConnectionString, "UseDevelopmentStorage=true");
    #endregion emulator
}
