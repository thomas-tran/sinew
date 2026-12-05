using Microsoft.CodeAnalysis;

namespace Sinew.Generators;

/// <summary>Recognizes Sinew types by name, so the generator needs no reference to the Sinew assemblies.</summary>
internal static class SymbolMatching
{
    public static readonly SymbolDisplayFormat Fqn = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public const string UnitFqn = "global::Sinew.Unit";

    public static bool IsSinew(INamedTypeSymbol type, string name, int arity) =>
        type.Name == name
        && type.Arity == arity
        && type.ContainingNamespace is { Name: "Sinew", ContainingNamespace.IsGlobalNamespace: true };

    public static bool IsAttribute(AttributeData attribute, string name) =>
        attribute.AttributeClass is { } type && IsSinew(type, name, 0);

    public static string Display(ITypeSymbol type) => type.ToDisplayString(Fqn);

    /// <summary>True when generated code in this assembly can name the type: public or internal all the way up.</summary>
    public static bool IsNameable(INamedTypeSymbol type)
    {
        for (ISymbol? current = type; current is INamedTypeSymbol named; current = named.ContainingType)
        {
            if (named.IsGenericType || named.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
            {
                return false;
            }
        }

        return true;
    }
}
