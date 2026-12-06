using System;
using System.ComponentModel;

namespace Sinew.Infrastructure;

/// <summary>
/// One route of this assembly, as the source generator saw it. Emitted into the assembly so that <c>Sinew.Tool</c> can read
/// the routes from metadata alone, without loading the assembly or running any of its code. The arguments are the same
/// facts as the <see cref="RouteDescriptor"/> of the generated route.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class SinewRouteAttribute : Attribute
{
    /// <summary>Creates the attribute. Called by generated code.</summary>
    /// <param name="id">The route ID.</param>
    /// <param name="kind">The kind of message.</param>
    /// <param name="access">The access level.</param>
    /// <param name="policy">The policy to evaluate, or <see langword="null"/>.</param>
    /// <param name="callers">The caller kinds allowed on a protected route.</param>
    /// <param name="hasValidation">Whether any validator exists for the message.</param>
    /// <param name="hasResourceAuthorizer">Whether any resource authorizer exists for the message.</param>
    /// <param name="pipeline">The stages of a dispatch, as in <see cref="RouteDescriptor.Pipeline"/>.</param>
    public SinewRouteAttribute(
        string id,
        RouteKind kind,
        AccessLevel access,
        string? policy,
        CallerKinds callers,
        bool hasValidation,
        bool hasResourceAuthorizer,
        string[] pipeline)
    {
        Id = id;
        Kind = kind;
        Access = access;
        Policy = policy;
        Callers = callers;
        HasValidation = hasValidation;
        HasResourceAuthorizer = hasResourceAuthorizer;
        Pipeline = pipeline;
    }

    /// <summary>The route ID.</summary>
    public string Id { get; }

    /// <summary>The kind of message.</summary>
    public RouteKind Kind { get; }

    /// <summary>The access level.</summary>
    public AccessLevel Access { get; }

    /// <summary>The policy to evaluate, or <see langword="null"/>.</summary>
    public string? Policy { get; }

    /// <summary>The caller kinds allowed on a protected route.</summary>
    public CallerKinds Callers { get; }

    /// <summary>Whether any validator exists for the message.</summary>
    public bool HasValidation { get; }

    /// <summary>Whether any resource authorizer exists for the message.</summary>
    public bool HasResourceAuthorizer { get; }

    /// <summary>The stages of a dispatch.</summary>
#pragma warning disable CA1819 // An attribute argument is an array; there is no collection type to expose instead.
    public string[] Pipeline { get; }
#pragma warning restore CA1819
}
