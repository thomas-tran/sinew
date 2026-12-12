using System;
using System.Collections.Generic;
using System.Linq;
using Sinew.Infrastructure;

namespace Sinew.Tool;

/// <summary>How a difference between two manifests changes who can reach a route.</summary>
internal enum ChangeClass
{
    /// <summary>More callers, or weaker checks, can reach a route. Needs a security review.</summary>
    Widening,

    /// <summary>Fewer callers, or stronger checks. Safe, but the committed baseline is stale.</summary>
    Narrowing,

    /// <summary>A difference that does not change who can call a route (pipeline, validation, an internal route).</summary>
    Changed,
}

/// <summary>One difference between a baseline and the current manifest.</summary>
/// <param name="Class">The class of the change.</param>
/// <param name="Rule">The rule ID; A1 to A11 are the access rules of the manifest design page, R1 is for internal routes and kinds.</param>
/// <param name="RouteId">The route the change belongs to.</param>
/// <param name="Description">What changed, for a reviewer.</param>
internal sealed record ManifestChange(ChangeClass Class, string Rule, string RouteId, string Description);

/// <summary>
/// Compares two route manifests and classifies each difference. Widening is the class a reviewer must look at: a route that
/// callers could not reach before, a caller kind that was added, a weaker or missing policy, a resource authorizer that went away.
/// </summary>
internal static class ManifestDiff
{
    public static IReadOnlyList<ManifestChange> Compare(IReadOnlyList<RouteDescriptor> baseline, IReadOnlyList<RouteDescriptor> current)
    {
        var before = ById(baseline, "baseline");
        var after = ById(current, "current");

        var changes = new List<ManifestChange>();
        foreach (var id in before.Keys.Union(after.Keys).OrderBy(id => id, StringComparer.Ordinal))
        {
            var hasBefore = before.TryGetValue(id, out var was);
            var hasAfter = after.TryGetValue(id, out var now);
            if (hasBefore && hasAfter)
            {
                CompareRoute(was!, now!, changes);
            }
            else if (hasAfter)
            {
                changes.Add(RouteAdded(now!));
            }
            else
            {
                changes.Add(RouteRemoved(was!));
            }
        }

        return changes;
    }

    private static Dictionary<string, RouteDescriptor> ById(IReadOnlyList<RouteDescriptor> routes, string what)
    {
        var byId = new Dictionary<string, RouteDescriptor>(routes.Count, StringComparer.Ordinal);
        foreach (var route in routes)
        {
            if (!byId.TryAdd(route.Id, route))
            {
                throw new ToolException($"The {what} manifest lists the route '{route.Id}' more than once. Each route ID must be unique; regenerate the file with 'sinew manifest'.");
            }
        }

        return byId;
    }

    private static ManifestChange RouteAdded(RouteDescriptor route) => route.Access == AccessLevel.Protected
        ? new(ChangeClass.Widening, "A1", route.Id, $"route added, protected, callers: {Display.Callers(route.Callers)}{PolicyText(route.Policy)}")
        : new(ChangeClass.Changed, "R1", route.Id, "route added, internal");

    private static ManifestChange RouteRemoved(RouteDescriptor route) => route.Access == AccessLevel.Protected
        ? new(ChangeClass.Narrowing, "A10", route.Id, $"route removed, was protected, callers: {Display.Callers(route.Callers)}")
        : new(ChangeClass.Changed, "R1", route.Id, "route removed, was internal");

    private static void CompareRoute(RouteDescriptor was, RouteDescriptor now, List<ManifestChange> changes)
    {
        if (was.Kind != now.Kind)
        {
            changes.Add(new(ChangeClass.Changed, "R1", now.Id, $"kind: {was.Kind} -> {now.Kind}"));
        }

        CompareAccess(was, now, changes);

        if (was.HasResourceAuthorizer != now.HasResourceAuthorizer)
        {
            changes.Add(was.HasResourceAuthorizer
                ? new(ChangeClass.Widening, "A5", now.Id, "resource authorizer removed")
                : new(ChangeClass.Narrowing, "A10", now.Id, "resource authorizer added"));
        }

        if (was.HasValidation != now.HasValidation)
        {
            changes.Add(new(ChangeClass.Changed, "A11", now.Id, was.HasValidation ? "validation removed" : "validation added"));
        }

        ComparePipeline(was, now, changes);
    }

    private static void CompareAccess(RouteDescriptor was, RouteDescriptor now, List<ManifestChange> changes)
    {
        if (was.Access != now.Access)
        {
            changes.Add(now.Access == AccessLevel.Protected
                ? new(ChangeClass.Widening, "A1", now.Id, $"access: internal -> protected, callers: {Display.Callers(now.Callers)}{PolicyText(now.Policy)}")
                : new(ChangeClass.Narrowing, "A10", now.Id, "access: protected -> internal"));
            return;
        }

        // The caller list and policy only mean something on a protected route; the gate ignores them on an internal one.
        if (now.Access != AccessLevel.Protected)
        {
            return;
        }

        var added = now.Callers & ~was.Callers;
        if (added != CallerKinds.None)
        {
            changes.Add(new(ChangeClass.Widening, "A2", now.Id, $"callers: [{Display.Callers(was.Callers)}] -> [{Display.Callers(now.Callers)}], added {Display.Callers(added)}"));
        }

        var removed = was.Callers & ~now.Callers;
        if (removed != CallerKinds.None)
        {
            changes.Add(new(ChangeClass.Narrowing, "A10", now.Id, $"callers: [{Display.Callers(was.Callers)}] -> [{Display.Callers(now.Callers)}], removed {Display.Callers(removed)}"));
        }

        if (was.Policy != now.Policy)
        {
            changes.Add(now.Policy is null
                ? new(ChangeClass.Widening, "A4", now.Id, $"policy removed (was \"{was.Policy}\")")
                : was.Policy is null
                    ? new(ChangeClass.Narrowing, "A10", now.Id, $"policy added (\"{now.Policy}\")")
                    : new(ChangeClass.Widening, "A4", now.Id, $"policy: \"{was.Policy}\" -> \"{now.Policy}\" (a reviewer decides whether the new policy is weaker)"));
        }
    }

    private static void ComparePipeline(RouteDescriptor was, RouteDescriptor now, List<ManifestChange> changes)
    {
        if (was.Pipeline.SequenceEqual(now.Pipeline, StringComparer.Ordinal))
        {
            return;
        }

        var lines = now.Pipeline.Except(was.Pipeline, StringComparer.Ordinal).Select(stage => $"+ {stage}")
            .Concat(was.Pipeline.Except(now.Pipeline, StringComparer.Ordinal).Select(stage => $"- {stage}"))
            .ToList();
        if (lines.Count == 0)
        {
            lines.Add("stage order changed");
        }

        changes.Add(new(ChangeClass.Changed, "A11", now.Id, "pipeline: " + string.Join("; ", lines)));
    }

    private static string PolicyText(string? policy) => policy is null ? string.Empty : $", policy \"{policy}\"";
}
