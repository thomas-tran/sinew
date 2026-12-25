using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;
using Sinew.Transport.InMemory;

namespace Sinew.Hosting.AzureContainerApps.Tests.DocSamples;

/// <summary>Samples that the Container Apps guide page includes. They are compiled and run by <see cref="ContainerAppSamplesTests"/>.</summary>
internal static class ContainerAppSamples
{
    #region container-app
    public static WebApplication BuildShipping(WebApplicationBuilder builder)
    {
        builder.Services.AddSinew();
        builder.Services.AddSinewMessaging(messaging =>
        {
            messaging.ServiceName = "shipping";
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();

            // The same value as terminationGracePeriodSeconds in the container app template. The application cannot read it from there.
            messaging.UseAzureContainerApps(app => app.TerminationGracePeriod = TimeSpan.FromSeconds(60));
        });

        var shipping = builder.Build();

        // ASPNETCORE_HTTP_PORTS=8080;8081. Ingress targets 8080, so nobody outside the environment reaches the probes.
        shipping.MapSinewProbes(port: 8081);
        return shipping;
    }
    #endregion container-app
}
