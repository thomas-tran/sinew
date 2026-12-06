using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Sinew.Testing.Conformance;

namespace Sinew.Transport.InMemory.Tests;

public sealed class InMemoryTransportConformance : TransportConformanceTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));

    protected override ValueTask<ITransport> CreateTransportAsync(CancellationToken ct) =>
        new(new InMemoryTransport("memory", _time));

    protected override ValueTask WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        _time.Advance(delay);
        return default;
    }
}
