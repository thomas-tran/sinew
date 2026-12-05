using System;
using System.Collections.Generic;
using System.Security.Claims;

namespace Sinew;

/// <summary>The kind of caller that started a dispatch. Entry adapters set it from verified sources only.</summary>
public enum CallerKind
{
    /// <summary>A person, authenticated by a user token.</summary>
    User = 0,

    /// <summary>Another application, authenticated by an application token.</summary>
    Service = 1,

    /// <summary>A message consumer acting with its own workload identity.</summary>
    Workload = 2,

    /// <summary>Background work, with an audited reason.</summary>
    System = 3,

    /// <summary>An AI agent acting for a user.</summary>
    Agent = 4,

    /// <summary>A device verified by an IoT broker.</summary>
    Device = 5,
}

/// <summary>A set of <see cref="CallerKind"/> values, used by <see cref="AccessAttribute.Callers"/>.</summary>
[Flags]
public enum CallerKinds
{
    /// <summary>No caller kind.</summary>
    None = 0,

    /// <summary>See <see cref="CallerKind.User"/>.</summary>
    User = 1 << CallerKind.User,

    /// <summary>See <see cref="CallerKind.Service"/>.</summary>
    Service = 1 << CallerKind.Service,

    /// <summary>See <see cref="CallerKind.Workload"/>.</summary>
    Workload = 1 << CallerKind.Workload,

    /// <summary>See <see cref="CallerKind.System"/>.</summary>
    System = 1 << CallerKind.System,

    /// <summary>See <see cref="CallerKind.Agent"/>.</summary>
    Agent = 1 << CallerKind.Agent,

    /// <summary>See <see cref="CallerKind.Device"/>.</summary>
    Device = 1 << CallerKind.Device,

    /// <summary>Every caller kind.</summary>
    All = User | Service | Workload | System | Agent | Device,
}

/// <summary>Who is calling, for which tenant, with what deadline.</summary>
public interface ICallerContext
{
    /// <summary>The kind of caller.</summary>
    CallerKind Kind { get; }

    /// <summary>The user subject, or <see langword="null"/> when anonymous or not a user.</summary>
    string? UserId { get; }

    /// <summary>The service, workload, agent or device identity, or <see langword="null"/> for users.</summary>
    string? ServiceId { get; }

    /// <summary>The tenant the call runs for, if any.</summary>
    string? Tenant { get; }

    /// <summary>The time after which the call is no longer wanted, if the entry adapter set one.</summary>
    DateTimeOffset? Deadline { get; }

    /// <summary>For agents, the user the agent serves.</summary>
    string? ActingFor { get; }

    /// <summary>Verified claims of the caller. Never contains raw credentials.</summary>
    IReadOnlyList<Claim> Claims { get; }
}
