using System;
using System.Collections;
using System.Collections.Generic;

namespace Sinew.Messaging;

/// <summary>One message of a <see cref="MessageBatch{T}"/>: the decoded message and the context of its own delivery.</summary>
/// <typeparam name="T">The message type.</typeparam>
public readonly struct BatchItem<T>
    where T : notnull
{
    internal BatchItem(T message, ConsumeContext context)
    {
        Message = message;
        Context = context;
    }

    /// <summary>The decoded message.</summary>
    public T Message { get; }

    /// <summary>
    /// The envelope, delivery count and idempotency key of this message, and a way to stage a follow-up that names this message as its
    /// cause. <see cref="ConsumeContext.Transaction"/> is the transaction of the whole batch, the same for every item.
    /// </summary>
    public ConsumeContext Context { get; }
}

/// <summary>
/// The messages of one contract that a batch handler receives, in the order the transport delivered them. Everything the handler
/// writes through <see cref="Transaction"/>, and every message it stages, commits in one transaction together with the inbox record of
/// each message, or not at all.
/// </summary>
/// <typeparam name="T">The message type.</typeparam>
public sealed class MessageBatch<T> : IReadOnlyList<BatchItem<T>>
    where T : notnull
{
    private readonly BatchItem<T>[] _items;
    private readonly IStoreTransaction? _transaction;
    private readonly string _consumer;

    internal MessageBatch(BatchItem<T>[] items, IStoreTransaction? transaction, string consumer)
    {
        _items = items;
        _transaction = transaction;
        _consumer = consumer;
    }

    /// <summary>The number of messages. At least 1.</summary>
    public int Count => _items.Length;

    /// <summary>The message at <paramref name="index"/>.</summary>
    /// <param name="index">The position, in delivery order.</param>
    public BatchItem<T> this[int index] => _items[index];

    /// <summary>The transaction of the batch. Write business data through it so it commits with the dedupe records and staged messages.</summary>
    /// <exception cref="InvalidOperationException">The consumer is store-less (<see cref="MessageConsumerOptions.UseMessageStore"/> is <see langword="false"/>).</exception>
    public IStoreTransaction Transaction => _transaction ?? throw new InvalidOperationException(
        $"Consumer '{_consumer}' is store-less (UseMessageStore is false): it opens no store transaction, so there is none to write through. Keep this handler's effects outside Sinew's store, or set UseMessageStore to true for this consumer.");

    /// <summary>Whether <see cref="Transaction"/> is available: <see langword="false"/> for a store-less consumer.</summary>
    public bool HasTransaction => _transaction is not null;

    /// <inheritdoc />
    public IEnumerator<BatchItem<T>> GetEnumerator() => ((IEnumerable<BatchItem<T>>)_items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
