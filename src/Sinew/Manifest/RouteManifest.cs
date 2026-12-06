using System;
using System.Collections.Generic;
using System.Linq;
using Sinew.Infrastructure;

namespace Sinew;

/// <summary>A read-only view of every route registered with <c>AddSinew()</c> and the generated module registrations.</summary>
public interface IRouteManifest
{
    /// <summary>One entry per route, ordered by route ID (ordinal). An event handled in several modules appears once.</summary>
    IReadOnlyList<RouteDescriptor> Routes { get; }

    /// <summary>
    /// The routes as JSON in the format that <c>sinew manifest</c> writes: the same routes always give the same text, so two
    /// manifests can be compared with a text diff.
    /// </summary>
    string ToJson();
}

internal sealed class RouteManifest : IRouteManifest
{
    private RouteManifest(RouteDescriptor[] routes) => Routes = routes;

    public IReadOnlyList<RouteDescriptor> Routes { get; }

    public string ToJson() => RouteManifestJson.Write(Routes);

    /// <summary>Builds the manifest from descriptors in any order, merging the event routes that several modules generate for one event.</summary>
    public static RouteManifest Create(IEnumerable<RouteDescriptor> descriptors)
    {
        var byId = new Dictionary<string, RouteDescriptor>(StringComparer.Ordinal);
        foreach (var descriptor in descriptors)
        {
            byId[descriptor.Id] = byId.TryGetValue(descriptor.Id, out var existing) ? Merge(existing, descriptor) : descriptor;
        }

        var routes = byId.Values.ToArray();
        Array.Sort(routes, static (a, b) => string.CompareOrdinal(a.Id, b.Id));
        return new RouteManifest(routes);
    }

    // Each module generates its own route for an event, with the handlers it contains. They describe one route to a reviewer.
    // Handlers are sorted because their order across modules is the registration order, which is not a fact about the code.
    private static RouteDescriptor Merge(RouteDescriptor first, RouteDescriptor second)
    {
        if (first.Kind != RouteKind.Event || second.Kind != RouteKind.Event)
        {
            throw new InvalidOperationException(
                $"Route '{first.Id}' is defined twice. Two handlers or two modules claim the same message; remove one.");
        }

        if (first.Access != second.Access || first.Policy != second.Policy || first.Callers != second.Callers)
        {
            throw new InvalidOperationException(
                $"Event '{first.Id}' has different access in two modules. The event type carries one [Access] attribute, so the modules were built against different versions of it; rebuild them against the same contracts.");
        }

        var gate = new List<string>();
        var handlers = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var stage in first.Pipeline.Concat(second.Pipeline))
        {
            if (stage.StartsWith(RouteManifestJson.HandlerPrefix, StringComparison.Ordinal))
            {
                handlers.Add(stage);
            }
            else if (!gate.Contains(stage))
            {
                gate.Add(stage);
            }
        }

        gate.AddRange(handlers);
        return new RouteDescriptor(first.Id, first.Kind, first.Access, first.Policy, first.Callers, first.HasValidation, first.HasResourceAuthorizer, gate);
    }
}
