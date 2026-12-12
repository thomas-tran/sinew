using System;
using System.Collections.Generic;

namespace Sinew.Infrastructure;

/// <summary>What kind of message a route handles.</summary>
public enum RouteKind
{
    /// <summary>A command.</summary>
    Command = 0,

    /// <summary>A query.</summary>
    Query = 1,

    /// <summary>An event.</summary>
    Event = 2,

    /// <summary>A stream query.</summary>
    Stream = 3,
}

/// <summary>Who may reach a route.</summary>
public enum AccessLevel
{
    /// <summary>In-process only. Needs an established caller, nothing more.</summary>
    Internal = 0,

    /// <summary>Checked against the caller kinds and policy of <see cref="AccessAttribute"/>.</summary>
    Protected = 1,
}

/// <summary>The static facts about a route that the generator knows at compile time.</summary>
public sealed class RouteDescriptor
{
    /// <summary>Creates a descriptor. Called by generated code.</summary>
    /// <param name="id">The route ID, the message full name.</param>
    /// <param name="kind">The kind of message.</param>
    /// <param name="access">The access level.</param>
    /// <param name="policy">The policy to evaluate, or <see langword="null"/>.</param>
    /// <param name="callers">The caller kinds allowed on a protected route.</param>
    /// <param name="hasValidation">Whether any validator exists for the message.</param>
    /// <param name="hasResourceAuthorizer">Whether any resource authorizer exists for the message.</param>
    /// <param name="pipeline">The stages a dispatch passes through, in order, as the generator wrote them. Omitted for a descriptor built by hand.</param>
    public RouteDescriptor(
        string id,
        RouteKind kind,
        AccessLevel access = AccessLevel.Internal,
        string? policy = null,
        CallerKinds callers = CallerKinds.None,
        bool hasValidation = false,
        bool hasResourceAuthorizer = false,
        IReadOnlyList<string>? pipeline = null)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Kind = kind;
        Access = access;
        Policy = policy;
        Callers = callers;
        HasValidation = hasValidation;
        HasResourceAuthorizer = hasResourceAuthorizer;
        Pipeline = pipeline ?? [];
        ActivityName = "dispatch " + id;
    }

    internal string ActivityName { get; }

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

    /// <summary>
    /// The stages of a dispatch in execution order: <c>Telemetry</c>, <c>Admission</c>, <c>Access</c>, then
    /// <c>Validator:{type}</c>, <c>ResourceAuthorizer:{type}</c>, <c>Behavior:{type}</c>, <c>Before:{type}</c>,
    /// <c>Handler:{type}</c>, <c>After:{type}</c> and <c>Finally:{type}</c> for each one the message has. Type names are
    /// full names without <c>global::</c> and without generic arguments. Empty for a descriptor built by hand.
    /// </summary>
    public IReadOnlyList<string> Pipeline { get; }
}
