using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>
/// Runs store work in the scope's current transaction, or, when there is none, in a transaction of its own that commits before the
/// call returns. The one place that rule lives, so publishing, scheduling and idempotency receipts stage the same way.
/// </summary>
internal sealed class ScopeTransactions(IMessageStore store, StoreTransactionAccessor transactions)
{
    public const string Joined = "transaction";
    public const string Own = "own-transaction";

    public async ValueTask<string> RunAsync(Func<IStoreTransaction, ValueTask> work, CancellationToken ct)
    {
        transactions.ThrowIfNoStore();
        if (transactions.Current is { } current)
        {
            await work(current).ConfigureAwait(false);
            return Joined;
        }

        var own = await store.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (own.ConfigureAwait(false))
        {
            await work(own).ConfigureAwait(false);

            // Once the commit starts the caller can no longer take the work back, so it ignores the caller token and the
            // result is never ambiguous.
            await own.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return Own;
    }
}
