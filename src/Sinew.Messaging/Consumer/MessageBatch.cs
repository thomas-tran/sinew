using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>
/// Handles a batch of messages of one contract. Subscribe it with <see cref="SinewMessagingBuilder.SubscribeBatch{T}"/>. The generated
/// module of the project registers a public or internal class that is not generic, scoped or with the lifetime of its
/// <see cref="HandlerLifetimeAttribute"/>. The handler is resolved in a new scope for each batch, with a workload caller for the consumer
/// and the batch transaction current in the scope, so work that publishes through the dispatcher joins it.
/// </summary>
/// <remarks>
/// A registration you write, for example <c>services.AddScoped&lt;IBatchHandler&lt;OrderPlaced&gt;, OrderPlacedBatchHandler&gt;()</c>, is
/// used instead of the generated one, whatever the order of the calls. A contract has one batch handler: two in a project are SNW0018, and
/// two from different modules stop the host from starting unless you register the one to use.
/// </remarks>
/// <typeparam name="T">The message type.</typeparam>
public interface IBatchHandler<T>
    where T : notnull
{
    /// <summary>
    /// Handles the batch. Everything written through <see cref="MessageBatch{T}.Transaction"/> commits together with the inbox record of
    /// each message, or not at all. An exception rolls the whole batch back and the failure setting decides what happens to each message
    /// (see <see cref="MessageConsumer.OnBatchAsync"/>), which can run this method again for a subset of the batch, so effects outside
    /// the transaction must be safe to repeat.
    /// </summary>
    /// <param name="batch">The messages, in delivery order. At least one.</param>
    /// <param name="ct">Cancelled when the receiver stops.</param>
    /// <returns>A task that completes when the batch is handled.</returns>
    ValueTask HandleAsync(MessageBatch<T> batch, CancellationToken ct);
}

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
