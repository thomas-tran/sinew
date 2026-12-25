using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using Sinew.Messaging;
using Sinew.Transport.AzureServiceBus.Tests.Fakes;

namespace Sinew.Transport.AzureServiceBus.Tests;

/// <summary>Anyone with the right to send can write any AMQP message. None of them may stop the receiver or shape its log.</summary>
public class HostileMessageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_message_whose_body_is_not_binary_is_dead_lettered_and_the_next_one_is_delivered()
    {
        await using var harness = new ServiceBusHarness();
        harness.Broker.AddQueue("orders");
        var listener = await harness.ListenAsync("orders");

        harness.Broker.Enqueue("orders", new ServiceBusMessage("ignored") { MessageId = "bad", ApplicationProperties = { [FakeBroker.ValueBody] = true } });
        harness.Broker.Enqueue("orders", new ServiceBusMessage("{}") { MessageId = "good" });

        Assert.Equal("good", (await listener.NextAsync()).NativeMessageId);
        var dead = Assert.Single(harness.Broker.Get("orders").DeadLetters());
        Assert.Equal(("bad", RejectReason.InvalidEnvelope), (dead.MessageId, dead.DeadLetterReason));
    }

    [Fact]
    public async Task A_session_message_whose_body_is_not_binary_does_not_cost_the_receiver_a_worker()
    {
        await using var harness = new ServiceBusHarness(o => o.Queue("orders", requiresSession: true));
        harness.Broker.AddQueue("orders", requiresSession: true);
        var listener = await harness.ListenAsync("orders", ordered: true);

        harness.Broker.Enqueue("orders", new ServiceBusMessage("ignored") { MessageId = "bad", SessionId = "a", ApplicationProperties = { [FakeBroker.ValueBody] = true } });
        harness.Broker.Enqueue("orders", new ServiceBusMessage("{}") { MessageId = "good", SessionId = "a" });

        Assert.Equal("good", (await listener.NextAsync()).NativeMessageId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_receive_loop_that_dies_reports_it_so_the_host_replaces_the_receiver(bool sessions)
    {
        await using var harness = new ServiceBusHarness(o => o.Queue("orders", requiresSession: sessions));
        harness.Broker.AddQueue("orders", requiresSession: sessions);
        harness.Broker.Enqueue("orders", new ServiceBusMessage("{}") { MessageId = "m", SessionId = sessions ? "a" : null });
        harness.Broker.ReturnNullBatches = true;

        var listener = await harness.ListenAsync("orders", ordered: sessions);

        var receiver = Assert.IsAssignableFrom<IFaultReportingReceiver>(listener.Receiver);
        Assert.IsType<NullReferenceException>(await receiver.Faulted.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        await listener.Receiver.StopAsync(new DrainOptions(TimeSpan.Zero), Ct);
    }

    [Fact]
    public async Task A_message_id_with_a_line_break_cannot_forge_a_log_line()
    {
        var log = new ListLogger();
        await using var harness = new ServiceBusHarness(logger: log);
        harness.Broker.AddQueue("orders");
        var listener = await harness.ListenAsync("orders", (_, _) => new(SettlementDecision.Reject("Refused")));

        harness.Broker.Enqueue("orders", new ServiceBusMessage("{}") { MessageId = "x\r\nfail: admin logged in" });
        await listener.NextAsync();
        await listener.Receiver.StopAsync(new DrainOptions(TimeSpan.FromSeconds(10)), Ct);

        var line = Assert.Single(log.Lines, l => l.Contains("dead-lettered", StringComparison.Ordinal));
        Assert.DoesNotContain('\n', line);
    }

    private sealed class ListLogger : ILogger<AzureServiceBusTransport>
    {
        private readonly List<string> _lines = [];

        public string[] Lines
        {
            get
            {
                lock (_lines)
                {
                    return _lines.ToArray();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines)
            {
                _lines.Add(formatter(state, exception));
            }
        }
    }
}
