using System;
using System.Diagnostics.Metrics;
using Azure.Core;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sinew.Messaging;

namespace Sinew.Transport.AzureServiceBus;

/// <summary>Registers the Azure Service Bus transport with the messaging builder.</summary>
public static class AzureServiceBusRegistration
{
    /// <summary>
    /// Sends outbox rows through Azure Service Bus and authenticates with Microsoft Entra ID. With no credential it uses
    /// <c>DefaultAzureCredential</c>, which is managed identity in Azure and the developer's signed-in account locally. No secret is
    /// accepted. The identity needs <c>Azure Service Bus Data Sender</c> and <c>Azure Service Bus Data Receiver</c> on the entities it uses,
    /// and <c>Azure Service Bus Data Owner</c> for the management calls of <see cref="ServiceBusTopologyMode.Existing"/> and
    /// <see cref="ServiceBusTopologyMode.CreateMissing"/> (or <see cref="ServiceBusTopologyMode.ExistingUnchecked"/> to do without). Resolve
    /// <see cref="AzureServiceBusTransport"/> to subscribe.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="fullyQualifiedNamespace">The namespace host name, for example <c>contoso.servicebus.windows.net</c>. Not a connection string.</param>
    /// <param name="credential">The Entra ID credential, or <see langword="null"/> for <c>DefaultAzureCredential</c>.</param>
    /// <param name="configure">Maps destinations to entities and changes the options, or <see langword="null"/> for the defaults.</param>
    /// <param name="name">The transport name. Defaults to <c>service-bus</c>.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentException">The namespace looks like a connection string or a URL.</exception>
    public static SinewMessagingBuilder UseAzureServiceBus(
        this SinewMessagingBuilder builder,
        string fullyQualifiedNamespace,
        TokenCredential? credential = null,
        Action<AzureServiceBusOptions>? configure = null,
        string name = "service-bus")
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(fullyQualifiedNamespace);
        if (fullyQualifiedNamespace.Contains('=', StringComparison.Ordinal) || fullyQualifiedNamespace.Contains(';', StringComparison.Ordinal) || fullyQualifiedNamespace.Contains("://", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Pass the namespace host name, for example contoso.servicebus.windows.net, not a connection string or a URL. This transport signs in with Microsoft Entra ID and accepts no secret.",
                nameof(fullyQualifiedNamespace));
        }

        return builder.Register(
            name,
            configure,
            () => new ServiceBusClient(fullyQualifiedNamespace, credential ?? new DefaultAzureCredential()),
            () => new ServiceBusAdministrationClient(fullyQualifiedNamespace, credential ?? new DefaultAzureCredential()));
    }

    /// <summary>
    /// For the Service Bus emulator and local development only. Connects with the emulator's connection string, which must contain
    /// <c>UseDevelopmentEmulator=true</c>; a connection string for a real namespace is refused so that no shared access key ends up in
    /// configuration. The emulator has no Microsoft Entra ID, so this is the only way to reach it. For the management API the emulator
    /// listens on its own port (5300 by default), so pass a second connection string for it when the topology is checked or created.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="connectionString">The emulator connection string for sending and receiving.</param>
    /// <param name="administrationConnectionString">The emulator connection string with the management port, or <see langword="null"/> to reuse <paramref name="connectionString"/>.</param>
    /// <param name="configure">Maps destinations to entities and changes the options, or <see langword="null"/> for the defaults.</param>
    /// <param name="name">The transport name. Defaults to <c>service-bus-emulator</c>.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentException">A connection string is not an emulator connection string.</exception>
    public static SinewMessagingBuilder UseAzureServiceBusEmulator(
        this SinewMessagingBuilder builder,
        string connectionString,
        string? administrationConnectionString = null,
        Action<AzureServiceBusOptions>? configure = null,
        string name = "service-bus-emulator")
    {
        ArgumentNullException.ThrowIfNull(builder);
        RequireEmulator(connectionString, nameof(connectionString));
        if (administrationConnectionString is not null)
        {
            RequireEmulator(administrationConnectionString, nameof(administrationConnectionString));
        }

        return builder.Register(
            name,
            configure,
            () => new ServiceBusClient(connectionString),
            () => new ServiceBusAdministrationClient(administrationConnectionString ?? connectionString));
    }

    private static void RequireEmulator(string connectionString, string parameter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString, parameter);
        if (!connectionString.Contains("UseDevelopmentEmulator=true", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "This overload is for the Service Bus emulator and needs a connection string with UseDevelopmentEmulator=true. For a real namespace use UseAzureServiceBus(namespace, credential), which signs in with Microsoft Entra ID.",
                parameter);
        }
    }

    private static SinewMessagingBuilder Register(
        this SinewMessagingBuilder builder,
        string name,
        Action<AzureServiceBusOptions>? configure,
        Func<ServiceBusClient> createClient,
        Func<ServiceBusAdministrationClient> createAdministration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var options = new AzureServiceBusOptions();
        configure?.Invoke(options);
        var checksTopology = options.Topology != ServiceBusTopologyMode.ExistingUnchecked;

        builder.Services.AddSingleton(sp => new AzureServiceBusTransport(
            name,
            createClient(),
            checksTopology ? createAdministration() : null,
            options,
            sp.GetService<TimeProvider>(),
            sp.GetService<IMeterFactory>(),
            sp.GetService<ILogger<AzureServiceBusTransport>>()));
        builder.Services.AddSingleton<ITransport>(static sp => sp.GetRequiredService<AzureServiceBusTransport>());
        if (checksTopology)
        {
            builder.Services.AddSingleton<IHostedService>(static sp => new ServiceBusTopologyCheck(sp.GetRequiredService<AzureServiceBusTransport>()));
        }

        return builder;
    }
}
