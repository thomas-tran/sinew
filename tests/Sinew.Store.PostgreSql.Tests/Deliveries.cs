using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Sinew.Messaging;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>Records the id of each delivered message. The receiver runs on its own task, so a test waits for a delivery before it asserts on one.</summary>
internal sealed class Deliveries : IMessageSink
{
    private readonly Channel<int> _handled = Channel.CreateUnbounded<int>();
    private readonly ConcurrentQueue<string> _ids = new();

    public string[] Ids => _ids.ToArray();

    public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
    {
        if (CloudEventsHeaders.TryRead(envelope.Headers, out var header, out _))
        {
            _ids.Enqueue(header.Id);
        }

        _handled.Writer.TryWrite(1);
        return new ValueTask<SettlementDecision>(SettlementDecision.Complete);
    }

    public async Task WaitAsync(int count)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        for (var i = 0; i < count; i++)
        {
            await _handled.Reader.ReadAsync(guard.Token);
        }
    }
}
