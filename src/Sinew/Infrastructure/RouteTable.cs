using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;

namespace Sinew.Infrastructure;

/// <summary>Maps a message type to its generated route. Built from every registered module the first time a dispatcher is resolved.</summary>
internal sealed class RouteTable
{
    private readonly FrozenDictionary<Type, Route> _routes;
    private readonly FrozenDictionary<Type, EventRoute[]> _events;

    public RouteTable(IEnumerable<Route> routes, IEnumerable<EventRoute> events)
    {
        _routes = IndexRoutes(routes);
        _events = IndexEvents(events);
    }

    /// <summary>The descriptor of every route and event route, for the manifest. Several event routes may share an ID.</summary>
    public IEnumerable<RouteDescriptor> Descriptors =>
        _routes.Values.Select(route => route.Descriptor).Concat(_events.Values.SelectMany(routes => routes).Select(route => route.Descriptor));

    // TryGetValue on the concrete type: the GetValueOrDefault extension goes through IReadOnlyDictionary, an interface call per dispatch.
    public Route? FindRoute(Type messageType) => _routes.TryGetValue(messageType, out var route) ? route : null;

    /// <summary>One route per module that has handlers for the event, in registration order.</summary>
    public EventRoute[] FindEventRoutes(Type eventType) => _events.TryGetValue(eventType, out var routes) ? routes : [];

    private static FrozenDictionary<Type, Route> IndexRoutes(IEnumerable<Route> routes)
    {
        var byType = new Dictionary<Type, Route>();
        foreach (var route in routes)
        {
            if (byType.TryGetValue(route.MessageType, out var existing) && existing.GetType() != route.GetType())
            {
                throw new InvalidOperationException(
                    $"{route.MessageType} has two routes ({existing.GetType()} and {route.GetType()}). Two modules handle the same message; remove one handler or one module registration.");
            }

            byType[route.MessageType] = route;
        }

        return byType.ToFrozenDictionary();
    }

    // Each module generates its own route for an event, so one event type may have several routes. Registering a module twice adds nothing.
    private static FrozenDictionary<Type, EventRoute[]> IndexEvents(IEnumerable<EventRoute> routes) =>
        routes
            .GroupBy(route => route.EventType)
            .ToFrozenDictionary(g => g.Key, g => g.DistinctBy(route => route.GetType()).ToArray());
}
