using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Sinew.Generators;

/// <summary>Turns <c>typeof(Behavior&lt;,&gt;)</c> arguments into facts that can be matched against messages without symbols.</summary>
internal static class BehaviorFactory
{
    public static BehaviorFact Create(TypedConstant typeArgument)
    {
        if (typeArgument.Value is not INamedTypeSymbol type || !type.IsUnboundGenericType)
        {
            return Invalid(typeArgument.Value?.ToString() ?? "?");
        }

        var definition = type.OriginalDefinition;
        if (definition.TypeParameters.Length != 2 || ContractOf(definition) is not { } contract || !TakesParametersInOrder(contract, definition))
        {
            return Invalid(definition.Name);
        }

        var open = type.ToDisplayString(SymbolMatching.Fqn);
        var format = open.Substring(0, open.LastIndexOf('<')) + "<{0}, {1}>";
        var constraints = definition.TypeParameters.Select(p => Constraint(p, definition.TypeParameters)).ToEquatableArray();
        return new BehaviorFact(format, definition.Name, constraints, IsValid: true, ExplicitContractFormat(definition, contract), IsStream: contract.Name == "IStreamBehavior");
    }

    // Same rule as for handlers: a method that is not public on the type is only reachable through the interface.
    private static string? ExplicitContractFormat(INamedTypeSymbol definition, INamedTypeSymbol contract)
    {
        var member = contract.GetMembers().OfType<IMethodSymbol>().FirstOrDefault();
        var implementation = member is null ? null : definition.FindImplementationForInterfaceMember(member) as IMethodSymbol;
        return implementation is { ExplicitInterfaceImplementations.Length: > 0 } ? Template(contract, definition.TypeParameters) : null;
    }

    private static BehaviorFact Invalid(string name) =>
        new(string.Empty, name, EquatableArray<ConstraintFact>.Empty, IsValid: false);

    // A behavior serves commands and queries (IBehavior) or stream queries (IStreamBehavior), never both.
    private static INamedTypeSymbol? ContractOf(INamedTypeSymbol definition) =>
        definition.AllInterfaces.FirstOrDefault(i => SymbolMatching.IsSinew(i, "IBehavior", 2) || SymbolMatching.IsSinew(i, "IStreamBehavior", 2));

    // Generated code closes the behavior as Behavior<Message, Result>, so the contract must be implemented over exactly those parameters.
    private static bool TakesParametersInOrder(INamedTypeSymbol contract, INamedTypeSymbol definition) =>
        SymbolEqualityComparer.Default.Equals(contract.TypeArguments[0], definition.TypeParameters[0])
        && SymbolEqualityComparer.Default.Equals(contract.TypeArguments[1], definition.TypeParameters[1]);

    internal static ConstraintFact Constraint(ITypeParameterSymbol parameter, IReadOnlyList<ITypeParameterSymbol> parameters) =>
        new(
            RequiredTraits(parameter),
            parameter.ConstraintTypes.Select(t => Template(t, parameters)).ToEquatableArray());

    private static TypeTraits RequiredTraits(ITypeParameterSymbol parameter) =>
        (parameter.HasReferenceTypeConstraint ? TypeTraits.ReferenceType : TypeTraits.None)
        | (parameter.HasValueTypeConstraint ? TypeTraits.NonNullableValueType : TypeTraits.None)
        | (parameter.HasUnmanagedTypeConstraint ? TypeTraits.NonNullableValueType | TypeTraits.Unmanaged : TypeTraits.None)
        | (parameter.HasConstructorConstraint ? TypeTraits.DefaultConstructible : TypeTraits.None);

    // Renders a constraint with {0} and {1} where the behavior's own type parameters appear, so it can be
    // compared as text against the interfaces and base types of a concrete message.
    internal static string Template(ITypeSymbol type, IReadOnlyList<ITypeParameterSymbol> parameters)
    {
        if (type is ITypeParameterSymbol parameter)
        {
            return "{" + parameters.ToList().FindIndex(p => SymbolEqualityComparer.Default.Equals(p, parameter)) + "}";
        }

        if (type is INamedTypeSymbol { IsGenericType: true } generic)
        {
            var unbound = generic.ConstructUnboundGenericType().ToDisplayString(SymbolMatching.Fqn);
            var prefix = unbound.Substring(0, unbound.LastIndexOf('<'));
            return prefix + "<" + string.Join(", ", generic.TypeArguments.Select(a => Template(a, parameters))) + ">";
        }

        return SymbolMatching.Display(type);
    }
}
