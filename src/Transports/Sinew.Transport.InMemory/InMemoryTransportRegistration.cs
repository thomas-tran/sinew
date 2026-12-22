using System;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;

namespace Sinew.Transport.InMemory;

/// <summary>Registers the in-memory transport with the messaging builder.</summary>
public static class InMemoryTransportRegistration
{
    /// <summary>
    /// Sends outbox rows through an in-process broker. For tests and local development: messages are lost when the process ends, and
    /// only receivers in the same process see them. Resolve <see cref="InMemoryTransport"/> to subscribe.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="name">The transport name. Defaults to <c>memory</c>.</param>
    /// <returns>The same builder.</returns>
    public static SinewMessagingBuilder UseInMemoryTransport(this SinewMessagingBuilder builder, string name = "memory")
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        builder.Services.AddSingleton(sp => new InMemoryTransport(name, sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<ITransport>(static sp => sp.GetRequiredService<InMemoryTransport>());
        return builder;
    }

    /// <summary>
    /// Sends outbox rows through a transport the caller created. Give one <see cref="InMemoryTransport"/> to several service providers
    /// and they share its queues, as services share a broker. The transport reads the clock it was created with.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="transport">The transport to share. The caller owns it: no service provider disposes it.</param>
    /// <returns>The same builder.</returns>
    public static SinewMessagingBuilder UseSharedInMemoryTransport(this SinewMessagingBuilder builder, InMemoryTransport transport)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(transport);
        builder.Services.AddSingleton(transport);
        builder.Services.AddSingleton<ITransport>(transport);
        return builder;
    }
}
