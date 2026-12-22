using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Sinew.Messaging;

/// <summary>
/// What the messaging configured with <c>AddSinewMessaging</c> sends and receives, and which identity needs which right on the broker.
/// Resolve it from the container of a host that is built but not started and write <see cref="ToJson"/> to a file, which
/// <c>sinew topology</c> shows and compares. Destinations and contracts exist only in the running configuration, so a built assembly
/// cannot be read for them as it is for routes.
/// </summary>
/// <remarks>
/// Resolving it creates the registered <see cref="ITransport"/>, which does not connect; no sender or receiver is created. It holds
/// what was declared on the builder: a receiver or sender the application creates itself is not in it. A contract counts as sent unless
/// it was added with <c>inboundOnly: true</c>, because nothing else says that a service only receives it.
/// </remarks>
public sealed class MessagingTopology
{
    private const string RelayIdentity = "relay";
    private const string ApplicationIdentity = "application";
    private const string ConsumerIdentityPrefix = "consumer:";

    private readonly TopologyDocument _document;

    private MessagingTopology(TopologyDocument document) => _document = document;

    /// <summary>
    /// The topology as JSON. The same configuration always gives the same text, so two files can be compared with a text diff. It has
    /// names only: no host name, connection string, credential or key.
    /// </summary>
    /// <returns>The JSON text, ending in a newline.</returns>
    public string ToJson() => MessagingTopologyJson.Write(_document);

    internal static MessagingTopology Create(
        ContractRegistry contracts, IReadOnlyList<SubscriptionRegistration> subscriptions, IReadOnlySet<string> directDestinations, int shards, ITransport transport)
    {
        var sends = contracts.Entries
            .Where(entry => !entry.InboundOnly)
            .Select(entry => new TopologySend(entry.Destination, entry.Key.Name, entry.Key.Version, entry.HasOrderingKey, entry.Encrypted, directDestinations.Contains(entry.Destination)))
            .OrderBy(send => send.Destination, StringComparer.Ordinal)
            .ThenBy(send => send.Contract, StringComparer.Ordinal)
            .ThenBy(send => send.Version)
            .ToArray();
        var descriptors = subscriptions.Select(subscription => subscription.ToDescriptor()).ToArray();
        return new MessagingTopology(new TopologyDocument(
            new TopologyTransport(transport.Name, Name(transport.Capabilities.Ordering)),
            sends,
            [.. descriptors
                .Select(d => new TopologySubscription(d.Subscription, d.Source, Name(d.Mode), d.Ordered))
                .OrderBy(s => s.Consumer, StringComparer.Ordinal)],
            DescribeAccess(sends, descriptors, shards, transport)));
    }

    private static TopologyAccess[] DescribeAccess(TopologySend[] sends, SubscriptionDescriptor[] subscriptions, int shards, ITransport transport)
    {
        var entities = transport as ITransportTopology ?? LogicalDestinations.Instance;
        IEnumerable<TopologyAccess> SendersOf(string identity, IEnumerable<TopologySend> sent) => sent
            .Select(send => send.Destination)
            .Distinct(StringComparer.Ordinal)
            .SelectMany(destination => entities.DescribeSender(new SenderDescriptor { Route = destination, Destination = destination, Shards = shards }))
            .Select(access => ToAccess(identity, access));

        // The relay keeps its right on a direct destination: scheduled and recurring messages of its contracts still go through the outbox.
        return [.. SendersOf(RelayIdentity, sends)
            .Concat(SendersOf(ApplicationIdentity, sends.Where(send => send.Direct)))
            .Concat(subscriptions.SelectMany(subscription => entities.DescribeReceiver(subscription)
                .Select(access => ToAccess(ConsumerIdentityPrefix + subscription.Subscription, access))))
            .Distinct()
            .OrderBy(access => access.Identity, StringComparer.Ordinal)
            .ThenBy(access => access.Right, StringComparer.Ordinal)
            .ThenBy(access => access.Kind, StringComparer.Ordinal)
            .ThenBy(access => access.Entity, StringComparer.Ordinal)];
    }

    private static TopologyAccess ToAccess(string identity, EntityAccess access) => new(identity, Name(access.Right), access.Kind, access.Entity);

    private static string Name<TEnum>(TEnum value)
        where TEnum : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    /// <summary>For a transport that does not name its entities: the destination as configured, so a reader sees that it is not a broker name.</summary>
    private sealed class LogicalDestinations : ITransportTopology
    {
        public static readonly LogicalDestinations Instance = new();

        public IReadOnlyList<EntityAccess> DescribeSender(SenderDescriptor route) => [new(EntityRight.Send, "destination", route.Destination)];

        public IReadOnlyList<EntityAccess> DescribeReceiver(SubscriptionDescriptor subscription) => [new(EntityRight.Receive, "destination", subscription.Source)];
    }
}
