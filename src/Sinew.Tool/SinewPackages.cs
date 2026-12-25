using System;
using System.Collections.Generic;

namespace Sinew.Tool;

/// <summary>
/// The packages of this repository, which are released together with one version. A list and not the prefix <c>Sinew.</c>, because
/// another publisher may use the prefix on nuget.org. A repository test compares it with the packable projects.
/// </summary>
internal static class SinewPackages
{
    public static IReadOnlySet<string> Ids { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Sinew",
        "Sinew.Abstractions",
        "Sinew.AspNetCore",
        "Sinew.ClaimCheck.AzureBlob",
        "Sinew.Compat.MediatR",
        "Sinew.Hosting.AzureContainerApps",
        "Sinew.Hosting.AzureMonitor",
        "Sinew.Interop",
        "Sinew.Messaging",
        "Sinew.Messaging.KeyVault",
        "Sinew.Store.CosmosDb",
        "Sinew.Store.EntityFrameworkCore",
        "Sinew.Store.PostgreSql",
        "Sinew.Testing",
        "Sinew.Testing.Conformance",
        "Sinew.Tool",
        "Sinew.Transport.AzureEventHubs",
        "Sinew.Transport.AzureFunctions",
        "Sinew.Transport.AzureServiceBus",
        "Sinew.Transport.AzureStorageQueues",
        "Sinew.Transport.InMemory",
        "Sinew.Transport.RabbitMq",
        "Sinew.Validation",
    };
}
