using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Sinew.Generators;

/// <summary>Reads <c>[HandlerLifetime]</c> from a type and the constructor facts needed to check the choice.</summary>
internal static class LifetimeReader
{
    public static LifetimeFact Read(INamedTypeSymbol type, bool hasHandler, out LocationInfo? ignored)
    {
        ignored = null;
        var attribute = type.GetAttributes().FirstOrDefault(a => SymbolMatching.IsAttribute(a, "HandlerLifetimeAttribute"));
        if (attribute is null)
        {
            return LifetimeFact.Scoped;
        }

        // A type is registered once, so a lifetime on a validator or hook would change a registration the attribute is not
        // documented to control. It is reported rather than honoured.
        if (!hasHandler)
        {
            ignored = LocationInfo.From(attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation());
            return LifetimeFact.Scoped;
        }

        // Any value that is not a defined member falls back to the lifetime that cannot be captured by anything.
        var kind = attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is int value
            ? value switch
            {
                1 => Lifetime.Singleton,
                2 => Lifetime.Transient,
                _ => Lifetime.Scoped,
            }
            : Lifetime.Scoped;

        return kind switch
        {
            Lifetime.Singleton => new LifetimeFact(kind, ConstructorDependencies(type), IsDisposable: false),
            Lifetime.Transient => new LifetimeFact(kind, EquatableArray<string>.Empty, IsDisposable(type)),
            _ => LifetimeFact.Scoped,
        };
    }

    public static bool IsHandler(ImplKind kind) =>
        kind is ImplKind.CommandHandler or ImplKind.QueryHandler or ImplKind.StreamQueryHandler or ImplKind.EventHandler;

    // The container picks the public constructor with the most parameters it can satisfy; the largest one is the best guess without knowing the registrations.
    private static EquatableArray<string> ConstructorDependencies(INamedTypeSymbol type) =>
        type.InstanceConstructors
            .Where(c => c.DeclaredAccessibility == Accessibility.Public)
            .OrderByDescending(c => c.Parameters.Length)
            .FirstOrDefault()?.Parameters
            .Select(p => SymbolMatching.Key(p.Type))
            .ToEquatableArray()
        ?? EquatableArray<string>.Empty;

    private static bool IsDisposable(INamedTypeSymbol type) =>
        type.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_IDisposable
            || i is { Name: "IAsyncDisposable", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } });
}

/// <summary>Build-time checks of lifetime choices. What cannot be seen from the declarations is left to the container's scope validation.</summary>
internal static class LifetimeRules
{
    // Services that AddSinew and the compatibility package register as scoped. A user registration cannot change that, so
    // a singleton that takes one is wrong whatever the host does.
    private static readonly HashSet<string> ScopedServices = new()
    {
        "global::Sinew.IDispatcher",
        "global::Sinew.ICallerContext",
        "global::Sinew.ICallerContextAccessor",
        "global::MediatR.IMediator",
        "global::MediatR.ISender",
        "global::MediatR.IPublisher",
    };

    public static void Check(IReadOnlyList<ImplFact> impls, ImmutableArray<RoutePlan> routes, ImmutableArray<EventPlan> events, ImmutableArray<BatchHandlerFact> batchHandlers, List<Diagnostic> diagnostics)
    {
        var registered = routes.SelectMany(r => r.Registered).Concat(events.SelectMany(e => e.Handlers)).ToList();
        var scopedTypes = new HashSet<string>(registered.Where(r => r.Lifetime == Lifetime.Scoped).Select(r => r.Type));
        var registeredTypes = new HashSet<string>(registered.Select(r => r.Type));

        foreach (var (type, lifetime, location) in impls
            .Where(i => registeredTypes.Contains(i.ImplFqn) && LifetimeReader.IsHandler(i.Kind))
            .Select(i => (i.ImplFqn, i.Lifetime, i.Location))
            .Concat(batchHandlers.Select(h => (h.ImplFqn, h.Lifetime, h.Location)))
            .GroupBy(h => h.ImplFqn, System.StringComparer.Ordinal)
            .Select(g => g.First()))
        {
            switch (lifetime.Kind)
            {
                case Lifetime.Singleton:
                    foreach (var dependency in lifetime.Dependencies.Where(d => ScopedServices.Contains(d) || scopedTypes.Contains(d)))
                    {
                        diagnostics.Add(Diagnostic.Create(
                            Diagnostics.SingletonWithScopedDependency, location?.ToLocation(), RoutePlanner.Short(type), RoutePlanner.Short(dependency)));
                    }

                    break;
                case Lifetime.Transient when lifetime.IsDisposable:
                    diagnostics.Add(Diagnostic.Create(Diagnostics.TransientDisposable, location?.ToLocation(), RoutePlanner.Short(type)));
                    break;
            }
        }
    }
}
