using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Infrastructure;

/// <summary>
/// Runs the access steps of a dispatch (admission, caller, caller kinds, policy and resource authorization) without validation,
/// behaviors or the handler. The HTTP endpoint calls it before it answers a repeated idempotency key with the stored response, so a
/// caller whose access was withdrawn does not get that response. Internal: <c>Sinew.AspNetCore</c> reaches it through
/// <c>InternalsVisibleTo</c>.
/// </summary>
internal interface IAccessCheck
{
    /// <summary>Null when the caller may use the message's route; otherwise the problem a dispatch would have answered.</summary>
    ValueTask<DispatchProblem?> CheckAccessAsync(IMessage message, CancellationToken ct);
}
