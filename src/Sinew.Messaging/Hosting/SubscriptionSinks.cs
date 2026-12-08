using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Sinew.Messaging;

/// <summary>
/// The message sink of every <see cref="SinewMessagingBuilder.Subscribe"/> subscription, by consumer name. The consumer host hands the
/// same sink to the receiver it starts. A host that does not start receivers, such as an Azure Functions worker whose trigger delivers
/// the messages, resolves the sink here, so the pipeline (validation, inbox, handlers, failure policy) is the one a receiver would run.
/// </summary>
public sealed class SubscriptionSinks
{
    private readonly IServiceProvider _services;
    private readonly IReadOnlyList<SubscriptionRegistration> _subscriptions;
    private readonly ConcurrentDictionary<string, MessageConsumer> _sinks = new(StringComparer.Ordinal);

    internal SubscriptionSinks(IServiceProvider services, IReadOnlyList<SubscriptionRegistration> subscriptions)
    {
        _services = services;
        _subscriptions = subscriptions;
    }

    /// <summary>Gets the sink of one subscription. The same instance is returned on every call.</summary>
    /// <param name="consumer">The consumer name given to <see cref="SinewMessagingBuilder.Subscribe"/>.</param>
    /// <returns>The sink to deliver this subscription's messages to.</returns>
    /// <exception cref="ArgumentException">No subscription has this consumer name.</exception>
    public IMessageSink For(string consumer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        if (_sinks.TryGetValue(consumer, out var existing))
        {
            return existing;
        }

        var subscription = _subscriptions.FirstOrDefault(s => string.Equals(s.Consumer, consumer, StringComparison.Ordinal))
            ?? throw new ArgumentException(
                $"No subscription is named '{consumer}'. Declared consumers: {(_subscriptions.Count == 0 ? "none" : string.Join(", ", _subscriptions.Select(s => $"'{s.Consumer}'")))}. Declare it with Subscribe(destination, consumer).",
                nameof(consumer));
        return _sinks.GetOrAdd(consumer, _ => SubscriptionConsumers.Create(_services, subscription));
    }
}
