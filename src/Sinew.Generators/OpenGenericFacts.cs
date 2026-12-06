namespace Sinew.Generators;

// Facts for open-generic handlers. Like every fact they are plain values: a handler is described by a pattern over its own
// type parameters, a message by the closed type as written in source, and matching them is done later by the planner.

/// <summary>
/// The structure of a type, enough to match a handler's declared message against a closed message type. A node is
/// either a type parameter of the handler (<see cref="Parameter"/> is its index), or a closed type with its arguments.
/// </summary>
/// <param name="Display">Fully qualified name for generated code.</param>
/// <param name="Key">Identity for comparing types: ignores nullable annotations and tuple element names, like <see cref="SymbolMatching.Key"/>.</param>
/// <param name="Definition">Key of the generic definition (<c>Create&lt;T&gt;</c>); the same as <see cref="Key"/> when the type is not generic.</param>
/// <param name="Arguments">The type arguments in order; empty when the type is not generic.</param>
/// <param name="Parameter">Index of the handler type parameter this node stands for, or -1 for a type.</param>
/// <param name="IsNameable">False when generated code cannot name the type or one of its arguments (private, protected, or not a type).</param>
internal sealed record TypeShape(
    string Display,
    string Key,
    string Definition,
    EquatableArray<TypeShape> Arguments,
    int Parameter,
    bool IsValueType,
    bool HasDefaultConstructor,
    EquatableArray<string> Ancestors,
    bool IsNameable)
{
    /// <summary>Stands in for a shape that could not be built, on a handler that is reported instead of used.</summary>
    public static readonly TypeShape None = new(string.Empty, string.Empty, string.Empty, EquatableArray<TypeShape>.Empty, -1, false, false, EquatableArray<string>.Empty, false);

    public bool IsParameter => Parameter >= 0;

    public static TypeShape ForParameter(string name, int index) =>
        new(name, name, name, EquatableArray<TypeShape>.Empty, index, false, false, EquatableArray<string>.Empty, true);

    /// <summary>A shape that has no arguments, built from what a message fact already knows.</summary>
    public static TypeShape ForMessage(MessageFact message) =>
        new(message.Fqn, message.Fqn, message.Fqn, EquatableArray<TypeShape>.Empty, -1, message.IsValueType, message.HasDefaultConstructor, message.Ancestors, true);
}

/// <summary>One handler contract of a generic handler class, with the class's type parameters left open.</summary>
/// <param name="Name">The class as written, <c>CreateHandler&lt;T&gt;</c>, for diagnostics.</param>
/// <param name="TypeFormat">The class with <c>{0}</c>, <c>{1}</c>... where its type parameters go.</param>
/// <param name="Message">The message the contract handles, in terms of the type parameters.</param>
/// <param name="Result">The result the contract returns; null for a contract without one.</param>
/// <param name="Constraints">The constraints of each type parameter, in declaration order.</param>
/// <param name="ExplicitContractFormat">The interface to cast to, with the same placeholders, when the class implements it explicitly; otherwise null.</param>
/// <param name="Unsupported">Why this contract cannot be closed, or null. A reported handler gets no routes.</param>
internal sealed record OpenHandlerFact(
    ImplKind Kind,
    string Name,
    string TypeFormat,
    TypeShape Message,
    TypeShape? Result,
    EquatableArray<ConstraintFact> Constraints,
    string? ExplicitContractFormat,
    LifetimeFact Lifetime,
    LocationInfo? Location,
    string? Unsupported);

/// <summary>A closed generic message type that is written in source, such as <c>Create&lt;Product&gt;</c>.</summary>
/// <param name="Message">The message fact of the closed type, as for any other message.</param>
/// <param name="Shape">The type and its arguments.</param>
/// <param name="Result">The result type of the message; null for a command without a result and for an event.</param>
/// <param name="IsDeclaredHere">True when the open type is declared in this compilation, which decides whether a missing handler is this project's error.</param>
/// <param name="Location">Where the name is written.</param>
internal sealed record ClosedMessageFact(MessageFact Message, TypeShape Shape, TypeShape? Result, bool IsDeclaredHere, LocationInfo? Location)
{
    // The same type written with and without nullable annotations is one type at run time, so it must be one route.
    public string Key => Shape.Key;
}
