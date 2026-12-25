using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Azure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sinew.Messaging;

namespace Sinew.Transport.AzureEventHubs.Tests.DocSamples;

[Message("devices.reading-taken")]
public sealed record ReadingTaken(string DeviceId, double Value) : IIntegrationEvent;

[JsonSerializable(typeof(ReadingTaken))]
internal sealed partial class ReadingsJsonContext : JsonSerializerContext;

public class EventHubsSamplesTests
{
    private const string EmulatorConnectionString =
        "Endpoint=sb://localhost;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";

    [Fact]
    public async Task The_registration_sample_maps_the_event_hub_and_the_group_and_checks_them_at_start()
    {
        var services = new ServiceCollection();
        EventHubsSamples.AddReadingMessaging(services, new DefaultAzureCredential());
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        ITransportTopology transport = Assert.IsType<AzureEventHubsTransport>(provider.GetRequiredService<ITransport>());
        var access = Assert.Single(transport.DescribeReceiver(new SubscriptionDescriptor { Source = "readings", Subscription = "billing" }));
        Assert.Equal("device-readings/billing-v2", access.Entity);
        Assert.Single(provider.GetServices<IHostedService>().OfType<EventHubsTopologyCheck>());
    }

    [Fact]
    public async Task The_emulator_sample_registers_the_transport()
    {
        var services = new ServiceCollection();
        services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            EventHubsSamples.UseLocalEventHubs(messaging, EmulatorConnectionString);
        });
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        Assert.Equal("event-hubs-emulator", provider.GetRequiredService<ITransport>().Name);
    }
}
