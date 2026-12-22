using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sinew.Generators;

/// <summary>One <c>Sinew.Messaging.IBatchHandler&lt;T&gt;</c> that a class implements.</summary>
/// <param name="ContractFqn">The contract type as generated code writes it.</param>
/// <param name="ContractKey">Identity of the contract type, see <see cref="SymbolMatching.Key"/>.</param>
internal sealed record BatchHandlerFact(string ImplFqn, string ContractFqn, string ContractKey, LifetimeFact Lifetime, LocationInfo? Location);

/// <summary>Finds batch handlers, and the registrations of them that the project writes itself.</summary>
internal static class BatchHandlerReader
{
    public const string InterfaceName = "IBatchHandler";

    // A handler that generated code cannot create is not reported: it may be registered by hand, and it was before the generator knew batches.
    public static EquatableArray<BatchHandlerFact> Read(INamedTypeSymbol type) =>
        type.TypeKind != TypeKind.Class || IsFileLocal(type)
            ? EquatableArray<BatchHandlerFact>.Empty
            : type.AllInterfaces
                .Where(i => IsBatchHandler(i) && TypeShapes.IsNameable(i.TypeArguments[0]))
                .Select(i => new BatchHandlerFact(
                    SymbolMatching.Display(type),
                    SymbolMatching.Display(i.TypeArguments[0]),
                    SymbolMatching.Key(i.TypeArguments[0]),
                    LifetimeFact.Scoped,
                    LocationInfo.From(type.Locations.FirstOrDefault())))
                .ToEquatableArray();

    private static bool IsFileLocal(INamedTypeSymbol type) => type.IsFileLocal || (type.ContainingType is { } outer && IsFileLocal(outer));

    public static bool IsCandidateRegistration(SyntaxNode node) =>
        node is GenericNameSyntax { Identifier.ValueText: InterfaceName, TypeArgumentList.Arguments.Count: 1 };

    /// <summary>
    /// The key of the contract when <paramref name="name"/> is written in a call that registers a service, for example
    /// <c>services.AddScoped&lt;IBatchHandler&lt;OrderPlaced&gt;, ImportOrders&gt;()</c>; otherwise null.
    /// </summary>
    public static string? ReadRegistration(GenericNameSyntax name, SemanticModel model, CancellationToken ct) =>
        name.FirstAncestorOrSelf<InvocationExpressionSyntax>() is { } call
        && model.GetSymbolInfo(call, ct).Symbol is IMethodSymbol method
        && RegistersServices(method)
        && model.GetSymbolInfo(name, ct).Symbol is INamedTypeSymbol contract
        && IsBatchHandler(contract)
        && contract.TypeArguments[0] is not ITypeParameterSymbol
            ? SymbolMatching.Key(contract.TypeArguments[0])
            : null;

    private static bool IsBatchHandler(INamedTypeSymbol type) =>
        type is
        {
            Name: InterfaceName,
            Arity: 1,
            ContainingNamespace: { Name: "Messaging", ContainingNamespace: { Name: "Sinew", ContainingNamespace.IsGlobalNamespace: true } },
        };

    private static bool RegistersServices(IMethodSymbol method) =>
        IsDependencyInjection(method.ContainingType, "ServiceDescriptor")
        || ((method.ReducedFrom ?? method).Parameters.FirstOrDefault()?.Type is INamedTypeSymbol first && IsDependencyInjection(first, "IServiceCollection"));

    private static bool IsDependencyInjection(INamedTypeSymbol type, string name) =>
        type.Name == name
        && type.ContainingNamespace is { Name: "DependencyInjection", ContainingNamespace: { Name: "Extensions", ContainingNamespace: { Name: "Microsoft", ContainingNamespace.IsGlobalNamespace: true } } };
}

/// <summary>Decides which batch handlers the module registers, and writes the registrations.</summary>
internal static class BatchHandlerPlanner
{
    // Sinew.Messaging looks for this key after a registration without one (DiscoveredBatchHandlers.Key), so what a user registers wins.
    private const string ServiceKey = "\"Sinew.BatchHandler\"";

    private const string DependencyInjection = "global::Microsoft.Extensions.DependencyInjection.";
    private const string DescriptorExtensions = DependencyInjection + "Extensions.ServiceCollectionDescriptorExtensions.";

    public static ImmutableArray<BatchHandlerFact> Plan(IEnumerable<BatchHandlerFact> handlers, ImmutableArray<string> registeredByHand, List<Diagnostic> diagnostics)
    {
        var planned = new List<BatchHandlerFact>();
        foreach (var contract in handlers.Where(h => !registeredByHand.Contains(h.ContractKey)).GroupBy(h => h.ContractKey, StringComparer.Ordinal))
        {
            var candidates = contract.OrderBy(h => h.ImplFqn, StringComparer.Ordinal).ToList();
            if (candidates.Count == 1)
            {
                planned.Add(candidates[0]);
                continue;
            }

            var names = string.Join(", ", candidates.Select(h => RoutePlanner.Short(h.ImplFqn)));
            diagnostics.AddRange(candidates.Skip(1).Select(h => Diagnostic.Create(
                Diagnostics.MultipleBatchHandlers, h.Location?.ToLocation(), RoutePlanner.Short(h.ContractFqn), candidates.Count, names)));
        }

        return [.. planned.OrderBy(h => h.ImplFqn, StringComparer.Ordinal).ThenBy(h => h.ContractFqn, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The registration statements. A handler is made by a factory, so a container that validates its registrations on build does not
    /// fail over a batch handler that this host never subscribes.
    /// </summary>
    /// <param name="handlers">The planned handlers.</param>
    /// <param name="registered">Types the module has already registered as themselves.</param>
    public static IEnumerable<string> Registrations(ImmutableArray<BatchHandlerFact> handlers, IEnumerable<string> registered)
    {
        if (handlers.IsEmpty)
        {
            yield break;
        }

        // An obsolete contract that is still being drained must not add a warning to a file the user cannot edit.
        yield return "#pragma warning disable CS0612, CS0618";
        var known = new HashSet<string>(registered);
        foreach (var handler in handlers)
        {
            var create = $"{DependencyInjection}ActivatorUtilities.CreateInstance<{handler.ImplFqn}>(provider)";
            if (handler.Lifetime.Kind == Lifetime.Singleton)
            {
                if (known.Add(handler.ImplFqn))
                {
                    yield return $"{DescriptorExtensions}TryAddSingleton<{handler.ImplFqn}>(services, static provider => {create});";
                }

                // One instance for every contract the type handles, events included.
                create = $"{DependencyInjection}ServiceProviderServiceExtensions.GetRequiredService<{handler.ImplFqn}>(provider)";
            }

            yield return $"{DescriptorExtensions}TryAddEnumerable(services, {DependencyInjection}ServiceDescriptor.Keyed{handler.Lifetime.Kind}<global::Sinew.Messaging.IBatchHandler<{handler.ContractFqn}>, {handler.ImplFqn}>({ServiceKey}, static (provider, _) => {create}));";
        }

        yield return "#pragma warning restore CS0612, CS0618";
    }
}
