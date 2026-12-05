using System.Linq;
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

    /// <summary>
    /// A text for deciding whether two result types are the same type. It ignores what the compiler ignores: nullable
    /// reference annotations and tuple element names. Not for emitting code; use <see cref="Display"/> for that.
    /// </summary>
    public static string Key(ITypeSymbol type) => type switch
    {
        INamedTypeSymbol { IsTupleType: true } tuple => "(" + string.Join(", ", tuple.TupleElements.Select(e => Key(e.Type))) + ")",
        IArrayTypeSymbol array => Key(array.ElementType) + "[" + new string(',', array.Rank - 1) + "]",
        INamedTypeSymbol { IsGenericType: true, ContainingType: null or { IsGenericType: false } } generic =>
            generic.OriginalDefinition.ToDisplayString(PlainFqn) + "<" + string.Join(", ", generic.TypeArguments.Select(Key)) + ">",
        _ => type.ToDisplayString(PlainFqn),
    };

    /// <summary>True when the type can be used where a <c>new()</c> constraint is declared: a struct, or a concrete class with a public parameterless constructor.</summary>
    public static bool HasDefaultConstructor(ITypeSymbol type) =>
        type.IsValueType
        || type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false } named
            && named.InstanceConstructors.Any(c => c.Parameters.Length == 0 && c.DeclaredAccessibility == Accessibility.Public);

    private static readonly SymbolDisplayFormat PlainFqn = SymbolDisplayFormat.FullyQualifiedFormat;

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
