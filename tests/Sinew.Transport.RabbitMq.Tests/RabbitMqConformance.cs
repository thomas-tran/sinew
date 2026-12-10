using System;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Messaging;
using Sinew.Testing.Conformance;

namespace Sinew.Transport.RabbitMq.Tests;

/// <summary>
/// The transport conformance kit (CK-T01 to CK-T06) against a RabbitMQ broker. Waits are real time: the retry queues' message TTL is the
/// broker's clock, so no fake clock can stand in for it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RabbitMqConformance(RabbitMqFixture broker) : TransportConformanceTests
{
    protected override ValueTask<ITransport> CreateTransportAsync(CancellationToken ct) =>
        new(new RabbitMqTransport("rabbitmq", broker.Factory(), RabbitMqFixture.FastOptions()));
}
