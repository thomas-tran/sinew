using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Sinew.Generators;

/// <summary>Builds a <see cref="MessageFact"/> from a type that implements one of the Sinew message interfaces.</summary>
internal static class MessageFactory
{
    private const int DefaultCallers = 1 | 2 | 4; // User | Service | Workload, as AccessAttribute.Callers defaults.

    public static MessageFact? TryCreate(INamedTypeSymbol type)
    {
        if (!TryGetKind(type, out var kind, out var result, out var resultIsValueType))
        {
            return null;
        }

        return new MessageFact(
            SymbolMatching.Display(type),
            type.ContainingNamespace.IsGlobalNamespace ? string.Empty : type.ContainingNamespace.ToDisplayString(),
            kind,
            result,
            type.IsValueType,
            resultIsValueType,
            ReadAccess(type),
            ReadPublishStrategy(type),
            Ancestors(type),
            ReadUses(type),
            IsConcrete: !type.IsAbstract && type.TypeKind is TypeKind.Class or TypeKind.Struct);
    }

    /// <summary>A fact that only names the type: enough to match it against the ancestors of a message.</summary>
    public static MessageFact Reference(INamedTypeSymbol type) =>
        new(
            SymbolMatching.Display(type),
            type.ContainingNamespace.IsGlobalNamespace ? string.Empty : type.ContainingNamespace.ToDisplayString(),
            MessageKind.Command,
            SymbolMatching.UnitFqn,
            type.IsValueType,
            ResultIsValueType: true,
            Access: null,
            PublishStrategy: null,
            Ancestors(type),
            System.Array.Empty<UseFact>().ToEquatableArray(),
            IsConcrete: false);

    private static bool TryGetKind(INamedTypeSymbol type, out MessageKind kind, out string result, out bool resultIsValueType)
    {
        INamedTypeSymbol? Find(string name, int arity) => type.AllInterfaces.FirstOrDefault(i => SymbolMatching.IsSinew(i, name, arity));

        (kind, result, resultIsValueType) = (default, SymbolMatching.UnitFqn, true);

        if (Find("ICommand", 1) is { } command)
        {
            (kind, result, resultIsValueType) = (MessageKind.Command, SymbolMatching.Display(command.TypeArguments[0]), command.TypeArguments[0].IsValueType);
        }
        else if (Find("IQuery", 1) is { } query)
        {
            (kind, result, resultIsValueType) = (MessageKind.Query, SymbolMatching.Display(query.TypeArguments[0]), query.TypeArguments[0].IsValueType);
        }
        else if (Find("ICommand", 0) is not null)
        {
            kind = MessageKind.CommandWithoutResult;
        }
        else if (Find("IEvent", 0) is not null)
        {
            kind = MessageKind.Event;
        }
        else
        {
            return false;
        }

        return true;
    }

    private static AccessFact? ReadAccess(INamedTypeSymbol type)
    {
        var attribute = type.GetAttributes().FirstOrDefault(a => SymbolMatching.IsAttribute(a, "AccessAttribute"));
        if (attribute is null)
        {
            return null;
        }

        var policy = NamedArgument(attribute, "Policy") as string;
        var callers = NamedArgument(attribute, "Callers") is int value ? value : DefaultCallers;
        return new AccessFact(policy, callers);
    }

    private static int? ReadPublishStrategy(INamedTypeSymbol type)
    {
        var attribute = type.GetAttributes().FirstOrDefault(a => SymbolMatching.IsAttribute(a, "PublishStrategyAttribute"));
        return attribute is { ConstructorArguments.Length: 1 } && attribute.ConstructorArguments[0].Value is int strategy ? strategy : null;
    }

    private static EquatableArray<UseFact> ReadUses(INamedTypeSymbol type) =>
        type.GetAttributes()
            .Where(a => SymbolMatching.IsAttribute(a, "UseAttribute") && a.ConstructorArguments.Length == 1)
            .Select(a => new UseFact(
                BehaviorFactory.Create(a.ConstructorArguments[0]),
                NamedArgument(a, "Order") is int order ? order : 0,
                LocationInfo.From(a.ApplicationSyntaxReference?.GetSyntax().GetLocation())))
            .ToEquatableArray();

    private static EquatableArray<string> Ancestors(INamedTypeSymbol type)
    {
        var names = new SortedSet<string>(System.StringComparer.Ordinal);
        foreach (var i in type.AllInterfaces)
        {
            names.Add(SymbolMatching.Display(i));
        }

        for (var baseType = type.BaseType; baseType is { SpecialType: not SpecialType.System_Object }; baseType = baseType.BaseType)
        {
            names.Add(SymbolMatching.Display(baseType));
        }

        return names.ToEquatableArray();
    }

    private static object? NamedArgument(AttributeData attribute, string name) =>
        attribute.NamedArguments.FirstOrDefault(a => a.Key == name).Value.Value;
}
