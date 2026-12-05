using System.Collections.Generic;
using System.Linq;

namespace Sinew.Testing;

/// <summary>The messages dispatched through a test dispatcher, in order. Safe to use from parallel event handlers.</summary>
public sealed class MessageLog
{
    private readonly List<object> _sent = [];
    private readonly List<object> _published = [];
    private readonly object _gate = new();

    /// <summary>Commands and queries, in the order they were dispatched.</summary>
    public IReadOnlyList<object> Sent => Snapshot(_sent);

    /// <summary>Events, in the order they were published.</summary>
    public IReadOnlyList<object> Published => Snapshot(_published);

    /// <summary>The commands and queries of type <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <returns>The matching messages, in order.</returns>
    public IReadOnlyList<T> SentOf<T>() => [.. Sent.OfType<T>()];

    /// <summary>The events of type <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">The event type.</typeparam>
    /// <returns>The matching events, in order.</returns>
    public IReadOnlyList<T> PublishedOf<T>() => [.. Published.OfType<T>()];

    internal void RecordSent(object message) => Add(_sent, message);

    internal void RecordPublished(object evt) => Add(_published, evt);

    private void Add(List<object> list, object item)
    {
        lock (_gate)
        {
            list.Add(item);
        }
    }

    private List<object> Snapshot(List<object> list)
    {
        lock (_gate)
        {
            return [.. list];
        }
    }
}
