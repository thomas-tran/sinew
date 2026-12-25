using System;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Sinew.Messaging;
using Sinew.Transport.InMemory;

namespace Sinew.Hosting.AzureContainerApps.Tests;

// The replica name is a process-wide environment variable, so nothing here may run side by side.
[CollectionDefinition(nameof(ReplicaEnvironment), DisableParallelization = true)]
public sealed class ReplicaEnvironment;

[Collection(nameof(ReplicaEnvironment))]
public sealed class ContainerAppsTests
{
    private const string ReplicaVariable = "CONTAINER_APP_REPLICA_NAME";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WebApplicationBuilder Builder(Action<SinewMessagingBuilder> configure, Action<IServiceCollection>? services = null)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddSinew();
        builder.Services.AddSinewMessaging(messaging =>
        {
            messaging.ServiceName = "shipping";
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            configure(messaging);
        });
        services?.Invoke(builder.Services);
        return builder;
    }

    private static async Task<WebApplication> StartWithProbesAsync(int? port = null, Action<IServiceCollection>? services = null)
    {
        var app = Builder(m => m.UseAzureContainerApps(), services).Build();
        app.UseRouting();
        if (services is not null)
        {
            app.UseAuthorization();
        }

        app.MapSinewProbes(port);
        await app.StartAsync(Ct);
        return app;
    }

    [Theory]
    [InlineData(30, 28, 25)]
    [InlineData(120, 118, 115)]
    public async Task Messaging_drains_before_the_host_gives_up_and_the_host_before_the_platform_kills(int grace, int host, int drain)
    {
        await using var app = Builder(m => m.UseAzureContainerApps(o => o.TerminationGracePeriod = TimeSpan.FromSeconds(grace))).Build();

        Assert.Equal(TimeSpan.FromSeconds(host), app.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout);
        Assert.Equal(TimeSpan.FromSeconds(drain), app.Services.GetRequiredService<MessagingHostOptions>().ShutdownTimeout);
    }

    [Fact]
    public void A_grace_period_too_short_to_drain_in_is_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Builder(m => m.UseAzureContainerApps(o => o.TerminationGracePeriod = TimeSpan.FromSeconds(9))));
    }

    [Fact]
    public void The_relay_is_named_after_its_replica_and_stays_unique_within_it()
    {
        const string replica = "shipping--rev1-6f7d9c5b8-abcde";
        Environment.SetEnvironmentVariable(ReplicaVariable, replica);
        try
        {
            var first = RelayName();
            var second = RelayName();

            Assert.StartsWith(replica + "-", first, StringComparison.Ordinal);
            Assert.NotEqual(first, second);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ReplicaVariable, null);
        }
    }

    [Fact]
    public void Outside_Container_Apps_the_relay_keeps_its_own_name()
    {
        Assert.StartsWith("relay-", RelayName(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task While_the_store_is_down_a_replica_is_alive_but_not_ready()
    {
        await using var app = await StartWithProbesAsync(services: services =>
        {
            services.AddAuthorization();
            services.AddSingleton(UnreachableStore());
        });
        var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Probes.LivenessPath, Ct)).StatusCode);
        var ready = await client.GetAsync(Probes.ReadinessPath, Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal("Unhealthy", await ready.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Probes_answer_without_signing_in_even_when_every_other_endpoint_needs_it()
    {
        await using var app = await StartWithProbesAsync(services: services =>
            services.AddAuthorization(o => o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAssertion(_ => false).Build()));

        Assert.Equal(HttpStatusCode.OK, (await app.GetTestClient().GetAsync(Probes.ReadinessPath, Ct)).StatusCode);
    }

    [Theory]
    [InlineData(8081, 200)]
    [InlineData(8080, 404)]
    public async Task With_a_probe_port_the_other_ports_do_not_answer_whatever_the_Host_header_says(int arrivedOn, int expected)
    {
        await using var app = await StartWithProbesAsync(port: 8081);

        var response = await app.GetTestServer().SendAsync(
            context =>
            {
                context.Request.Path = Probes.ReadinessPath;
                context.Request.Method = "GET";
                context.Request.Host = new Microsoft.AspNetCore.Http.HostString("shipping", 8081);
                context.Connection.LocalPort = arrivedOn;
            },
            Ct);

        Assert.Equal(expected, response.Response.StatusCode);
    }

    [Fact]
    public async Task Mapping_the_probes_without_the_readiness_check_is_refused()
    {
        await using var app = Builder(_ => { }).Build();

        var failure = Assert.Throws<InvalidOperationException>(() => app.MapSinewProbes());

        Assert.Contains("UseAzureContainerApps", failure.Message, StringComparison.Ordinal);
    }

    private static string RelayName()
    {
        var name = string.Empty;
        using var app = (IDisposable)Builder(m => m.UseAzureContainerApps().ConfigureRelay(relay => name = relay.Instance)).Build();
        _ = ((IHost)app).Services.GetService<OutboxRelay>();
        return name;
    }

    private static IMessageStore UnreachableStore() => DispatchProxy.Create<IMessageStore, Unreachable>();

    public class Unreachable : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new InvalidOperationException("connection refused");
    }
}
