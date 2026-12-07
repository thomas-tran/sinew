using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Azure;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace Sinew.Transport.AzureServiceBus.Tests.Emulator;

/// <summary>Deletes the entities a test created. The emulator holds at most 50 queues and 50 topics, and the whole assembly shares it.</summary>
internal static class EmulatorCleanup
{
    /// <summary>Deletes each name as a queue or, when there is no such queue, as a topic (which removes its subscriptions). Names that exist as neither are ignored.</summary>
    /// <param name="admin">The management client.</param>
    /// <param name="names">Queue or topic names.</param>
    /// <returns>A task.</returns>
    public static async Task DeleteAsync(ServiceBusAdministrationClient admin, IEnumerable<string> names)
    {
        foreach (var name in names.Distinct(StringComparer.Ordinal))
        {
            if (!await TryDeleteAsync(() => admin.DeleteQueueAsync(name)))
            {
                await TryDeleteAsync(() => admin.DeleteTopicAsync(name));
            }
        }
    }

    private static async Task<bool> TryDeleteAsync(Func<Task<Response>> delete)
    {
        try
        {
            await delete();
            return true;
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessagingEntityNotFound)
        {
            return false;
        }
        catch (ArgumentException)
        {
            // The emulator answers a delete of an entity that does not exist with 400, which the client raises as an ArgumentException,
            // where a read answers entity-not-found. Either way there is nothing left to delete.
            return false;
        }
    }
}
