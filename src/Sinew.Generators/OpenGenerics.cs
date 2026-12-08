using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sinew.Generators;

/// <summary>Builds <see cref="TypeShape"/>s from symbols.</summary>
internal static class TypeShapes
{
    /// <summary>
    /// The shape of <paramref name="type"/>, with each of <paramref name="parameters"/> left as a variable. Returns null, and
    /// sets <paramref name="problem"/>, when the type cannot be matched structurally: a type parameter that is not one of
    /// <paramref name="parameters"/>, or one inside an array, tuple or type nested in a generic type.
    /// </summary>
    public static TypeShape? Create(ITypeSymbol type, IReadOnlyList<ITypeParameterSymbol> parameters, ref string? problem)
    {
        if (type is ITypeParameterSymbol parameter)
        {
            var index = IndexOf(parameters, parameter);
            if (index >= 0)
            {
                return TypeShape.ForParameter(parameter.Name, index);
            }

            problem ??= $"type parameter '{parameter.Name}' is not a type parameter of the handler";
            return null;
        }

        if (type is INamedTypeSymbol { IsGenericType: true, IsTupleType: false } generic && generic.ContainingType is null or { IsGenericType: false })
        {
            var arguments = new List<TypeShape>();
            foreach (var argument in generic.TypeArguments)
            {
                if (Create(argument, parameters, ref problem) is not { } shape)
                {
                    return null;
                }

                arguments.Add(shape);
            }

            return new TypeShape(
                SymbolMatching.Display(type),
                SymbolMatching.Key(type),
                generic.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                arguments.ToEquatableArray(),
                -1,
                type.IsValueType,
                SymbolMatching.HasDefaultConstructor(type),
                AncestorsOf(type),
                IsNameable(type));
        }

        if (ContainsTypeParameter(type))
        {
            problem ??= $"it uses a type parameter inside '{SymbolMatching.Display(type)}', an array, tuple or type nested in a generic type, which Sinew cannot match";
            return null;
        }

        return new TypeShape(
            SymbolMatching.Display(type),
            SymbolMatching.Key(type),
            SymbolMatching.Key(type),
            EquatableArray<TypeShape>.Empty,
            -1,
            type.IsValueType,
            SymbolMatching.HasDefaultConstructor(type),
            AncestorsOf(type),
            IsNameable(type));
    }

    private static int IndexOf(IReadOnlyList<ITypeParameterSymbol> parameters, ITypeParameterSymbol parameter)
    {
        for (var i = 0; i < parameters.Count; i++)
        {
            if (SymbolEqualityComparer.Default.Equals(parameters[i], parameter))
            {
                return i;
            }
        }

        return -1;
    }

    private static EquatableArray<string> AncestorsOf(ITypeSymbol type) =>
        type is INamedTypeSymbol named ? MessageFactory.Ancestors(named) : EquatableArray<string>.Empty;

    // Public or internal all the way up, for the type and every argument. A private nested type cannot be written in generated code.
    private static bool IsNameable(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => IsNameable(array.ElementType),
        INamedTypeSymbol named => named.TypeKind != TypeKind.Error
            && named.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal
            && (named.ContainingType is null || IsNameable(named.ContainingType))
            && named.TypeArguments.All(IsNameable),
        _ => false,
    };

    private static bool ContainsTypeParameter(ITypeSymbol type) => type switch
    {
        ITypeParameterSymbol => true,
        IArrayTypeSymbol array => ContainsTypeParameter(array.ElementType),
        IPointerTypeSymbol pointer => ContainsTypeParameter(pointer.PointedAtType),
        INamedTypeSymbol named => named.TypeArguments.Any(ContainsTypeParameter) || (named.ContainingType is not null && ContainsTypeParameter(named.ContainingType)),
        _ => false,
    };
}

/// <summary>Reads generic handler classes and the closed generic messages written in source.</summary>
internal static class OpenGenericReader
{
    /// <summary>
    /// A generic class that implements Sinew contracts. Its handler contracts are kept as patterns to close later; anything
    /// else about it (a generic validator, hook or authorizer, a class nested in a generic type) is reported as unusable.
    /// </summary>
    public static TypeFacts? ReadGenericType(INamedTypeSymbol type)
    {
        var handlers = new List<(INamedTypeSymbol Contract, ImplKind Kind, int? ResultIndex)>();
        var hasOtherContract = false;
        foreach (var contract in type.AllInterfaces)
        {
            if (contract.ContainingNamespace is not { Name: "Sinew", ContainingNamespace.IsGlobalNamespace: true }
                || !Extraction.TryClassify(contract, out var kind, out var resultIndex))
            {
                continue;
            }

            if (LifetimeReader.IsHandler(kind))
            {
                handlers.Add((contract, kind, resultIndex));
            }
            else
            {
                hasOtherContract = true;
            }
        }

        if (handlers.Count == 0 && !hasOtherContract)
        {
            return null;
        }

        var location = LocationInfo.From(type.Locations.FirstOrDefault());
        if (hasOtherContract || !IsReachable(type))
        {
            return new TypeFacts(null, location, EquatableArray<ImplFact>.Empty, type.Name, IsNameable: false);
        }

        var lifetime = LifetimeReader.Read(type, hasHandler: true, out _);
        var open = handlers.Select(h => ReadHandler(type, h.Contract, h.Kind, h.ResultIndex, lifetime, location)).ToEquatableArray();
        return new TypeFacts(null, location, EquatableArray<ImplFact>.Empty, type.Name, IsNameable: true, OpenHandlers: open);
    }

    /// <summary>
    /// A closed generic message type named at <paramref name="node"/>, or null when the name is not a closed message:
    /// a method, an open or unbound type, a type that is not a message, or one with a type parameter among its arguments.
    /// </summary>
    public static ClosedMessageFact? ReadClosedMessage(GenericNameSyntax node, SemanticModel model, CancellationToken ct)
    {
        // Generic methods and unbound names (typeof(Create<>)) are the common cases that are not types; skipping them
        // here saves a semantic query for each.
        if (node.IsUnboundGenericName || IsMethodName(node))
        {
            return null;
        }

        if (model.GetSymbolInfo(node, ct).Symbol is not INamedTypeSymbol { IsGenericType: true, IsAbstract: false, TypeKind: TypeKind.Class or TypeKind.Struct } type)
        {
            return null;
        }

        string? problem = null;
        if (TypeShapes.Create(type, [], ref problem) is not { } shape || MessageFactory.TryCreate(type) is not { } message)
        {
            return null;
        }

        var resultType = ResultTypeOf(type);
        var result = resultType is null ? null : TypeShapes.Create(resultType, [], ref problem);
        var declaredHere = SymbolEqualityComparer.Default.Equals(type.OriginalDefinition.ContainingAssembly, model.Compilation.Assembly);
        return new ClosedMessageFact(message, shape, result, declaredHere, LocationInfo.From(node.GetLocation()));
    }

    private static bool IsMethodName(GenericNameSyntax node) =>
        node.Parent is InvocationExpressionSyntax || node.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax } access && access.Name == node;

    private static ITypeSymbol? ResultTypeOf(INamedTypeSymbol message) =>
        message.AllInterfaces
            .FirstOrDefault(i => SymbolMatching.IsSinew(i, "ICommand", 1) || SymbolMatching.IsSinew(i, "IQuery", 1) || SymbolMatching.IsSinew(i, "IStreamQuery", 1))
            ?.TypeArguments[0];

    // Generated code names the class with type arguments, so the class and every type around it must be public or internal and
    // the containers must not be generic: their arguments would have to be inferred as well.
    private static bool IsReachable(INamedTypeSymbol type)
    {
        var containerIsGeneric = false;
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal) || containerIsGeneric)
            {
                return false;
            }

            // Only the class itself may be generic: a generic container would add type arguments nothing can infer.
            containerIsGeneric = current.ContainingType is { IsGenericType: true };
        }

        return true;
    }

    private static OpenHandlerFact ReadHandler(INamedTypeSymbol type, INamedTypeSymbol contract, ImplKind kind, int? resultIndex, LifetimeFact lifetime, LocationInfo? location)
    {
        var parameters = type.TypeParameters;
        string? problem = null;
        var message = TypeShapes.Create(contract.TypeArguments[0], parameters, ref problem);
        var result = resultIndex is { } index ? TypeShapes.Create(contract.TypeArguments[index], parameters, ref problem) : null;
        if (problem is null && message is not null)
        {
            problem = Validate(kind, parameters, message, result);
        }

        var unbound = type.ConstructUnboundGenericType().ToDisplayString(SymbolMatching.Fqn);
        var format = unbound.Substring(0, unbound.LastIndexOf('<')) + "<" + string.Join(", ", parameters.Select((_, i) => "{" + i + "}")) + ">";
        var explicitContract = Extraction.ExplicitContractOf(type, contract) is null ? null : BehaviorFactory.Template(contract, parameters);

        return new OpenHandlerFact(
            kind,
            type.Name + "<" + string.Join(", ", parameters.Select(p => p.Name)) + ">",
            format,
            message ?? TypeShape.None,
            result,
            parameters.Select(p => BehaviorFactory.Constraint(p, parameters)).ToEquatableArray(),
            explicitContract,
            lifetime,
            location,
            problem);
    }

    private static string? Validate(ImplKind kind, IReadOnlyList<ITypeParameterSymbol> parameters, TypeShape message, TypeShape? result)
    {
        // A bare parameter as the message would make the class the handler of every command or query. Events are different:
        // the same shape is how one handler is written for every event that satisfies a constraint.
        if (kind != ImplKind.EventHandler && message.IsParameter)
        {
            return $"its message is the bare type parameter '{message.Display}'. A command or query handler must handle a generic message such as Create<T>; a bare type parameter would make it the handler of every message";
        }

        var used = new HashSet<int>();
        Collect(message, used);
        if (result is not null)
        {
            Collect(result, used);
        }

        foreach (var (parameter, index) in parameters.Select((p, i) => (p, i)))
        {
            if (!used.Contains(index))
            {
                return $"type parameter '{parameter.Name}' does not appear in the message or result it handles, so it cannot be inferred from a closed message type";
            }

            if (parameter.HasUnmanagedTypeConstraint)
            {
                return $"type parameter '{parameter.Name}' has an unmanaged constraint, which Sinew cannot check from the closed type";
            }
        }

        return null;
    }

    private static void Collect(TypeShape shape, HashSet<int> used)
    {
        if (shape.IsParameter)
        {
            used.Add(shape.Parameter);
        }

        foreach (var argument in shape.Arguments)
        {
            Collect(argument, used);
        }
    }
}

/// <summary>Closes generic handlers over the closed messages of the project. Pure: facts in, handler facts and diagnostics out.</summary>
internal static class OpenGenericCloser
{
    private sealed record Candidate(MessageFact Message, TypeShape Shape, TypeShape? Result);

    /// <summary>One entry per closed type, however many times and however annotated it is written, in a stable order.</summary>
    public static IReadOnlyList<ClosedMessageFact> Distinct(IEnumerable<ClosedMessageFact> messages) =>
        messages
            .GroupBy(m => m.Key)
            .Select(g => g
                .OrderBy(m => m.Message.Fqn, System.StringComparer.Ordinal)
                .ThenBy(m => m.Location?.FilePath, System.StringComparer.Ordinal)
                .ThenBy(m => m.Location?.Span.Start ?? 0)
                .First() with { IsDeclaredHere = g.Any(m => m.IsDeclaredHere) })
            .OrderBy(m => m.Message.Fqn, System.StringComparer.Ordinal)
            .ToList();

    /// <param name="handlers">Every generic handler contract in the project.</param>
    /// <param name="messages">Closed generic messages written in the project, one per type.</param>
    /// <param name="events">Every concrete event the project knows, for handlers written for a bare type parameter.</param>
    public static IReadOnlyList<ImplFact> Close(
        IReadOnlyList<OpenHandlerFact> handlers,
        IReadOnlyList<ClosedMessageFact> messages,
        IReadOnlyList<MessageFact> events,
        List<Diagnostic> diagnostics)
    {
        var closed = new List<ImplFact>();
        var usedClasses = new HashSet<string>();

        foreach (var handler in handlers)
        {
            if (handler.Unsupported is { } reason)
            {
                diagnostics.Add(Diagnostic.Create(Diagnostics.UnsupportedOpenHandler, handler.Location?.ToLocation(), handler.Name, reason));
                continue;
            }

            var candidates = handler.Message.IsParameter
                ? events.Select(e => new Candidate(e, TypeShape.ForMessage(e), null))
                : messages.Select(m => new Candidate(m.Message, m.Shape, m.Result));

            foreach (var candidate in candidates.Where(c => KindMatches(handler, c.Message.Kind)))
            {
                if (TryBind(handler, candidate) is not { } bindings)
                {
                    continue;
                }

                usedClasses.Add(handler.TypeFormat);
                if (!candidate.Shape.IsNameable)
                {
                    diagnostics.Add(Diagnostic.Create(
                        Diagnostics.UnsupportedOpenHandler,
                        handler.Location?.ToLocation(),
                        handler.Name,
                        $"it cannot be closed over '{RoutePlanner.Short(candidate.Message.Fqn)}' because a type argument is private or protected, so generated code cannot name it"));
                    continue;
                }

                closed.Add(new ImplFact(
                    handler.Kind,
                    Fill(handler.TypeFormat, bindings),
                    candidate.Message,
                    candidate.Message.ResultFqn,
                    candidate.Message.ResultKey,
                    handler.Location,
                    handler.ExplicitContractFormat is { } contract ? Fill(contract, bindings) : null,
                    handler.Lifetime));
            }
        }

        // One warning per class, not per contract, and only for classes that were usable: an unsupported one has its own error.
        foreach (var unused in handlers.Where(h => h.Unsupported is null && !usedClasses.Contains(h.TypeFormat)).GroupBy(h => h.TypeFormat).Select(g => g.First()))
        {
            diagnostics.Add(Diagnostic.Create(Diagnostics.OpenHandlerNeverClosed, unused.Location?.ToLocation(), unused.Name));
        }

        return closed;
    }

    // The contract and the message must be of the same kind: the interface constraints of the contracts already guarantee it for
    // a pattern with arguments, but a bare type parameter would otherwise be tried against every event.
    private static bool KindMatches(OpenHandlerFact handler, MessageKind message) => handler.Kind switch
    {
        ImplKind.EventHandler => message == MessageKind.Event,
        ImplKind.QueryHandler => message == MessageKind.Query,
        ImplKind.StreamQueryHandler => message == MessageKind.StreamQuery,
        _ => handler.Result is null ? message == MessageKind.CommandWithoutResult : message == MessageKind.Command,
    };

    private static TypeShape[]? TryBind(OpenHandlerFact handler, Candidate candidate)
    {
        var bindings = new TypeShape?[handler.Constraints.Count];
        if (!Unify(handler.Message, candidate.Shape, bindings)
            || (handler.Result is not null && (candidate.Result is null || !Unify(handler.Result, candidate.Result, bindings)))
            || bindings.Any(b => b is null))
        {
            return null;
        }

        var bound = bindings.Select(b => b!).ToArray();
        return Satisfies(handler, bound) ? bound : null;
    }

    private static bool Unify(TypeShape pattern, TypeShape closed, TypeShape?[] bindings)
    {
        if (pattern.IsParameter)
        {
            if (bindings[pattern.Parameter] is { } bound)
            {
                return bound.Key == closed.Key;
            }

            bindings[pattern.Parameter] = closed;
            return true;
        }

        if (pattern.Arguments.Count == 0)
        {
            return closed.Arguments.Count == 0 && pattern.Key == closed.Key;
        }

        if (pattern.Definition != closed.Definition || pattern.Arguments.Count != closed.Arguments.Count)
        {
            return false;
        }

        for (var i = 0; i < pattern.Arguments.Count; i++)
        {
            if (!Unify(pattern.Arguments[i], closed.Arguments[i], bindings))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Satisfies(OpenHandlerFact handler, TypeShape[] bindings)
    {
        for (var i = 0; i < bindings.Length; i++)
        {
            var (constraint, bound) = (handler.Constraints[i], bindings[i]);
            if (!BehaviorMatcher.SatisfiesKind(constraint, bound.IsValueType, bound.HasDefaultConstructor)
                || constraint.TypeTemplates.Select(t => Fill(t, bindings)).Any(required => required != bound.Display && !bound.Ancestors.Contains(required)))
            {
                return false;
            }
        }

        return true;
    }

    private static string Fill(string format, TypeShape[] bindings)
    {
        for (var i = 0; i < bindings.Length; i++)
        {
            format = format.Replace("{" + i + "}", bindings[i].Display);
        }

        return format;
    }
}
