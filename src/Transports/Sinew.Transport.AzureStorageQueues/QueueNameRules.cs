using System;

namespace Sinew.Transport.AzureStorageQueues;

/// <summary>The naming rules Azure Storage enforces for queues. Checked here so a bad name fails at startup with the rule, not as a 400 from the service.</summary>
internal static class QueueNameRules
{
    private const int MinLength = 3;
    private const int MaxLength = 63;

    /// <summary>Throws <see cref="ArgumentException"/> naming the destination and the broken rule when <paramref name="name"/> is not a valid queue name.</summary>
    public static void EnsureValid(string name, string destination)
    {
        var problem = Check(name);
        if (problem is not null)
        {
            throw new ArgumentException(
                $"Destination '{destination}' maps to the queue name '{name}', which Azure Storage does not accept: {problem}. " +
                "Queue names are 3 to 63 characters of lower-case letters, digits and single hyphens, starting and ending with a letter or digit. " +
                $"Add a {nameof(AzureStorageQueuesOptions.QueueNames)} entry for this destination or change {nameof(AzureStorageQueuesOptions.QueueNamePrefix)}.",
                nameof(destination));
        }
    }

    private static string? Check(string name)
    {
        if (name.Length < MinLength || name.Length > MaxLength)
        {
            return $"the name is {name.Length} characters, and it must be 3 to 63";
        }

        foreach (var c in name)
        {
            if (c is >= 'A' and <= 'Z')
            {
                return "it has upper-case letters, and it must be lower-case";
            }

            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
            {
                return $"it contains '{c}', and only lower-case letters, digits and hyphens are allowed";
            }
        }

        if (name[0] == '-' || name[^1] == '-')
        {
            return "it must start and end with a letter or digit, not a hyphen";
        }

        return name.Contains("--", StringComparison.Ordinal) ? "it has consecutive hyphens" : null;
    }
}
