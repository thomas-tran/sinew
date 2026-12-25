using System;
using System.Buffers;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>The names Event Hubs accepts. A name also becomes part of an address, so a separator in it could reach another entity.</summary>
internal static class EntityNames
{
    public const string DefaultConsumerGroup = "$Default";

    private const int MaxHubLength = 256;
    private const int MaxConsumerGroupLength = 50;

    private static readonly SearchValues<char> Allowed = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789.-_");

    public static void RequireHub(string name, string parameter)
    {
        if (!IsValid(name, MaxHubLength))
        {
            throw new ArgumentException(
                $"'{name}' is not a valid event hub name. Use at most {MaxHubLength} letters, digits, periods, hyphens and underscores, starting and ending with a letter or digit, " +
                "or map the destination to the event hub with Hub(destination, hubName).",
                parameter);
        }
    }

    public static void RequireConsumerGroup(string name, string parameter)
    {
        if (!string.Equals(name, DefaultConsumerGroup, StringComparison.OrdinalIgnoreCase) && !IsValid(name, MaxConsumerGroupLength))
        {
            throw new ArgumentException(
                $"'{name}' is not a valid consumer group name. Use {DefaultConsumerGroup}, or at most {MaxConsumerGroupLength} letters, digits, periods, hyphens and underscores, starting and ending with a letter or digit, " +
                "or map the consumer to the group with ConsumerGroup(destination, consumer, consumerGroup).",
                parameter);
        }
    }

    private static bool IsValid(string name, int maxLength) =>
        name.Length > 0 && name.Length <= maxLength && !name.AsSpan().ContainsAnyExcept(Allowed) && char.IsAsciiLetterOrDigit(name[0]) && char.IsAsciiLetterOrDigit(name[^1]);
}
