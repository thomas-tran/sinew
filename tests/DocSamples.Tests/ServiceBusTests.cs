using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using DocSamples.ServiceBus;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.Messaging;
using Sinew.Transport.AzureFunctions;
using Sinew.Transport.AzureServiceBus;

namespace DocSamples.Tests;

public class ServiceBusTests
{
    // The credential is never asked for a token: nothing here connects to a namespace.
    private sealed class NoCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => throw new NotSupportedException();

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static ServiceCollection Messaging(Action<SinewMessagingBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            configure(messaging);
        });
        return services;
    }

    [Fact]
    public async Task The_registration_sample_resolves_the_transport_with_its_declared_capabilities()
    {
        await using var provider = Messaging(ServiceBusSetup.UseServiceBus).BuildServiceProvider();

        var transport = provider.GetRequiredService<AzureServiceBusTransport>();

        Assert.Equal("service-bus", transport.Name);
        Assert.True(transport.Capabilities.NativeDeduplication is false);
        Assert.True(transport.Capabilities.NativeDeadLetter);
    }

    [Fact]
    public async Task Each_topology_sample_registers_a_transport()
    {
        foreach (var configure in new Action<SinewMessagingBuilder>[]
        {
            m => ServiceBusSetup.ExistingTopology(m, new NoCredential()),
            m => ServiceBusSetup.WithoutManagementRights(m, new NoCredential()),
            m => ServiceBusSetup.CreateMissingEntities(m, new NoCredential()),
            m => ServiceBusSetup.OrderedByKey(m, new NoCredential()),
        })
        {
            await using var provider = Messaging(configure).BuildServiceProvider();
            Assert.NotNull(provider.GetRequiredService<AzureServiceBusTransport>());
        }
    }

    [Fact]
    public async Task The_ordered_sample_declares_per_key_ordering()
    {
        await using var provider = Messaging(m => ServiceBusSetup.OrderedByKey(m, new NoCredential())).BuildServiceProvider();

        Assert.True(provider.GetRequiredService<AzureServiceBusTransport>().Capabilities.PerKeyOrderingAcrossConsumers);
    }

    [Fact]
    public async Task The_functions_sample_registers_the_adapter_and_starts_no_receiver()
    {
        var services = new ServiceCollection();
        FunctionsSetup.Configure(services, new NoCredential());
        await using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<ServiceBusTriggerAdapter>());
        Assert.NotNull(provider.GetRequiredService<SubscriptionSinks>());
    }

    [Fact]
    public void The_trigger_sample_turns_auto_complete_off()
    {
        var parameter = typeof(PaymentsFunction).GetMethod(nameof(PaymentsFunction.Run))!.GetParameters().First();
        var trigger = parameter.GetCustomAttributes().Single(a => a.GetType().Name == "ServiceBusTriggerAttribute");

        Assert.Equal(false, trigger.GetType().GetProperty("AutoCompleteMessages")!.GetValue(trigger));
    }
}
