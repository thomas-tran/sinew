using System;
using System.IO;
using DocSamples.Topology;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sinew;
using Sinew.Messaging;
using Sinew.Transport.AzureServiceBus;

namespace DocSamples.Tests;

public class TopologyTests
{
    [Fact]
    public void A_host_that_is_built_but_not_started_writes_the_topology_with_entity_names_and_no_namespace()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddSinew();
        builder.Services.AddSinewMessaging(messaging => messaging
            .UseInMemoryStore()
            .UseAzureServiceBus("contoso.servicebus.windows.net", configure: o => o.Topic("orders", "shop-orders"))
            .AddSagaTimeouts("orders"));
        var host = builder.Build();
        var path = Path.Combine(Path.GetTempPath(), $"sinew-topology-{Guid.NewGuid():N}.json");
        try
        {
            Assert.False(TopologyFile.TryWrite(host, ["--urls", "http://localhost:5000"]));
            Assert.True(TopologyFile.TryWrite(host, ["--write-topology", path]));

            var json = File.ReadAllText(path);
            Assert.Contains("shop-orders", json, StringComparison.Ordinal);
            Assert.DoesNotContain("contoso", json, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
