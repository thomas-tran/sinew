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
}
