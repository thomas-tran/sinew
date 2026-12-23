using System;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Sinew.Generators;

/// <summary>What a type is, as far as the <c>class</c>, <c>struct</c>, <c>unmanaged</c> and <c>new()</c> constraints ask.</summary>
[Flags]
internal enum TypeTraits
{
    None = 0,
    ReferenceType = 1,

    /// <summary>A value type other than <see cref="Nullable{T}"/>, which the compiler refuses for a <c>struct</c> constraint.</summary>
    NonNullableValueType = 2,
    Unmanaged = 4,
    DefaultConstructible = 8,
}

internal static class TypeTraitsReader
{
    public static TypeTraits Read(ITypeSymbol type) =>
        KindOf(type)
        | (type.IsUnmanagedType ? TypeTraits.Unmanaged : TypeTraits.None)
        | (IsDefaultConstructible(type) ? TypeTraits.DefaultConstructible : TypeTraits.None);

    private static TypeTraits KindOf(ITypeSymbol type) =>
        !type.IsValueType ? TypeTraits.ReferenceType
        : type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T ? TypeTraits.None
        : TypeTraits.NonNullableValueType;

    // The compiler refuses new() for a type with required members, even a struct, unless the constructor says it sets them.
    private static bool IsDefaultConstructible(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol { IsAbstract: false, TypeKind: TypeKind.Class or TypeKind.Struct or TypeKind.Enum } named)
        {
            return false;
        }

        var constructor = named.InstanceConstructors.FirstOrDefault(c => c.Parameters.Length == 0 && c.DeclaredAccessibility == Accessibility.Public);
        return constructor is null
            ? named.IsValueType
            : !HasRequiredMembers(named) || constructor.GetAttributes().Any(a => a.AttributeClass?.Name == "SetsRequiredMembersAttribute");
    }

    private static bool HasRequiredMembers(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.GetMembers().Any(m => m is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true }))
            {
                return true;
            }
        }

        return false;
    }
}
