using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>The stored state of one recurring schedule.</summary>
/// <param name="Name">The schedule name, unique per service.</param>
/// <param name="Schedule">The <see cref="RecurringSchedule.Text"/> the row was computed from.</param>
/// <param name="NextDue">The next occurrence to fire.</param>
/// <param name="LastFiredDue">The due time of the last occurrence staged, or <see langword="null"/>.</param>
/// <param name="Version">Incremented by every change; the compare-and-set token of <see cref="IRecurringTransaction.AdvanceRecurringAsync"/>.</param>
public sealed record RecurringRecord(string Name, string Schedule, DateTimeOffset NextDue, DateTimeOffset? LastFiredDue, int Version);

/// <summary>
/// Recurring schedule state, implemented by the <see cref="IStoreTransaction"/> of stores that support it (tested with <c>is</c>, so a
/// store can add it without breaking its existing implementation). Advancing a schedule and staging its occurrence share one
/// transaction, so an occurrence is staged once however many instances tick.
/// </summary>
public interface IRecurringTransaction
{
    /// <summary>
    /// Creates the schedule, or, when its <see cref="RecurringRecord.Schedule"/> text changed, replaces it and sets the next due time to
    /// <paramref name="firstDue"/>. An unchanged schedule keeps its state, so a restart does not move or repeat an occurrence.
    /// </summary>
    /// <param name="name">The schedule name.</param>
    /// <param name="schedule">The <see cref="RecurringSchedule.Text"/>.</param>
    /// <param name="firstDue">The next due time to use when the row is new or changed.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The row after the change.</returns>
    ValueTask<RecurringRecord> SyncRecurringAsync(string name, string schedule, DateTimeOffset firstDue, CancellationToken ct);

    /// <summary>Lists schedules whose next due time is not after the store's clock now, earliest first.</summary>
    /// <param name="maxRecords">The most rows to return.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The due rows.</returns>
    ValueTask<IReadOnlyList<RecurringRecord>> ListDueRecurringAsync(int maxRecords, CancellationToken ct);

    /// <summary>
    /// Lists schedules with one of these names whose next due time is not after the store's clock now, earliest first. The names are
    /// applied before <paramref name="maxRecords"/>, so rows of schedules a service no longer defines, which stay due, cannot fill the
    /// page and keep the service's own schedules from running.
    /// </summary>
    /// <remarks>
    /// The default implementation calls <see cref="ListDueRecurringAsync(int, CancellationToken)"/> and filters what it returns, so a
    /// store written before this overload keeps working, but removed schedules can still fill its page. A store implements this one.
    /// </remarks>
    /// <param name="names">The schedule names to list.</param>
    /// <param name="maxRecords">The most rows to return.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The due rows.</returns>
    async ValueTask<IReadOnlyList<RecurringRecord>> ListDueRecurringAsync(IReadOnlyCollection<string> names, int maxRecords, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(names);
        var wanted = names as IReadOnlySet<string> ?? names.ToHashSet(StringComparer.Ordinal);
        var due = await ListDueRecurringAsync(maxRecords, ct).ConfigureAwait(false);
        return due.Where(r => wanted.Contains(r.Name)).ToList();
    }

    /// <summary>
    /// Moves a schedule past an occurrence if nobody else did: compare-and-set on the version. Of two transactions that advance one
    /// version, at most one gets <see langword="true"/> and can commit.
    /// </summary>
    /// <param name="name">The schedule name.</param>
    /// <param name="expectedVersion">The version that was read.</param>
    /// <param name="nextDue">The next occurrence after this one.</param>
    /// <param name="firedDue">The due time of the occurrence being staged.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns><see langword="false"/> when the version changed or another open transaction is advancing it: stage nothing.</returns>
    ValueTask<bool> AdvanceRecurringAsync(string name, int expectedVersion, DateTimeOffset nextDue, DateTimeOffset firedDue, CancellationToken ct);
}
