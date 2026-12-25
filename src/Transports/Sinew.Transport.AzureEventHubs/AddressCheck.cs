using System;
using Azure.Storage.Blobs;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>Keeps secrets out of the addresses an application configures. No message repeats the value, because it may hold one.</summary>
internal static class AddressCheck
{
    public static void RequireNamespace(string fullyQualifiedNamespace)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullyQualifiedNamespace);
        if (fullyQualifiedNamespace.Contains('=', StringComparison.Ordinal) || fullyQualifiedNamespace.Contains(';', StringComparison.Ordinal) || fullyQualifiedNamespace.Contains("://", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Pass the namespace host name, for example contoso.servicebus.windows.net, not a connection string or a URL. This transport signs in with Microsoft Entra ID and accepts no secret.",
                nameof(fullyQualifiedNamespace));
        }
    }

    public static void RequireContainer(Uri checkpointContainerUri)
    {
        if (!checkpointContainerUri.IsAbsoluteUri || checkpointContainerUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("The checkpoint container needs an absolute https URI, https://{account}.blob.core.windows.net/{container}.", nameof(checkpointContainerUri));
        }

        if (checkpointContainerUri.Query.Length > 0 || checkpointContainerUri.UserInfo.Length > 0)
        {
            throw new ArgumentException(
                "The checkpoint container URI has a query or user information, such as a shared access signature. Leave it out: this transport signs in with Microsoft Entra ID.",
                nameof(checkpointContainerUri));
        }

        var parts = new BlobUriBuilder(checkpointContainerUri);
        if (parts.BlobContainerName.Length == 0 || parts.BlobName.Length > 0)
        {
            throw new ArgumentException("The checkpoint URI must name a container and nothing below it, https://{account}.blob.core.windows.net/{container}.", nameof(checkpointContainerUri));
        }
    }

    public static void RequireEmulator(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        if (!connectionString.Contains("UseDevelopmentEmulator=true", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "This overload is for the Event Hubs emulator and needs a connection string with UseDevelopmentEmulator=true. For a real namespace use UseAzureEventHubs(namespace, container, credential), which signs in with Microsoft Entra ID.",
                nameof(connectionString));
        }
    }

    public static void RequireStorageEmulator(string storageConnectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageConnectionString);
        if (!storageConnectionString.Contains("UseDevelopmentStorage=true", StringComparison.OrdinalIgnoreCase)
            && !storageConnectionString.Contains("AccountName=devstoreaccount1;", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "This overload is for the Azurite storage emulator and needs UseDevelopmentStorage=true or a connection string of its account devstoreaccount1. For a real account use UseAzureEventHubs(namespace, container, credential), which signs in with Microsoft Entra ID.",
                nameof(storageConnectionString));
        }
    }
}
