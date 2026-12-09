using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Sinew;

namespace DocSamples.Refunds;

// #region refund-data
public sealed record RefundCase(Guid OrderId, decimal Paid, string Carrier, string TrackingStatus);

public sealed record RefundDecision(Guid OrderId, decimal Amount, string ApprovedBy);

/// <summary>Open refund cases and approved refunds, in memory. A real service would read Orders, Shipping and Payments.</summary>
public sealed class RefundDesk
{
    private readonly ConcurrentDictionary<Guid, RefundCase> _cases = new();
    private readonly ConcurrentDictionary<Guid, RefundDecision> _approved = new();

    public void Open(RefundCase refundCase) => _cases[refundCase.OrderId] = refundCase;

    public RefundCase? Find(Guid orderId) => _cases.GetValueOrDefault(orderId);

    public RefundDecision? Approved(Guid orderId) => _approved.GetValueOrDefault(orderId);

    public bool TryApprove(RefundDecision decision) => _approved.TryAdd(decision.OrderId, decision);
}
// #endregion refund-data

// #region refund-messages
// The support assistant and support staff may read a case.
[Access(Policy = "Refunds.Read", Callers = CallerKinds.User | CallerKinds.Agent)]
public sealed record GetRefundCase(Guid OrderId) : IQuery<RefundCase?>;

// Only a person may approve a refund, and only one the Refunds.Approve policy accepts.
[Access(Policy = "Refunds.Approve", Callers = CallerKinds.User)]
public sealed record ApproveRefund(Guid OrderId) : ICommand<RefundDecision>;
// #endregion refund-messages

// #region refund-handlers
public sealed class GetRefundCaseHandler(RefundDesk desk) : IQueryHandler<GetRefundCase, RefundCase?>
{
    public ValueTask<RefundCase?> HandleAsync(GetRefundCase query, CancellationToken ct) => new(desk.Find(query.OrderId));
}

public sealed class ApproveRefundHandler(RefundDesk desk, ICallerContext caller) : ICommandHandler<ApproveRefund, RefundDecision>
{
    public ValueTask<RefundDecision> HandleAsync(ApproveRefund command, CancellationToken ct)
    {
        var refundCase = desk.Find(command.OrderId)
            ?? throw new DispatchFailedException(
                new DispatchProblem(FailureKind.NotFound, "no-refund-case", $"No refund case for order {command.OrderId}."));

        // The access check has already run, so the caller is a user the policy accepted.
        var decision = new RefundDecision(refundCase.OrderId, refundCase.Paid, caller.UserId!);
        return desk.TryApprove(decision)
            ? new(decision)
            : throw new DispatchFailedException(
                new DispatchProblem(FailureKind.Conflict, "refund-already-approved", $"The refund for order {command.OrderId} is already approved."));
    }
}
// #endregion refund-handlers

// #region refund-policy
/// <summary>The staff who may approve refunds. A real service reads this from its identity provider, for example a role claim.</summary>
public sealed class RefundApprovers(params string[] userIds)
{
    private readonly HashSet<string> _userIds = new(userIds, StringComparer.Ordinal);

    public bool Contains(string? userId) => userId is not null && _userIds.Contains(userId);
}

public sealed class RefundPolicies(RefundApprovers approvers) : IAccessPolicyEvaluator
{
    public ValueTask<AccessDecision> EvaluateAsync(string policy, ICallerContext caller, CancellationToken ct) =>
        new(policy switch
        {
            // A real service would also check that a user caller works in support.
            "Refunds.Read" => AccessDecision.Allow,
            "Refunds.Approve" when approvers.Contains(caller.UserId) => AccessDecision.Allow,
            _ => AccessDecision.Deny("policy-not-granted"),
        });
}
// #endregion refund-policy
