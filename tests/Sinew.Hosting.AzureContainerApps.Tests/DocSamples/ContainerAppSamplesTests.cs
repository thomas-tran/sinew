using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Sinew.Hosting.AzureContainerApps.Tests.DocSamples;

[Collection(nameof(ReplicaEnvironment))]
public sealed class ContainerAppSamplesTests
{
    [Fact]
    public async Task The_sample_maps_both_probes_and_stops_inside_its_grace_period()
    {
        await using var app = ContainerAppSamples.BuildShipping(WebApplication.CreateBuilder());

        var paths = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().Select(endpoint => endpoint.RoutePattern.RawText);
        Assert.Equal([Probes.LivenessPath, Probes.ReadinessPath], paths.Order(StringComparer.Ordinal));
        Assert.Equal(TimeSpan.FromSeconds(58), app.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout);
    }
}
