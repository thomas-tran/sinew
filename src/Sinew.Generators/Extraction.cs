using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Sinew.Generators;

/// <summary>Reads declared types and assembly attributes into facts.</summary>
internal static class Extraction
{
    public static TypeFacts? ReadType(INamedTypeSymbol type)
    {
        if (type.IsAbstract || type.TypeKind is not (TypeKind.Class or TypeKind.Struct))
        {
            return null;
        }

        if (type.IsGenericType)
        {
            return OpenGenericReader.ReadGenericType(type);
        }

        var nameable = SymbolMatching.IsNameable(type);
        var declared = nameable ? MessageFactory.TryCreate(type) : null;
        var impls = type.AllInterfaces.Select(i => ReadImpl(type, i)).OfType<ImplFact>().ToEquatableArray();
        var batchHandlers = nameable ? BatchHandlerReader.Read(type) : EquatableArray<BatchHandlerFact>.Empty;
        if (declared is null && impls.Count == 0 && batchHandlers.Count == 0)
        {
            return null;
        }

        var lifetime = LifetimeReader.Read(type, batchHandlers.Count > 0 || impls.Any(i => LifetimeReader.IsHandler(i.Kind)), out var ignoredLifetime);
        if (lifetime != LifetimeFact.Scoped)
        {
            impls = impls.Select(i => i with { Lifetime = lifetime }).ToEquatableArray();
            batchHandlers = batchHandlers.Select(h => h with { Lifetime = lifetime }).ToEquatableArray();
        }

        return new TypeFacts(declared, LocationInfo.From(type.Locations.FirstOrDefault()), impls, type.Name, nameable, ignoredLifetime, BatchHandlers: batchHandlers);
    }

    public static AssemblyFacts ReadAssembly(Compilation compilation)
    {
        var behaviors = compilation.Assembly.GetAttributes()
            .Where(a => SymbolMatching.IsAttribute(a, "ApplyBehaviorAttribute") && a.ConstructorArguments.Length == 1)
            .Select(a => new ApplyBehaviorFact(
                BehaviorFactory.Create(a.ConstructorArguments[0]),
                a.NamedArguments.FirstOrDefault(n => n.Key == "Order").Value.Value is int order ? order : 0,
                a.NamedArguments.FirstOrDefault(n => n.Key == "Namespace").Value.Value as string ?? string.Empty,
                LocationInfo.From(a.ApplicationSyntaxReference?.GetSyntax().GetLocation())))
            .ToEquatableArray();

        return new AssemblyFacts(compilation.AssemblyName ?? "Module", behaviors, ReferencedEvents: ReadReferencedEvents(compilation));
    }

    // Only assemblies that themselves reference Sinew.Abstractions can declare events, so the framework and unrelated
    // libraries are never walked. Walking the rest costs time on every compilation, which is why the result is facts
    // that compare equal: later steps stay cached when nothing in the references changed.
    private static EquatableArray<MessageFact> ReadReferencedEvents(Compilation compilation) =>
        compilation.SourceModule.ReferencedAssemblySymbols
            .Where(a => a.Modules.Any(m => m.ReferencedAssemblies.Any(r => r.Name == "Sinew.Abstractions")))
            .SelectMany(a => TypesIn(a.GlobalNamespace))
            .Where(t => t is { DeclaredAccessibility: Accessibility.Public, IsAbstract: false, IsGenericType: false } && t.TypeKind is TypeKind.Class or TypeKind.Struct)
            .Select(MessageFactory.TryCreate)
            .OfType<MessageFact>()
            .Where(m => m.Kind == MessageKind.Event)
            .OrderBy(m => m.Fqn, System.StringComparer.Ordinal)
            .ToEquatableArray();

    private static IEnumerable<INamedTypeSymbol> TypesIn(INamespaceSymbol ns)
    {
        foreach (var member in ns.GetMembers())
        {
            if (member is INamespaceSymbol child)
            {
                foreach (var type in TypesIn(child))
                {
                    yield return type;
                }
            }
            else if (member is INamedTypeSymbol named && SymbolMatching.IsNameable(named))
            {
                yield return named;
            }
        }
    }

    private static ImplFact? ReadImpl(INamedTypeSymbol type, INamedTypeSymbol contract)
    {
        if (contract.ContainingNamespace is not { Name: "Sinew", ContainingNamespace.IsGlobalNamespace: true }
            || !TryClassify(contract, out var kind, out var resultIndex)
            || contract.TypeArguments[0] is not INamedTypeSymbol messageType
            || MessageFor(kind, messageType) is not { } message)
        {
            return null;
        }

        var result = resultIndex is { } index ? SymbolMatching.Display(contract.TypeArguments[index]) : SymbolMatching.UnitFqn;
        var resultKey = resultIndex is { } at ? SymbolMatching.Key(contract.TypeArguments[at]) : SymbolMatching.UnitFqn;
        return new ImplFact(kind, SymbolMatching.Display(type), message, result, resultKey, LocationInfo.From(type.Locations.FirstOrDefault()), ExplicitContractOf(type, contract), LifetimeFact.Scoped);
    }

    // A method that is not public on the type cannot be called directly, so the generated call goes through the interface.
    internal static string? ExplicitContractOf(INamedTypeSymbol type, INamedTypeSymbol contract)
    {
        var member = contract.GetMembers().OfType<IMethodSymbol>().FirstOrDefault();
        var implementation = member is null ? null : type.FindImplementationForInterfaceMember(member) as IMethodSymbol;
        return implementation is { ExplicitInterfaceImplementations.Length: > 0 } ? SymbolMatching.Display(contract) : null;
    }

    // Validators, authorizers and hooks may target a plain interface or base type shared by several messages. Handlers may not.
    private static MessageFact? MessageFor(ImplKind kind, INamedTypeSymbol messageType) =>
        MessageFactory.TryCreate(messageType)
        ?? (kind is ImplKind.CommandHandler or ImplKind.QueryHandler or ImplKind.StreamQueryHandler or ImplKind.EventHandler ? null : MessageFactory.Reference(messageType));

    // resultIndex is the type argument that carries the result type; null when the contract has no result.
    internal static bool TryClassify(INamedTypeSymbol contract, out ImplKind kind, out int? resultIndex)
    {
        (kind, resultIndex) = (default, null);
        var match = Contracts.FirstOrDefault(c => SymbolMatching.IsSinew(contract, c.Name, c.Arity));
        if (match.Name is null)
        {
            return false;
        }

        (kind, resultIndex) = (match.Kind, match.ResultIndex);
        return true;
    }

    private static readonly ImmutableArray<(string Name, int Arity, ImplKind Kind, int? ResultIndex)> Contracts =
    [
        ("ICommandHandler", 1, ImplKind.CommandHandler, null),
        ("ICommandHandler", 2, ImplKind.CommandHandler, 1),
        ("IQueryHandler", 2, ImplKind.QueryHandler, 1),
        ("IStreamQueryHandler", 2, ImplKind.StreamQueryHandler, 1),
        ("IEventHandler", 1, ImplKind.EventHandler, null),
        ("IValidator", 1, ImplKind.Validator, null),
        ("IResourceAuthorizer", 1, ImplKind.ResourceAuthorizer, null),
        ("IBeforeHandler", 1, ImplKind.BeforeHook, null),
        ("IAfterHandler", 2, ImplKind.AfterHook, 1),
        ("IFinallyHandler", 1, ImplKind.FinallyHook, null),
    ];
}
