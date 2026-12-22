using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Sinew.Generators;

// Facts are plain values extracted from symbols. They never hold ISymbol, Compilation or syntax nodes, so
// Roslyn can compare them and skip downstream work when nothing relevant changed.

internal enum MessageKind
{
    Command,
    CommandWithoutResult,
    Query,
    StreamQuery,
    Event,
}

internal enum ImplKind
{
    CommandHandler,
    QueryHandler,
    StreamQueryHandler,
    EventHandler,
    Validator,
    ResourceAuthorizer,
    BeforeHook,
    AfterHook,
    FinallyHook,
}

/// <summary>How the module registers a type. Mirrors <c>Sinew.HandlerLifetime</c>; the generator reads the attribute by name.</summary>
internal enum Lifetime
{
    Scoped,
    Singleton,
    Transient,
}

/// <summary>A source location that is safe to keep in the pipeline.</summary>
internal sealed record LocationInfo(string FilePath, TextSpan Span, LinePositionSpan LineSpan)
{
    public Location ToLocation() => Location.Create(FilePath, Span, LineSpan);

    public static LocationInfo? From(Location? location) =>
        location is { IsInSource: true } ? new LocationInfo(location.SourceTree!.FilePath, location.SourceSpan, location.GetLineSpan().Span) : null;
}

internal sealed record AccessFact(string? Policy, int Callers);

internal sealed record ConstraintFact(TypeTraits Required, EquatableArray<string> TypeTemplates)
{
    public bool AreTraitsSatisfiedBy(TypeTraits actual) => (Required & actual) == Required;
}

/// <summary>An open generic behavior with the constraints needed to decide which messages it can close over.</summary>
/// <param name="ExplicitContractFormat">The interface to cast to, with {0} and {1} for the message and result, when the behavior implements it explicitly; otherwise null.</param>
/// <param name="IsStream">True for an <c>IStreamBehavior</c>, which applies to stream queries only; false for an <c>IBehavior</c>, which applies to commands and queries.</param>
internal sealed record BehaviorFact(string OpenTypeFormat, string Name, EquatableArray<ConstraintFact> Constraints, bool IsValid, string? ExplicitContractFormat = null, bool IsStream = false);

internal sealed record UseFact(BehaviorFact Behavior, int Order, LocationInfo? Location);

internal sealed record ApplyBehaviorFact(BehaviorFact Behavior, int Order, string Namespace, LocationInfo? Location);

internal sealed record MessageFact(
    string Fqn,
    string Namespace,
    MessageKind Kind,
    string ResultFqn,
    string ResultKey,
    TypeTraits Traits,
    TypeTraits ResultTraits,
    AccessFact? Access,
    int? PublishStrategy,
    EquatableArray<string> Ancestors,
    EquatableArray<UseFact> Uses,
    bool IsConcrete,
    EquatableArray<string> ResultAncestors = default);

/// <summary>The lifetime a type is registered with and the facts needed to check that choice at build time.</summary>
/// <param name="Dependencies">Constructor parameter types of the constructor DI prefers (the one with most parameters). Read for singletons only, where a scoped dependency is an error.</param>
/// <param name="IsDisposable">Read for transients only, where the container keeps every instance until its scope ends.</param>
internal sealed record LifetimeFact(Lifetime Kind, EquatableArray<string> Dependencies, bool IsDisposable)
{
    public static readonly LifetimeFact Scoped = new(Lifetime.Scoped, EquatableArray<string>.Empty, IsDisposable: false);
}

/// <summary>One handler interface (or hook, validator, authorizer) that a type implements.</summary>
/// <param name="ExplicitContract">The interface to cast to before calling, when the type implements it explicitly; otherwise null.</param>
/// <param name="Lifetime">How the type is registered; the same for every contract of one type.</param>
internal sealed record ImplFact(
    ImplKind Kind,
    string ImplFqn,
    MessageFact Message,
    string ResultFqn,
    string ResultKey,
    LocationInfo? Location,
    string? ExplicitContract,
    LifetimeFact Lifetime);

/// <summary>A type that generated code resolves from DI and calls, and how to reach its contract method.</summary>
internal sealed record ImplRef(string Type, string? ExplicitContract, Lifetime Lifetime = Lifetime.Scoped)
{
    /// <summary>Wraps <paramref name="instance"/> in a cast when the contract method is not public on the type.</summary>
    public string Receiver(string instance) => ExplicitContract is null ? instance : $"(({ExplicitContract}){instance})";
}

/// <summary>Everything the generator needs to know about one declared type.</summary>
/// <param name="DeclaredMessage">The message the type declares, if it is one.</param>
/// <param name="Location">Where the type is declared.</param>
/// <param name="Impls">The Sinew contracts the type implements.</param>
/// <param name="Name">Display name, used in diagnostics.</param>
/// <param name="IsNameable">False when generated code cannot refer to the type (private, protected or generic), so its impls are ignored and reported.</param>
/// <param name="IgnoredLifetime">Where a <c>[HandlerLifetime]</c> sits on a type that implements no handler contract, so it has no effect.</param>
/// <param name="OpenHandlers">The handler contracts of a generic class, to be closed over the closed messages of the project.</param>
/// <param name="BatchHandlers">The batch handler contracts of the type.</param>
internal sealed record TypeFacts(
    MessageFact? DeclaredMessage,
    LocationInfo? Location,
    EquatableArray<ImplFact> Impls,
    string Name,
    bool IsNameable,
    LocationInfo? IgnoredLifetime = null,
    EquatableArray<OpenHandlerFact> OpenHandlers = default,
    EquatableArray<BatchHandlerFact> BatchHandlers = default);

/// <param name="ModuleNameOverride">The <c>SinewModuleName</c> MSBuild property, when set; it replaces the name taken from the assembly.</param>
/// <param name="ReferencedEvents">Public concrete events declared in referenced assemblies that use Sinew, so a handler here for their base type or interface can be attached to them.</param>
internal sealed record AssemblyFacts(
    string AssemblyName,
    EquatableArray<ApplyBehaviorFact> Behaviors,
    string? ModuleNameOverride = null,
    EquatableArray<MessageFact> ReferencedEvents = default);
