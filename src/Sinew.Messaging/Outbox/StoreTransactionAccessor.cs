using System;
using System.Threading;

namespace Sinew.Messaging;

/// <summary>
/// The store transaction that <c>PublishAsync</c> stages integration events into, for one DI scope. The application creates or
/// joins the transaction that holds its business writes and makes it current with <see cref="Use"/>, so the events commit or roll
/// back with those writes. Nothing here is ambient: the state belongs to the scope, never to the async flow, so a task that
/// outlives the scope or runs in another scope never stages into a transaction that is not its own.
/// </summary>
/// <remarks>
/// Scoped, and not safe for concurrent use with different transactions. Handlers that run in a child scope, such as parallel
/// event handlers, do not inherit it.
/// </remarks>
public sealed class StoreTransactionAccessor
{
    private IStoreTransaction? _current;
    private string? _noStore;

    /// <summary>The transaction events are staged into, or <see langword="null"/> when none is in use.</summary>
    public IStoreTransaction? Current => Volatile.Read(ref _current);

    /// <summary>
    /// Makes <paramref name="transaction"/> the current transaction until the returned object is disposed, then restores the
    /// previous one. Disposing does not commit or dispose <paramref name="transaction"/>; its owner does.
    /// </summary>
    /// <param name="transaction">The transaction that holds the business writes, for example <c>store.Join(connection, dbTransaction)</c>.</param>
    /// <returns>Ends the use.</returns>
    public IDisposable Use(IStoreTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var previous = Interlocked.Exchange(ref _current, transaction);
        return new Binding(this, transaction, previous);
    }

    /// <summary>
    /// Marks this scope as one that has no message store (a store-less consumer's delivery), so that work which needs one fails
    /// with a message naming <paramref name="consumer"/> instead of quietly opening a transaction of its own.
    /// </summary>
    internal IDisposable UseNoStore(string consumer)
    {
        var message = $"Consumer '{consumer}' is store-less (UseMessageStore is false), so a handler cannot publish, schedule or run idempotent work: each needs a store transaction. Set UseMessageStore to true for this subscription.";
        var previous = Interlocked.Exchange(ref _noStore, message);
        return new NoStoreBinding(this, message, previous);
    }

    /// <summary>Throws when the scope was marked with <see cref="UseNoStore"/>.</summary>
    internal void ThrowIfNoStore()
    {
        if (Volatile.Read(ref _noStore) is { } message)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class NoStoreBinding(StoreTransactionAccessor owner, string message, string? previous) : IDisposable
    {
        public void Dispose() => Interlocked.CompareExchange(ref owner._noStore, previous, message);
    }

    private sealed class Binding(StoreTransactionAccessor owner, IStoreTransaction transaction, IStoreTransaction? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            // Restore only if this binding is still the current one: a binding disposed out of order must not undo a newer one.
            Interlocked.CompareExchange(ref owner._current, previous, transaction);
        }
    }
}
