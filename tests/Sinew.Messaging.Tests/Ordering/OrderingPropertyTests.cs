using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CsCheck;

namespace Sinew.Messaging.Tests.Ordering;

/// <summary>
/// Per-key order on a consumer, checked with random keys, random failures and random parallelism: the ordering sink behind an ordered
/// in-memory receiver. For every key, messages finish in the order they were sent, never two at once, and none is lost. A
/// failure is either a retry decision (retried in place) or an exception from the sink (the broker redelivers). Seeds are fixed.
/// </summary>
[Trait("Category", "Property")]
public class OrderingPropertyTests
{
    private const string Seed = "8Lw0cZb4Tn1X";

    private static readonly string[] Keys = ["k0", "k1", "k2", "k3"];

    /// <summary>How a message misbehaves before it succeeds.</summary>
    private sealed record Plan(int KeyIndex, int Retries, bool ThrowFirst);

    private sealed record Scenario(Plan[] Messages, int MaxInFlight);

    private static readonly Gen<Scenario> Scenarios = Gen.Select(
        Gen.Select(Gen.Int[0, Keys.Length - 1], Gen.Int[0, 2], Gen.Bool.Select(Gen.Bool, (a, b) => a && b), (key, retries, throwFirst) => new Plan(key, retries, throwFirst)).Array[2, 30],
        Gen.Int[1, 6],
        (messages, maxInFlight) => new Scenario(messages, maxInFlight));

    private sealed class Recorder : IMessageSink
    {
        private readonly Plan[] _plans;
        private readonly Dictionary<string, int> _index;
        private readonly int[] _attempts;
        private readonly int[] _running = new int[Keys.Length];
        private readonly object _gate = new();

        public Recorder(Plan[] plans, Dictionary<string, int> index)
        {
            _plans = plans;
            _index = index;
            _attempts = new int[plans.Length];
        }

        public List<int>[] Finished { get; } = Keys.Select(_ => new List<int>()).ToArray();

        public bool Overlapped { get; private set; }

        public int FinishedCount
        {
            get
            {
                lock (_gate)
                {
                    return Finished.Sum(f => f.Count);
                }
            }
        }

        public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            var message = _index[CollectingSink.IdOf(envelope)];
            var plan = _plans[message];
            var attempt = Interlocked.Increment(ref _attempts[message]);
            lock (_gate)
            {
                if (++_running[plan.KeyIndex] > 1)
                {
                    Overlapped = true;
                }
            }

            // Lets other keys and a following message of this key run if the sink lets them.
            await Task.Yield();

            lock (_gate)
            {
                _running[plan.KeyIndex]--;
            }

            var bad = plan.Retries + (plan.ThrowFirst ? 1 : 0);
            if (attempt <= bad)
            {
                return plan.ThrowFirst && attempt == 1
                    ? throw new InvalidOperationException("sink failed before settling")
                    : SettlementDecision.RetryLater(TimeSpan.Zero);
            }

            lock (_gate)
            {
                Finished[plan.KeyIndex].Add(message);
            }

            return SettlementDecision.Complete;
        }
    }

    [Fact]
    public async Task Messages_of_a_key_finish_in_send_order_one_at_a_time_whatever_fails_and_whatever_the_parallelism()
    {
        await Scenarios.SampleAsync(
            async scenario =>
            {
                await using var shop = new ShopHarness();
                var index = new Dictionary<string, int>(StringComparer.Ordinal);
                var envelopes = new List<OutgoingEnvelope>();
                for (var i = 0; i < scenario.Messages.Length; i++)
                {
                    var message = shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "SKU", i), new StageOptions { OrderingKey = Keys[scenario.Messages[i].KeyIndex] });
                    index[message.Header.Id] = i;
                    envelopes.Add(new OutgoingEnvelope(
                        message.Header.Id, message.Header.Contract.Name, message.Header.Source, message.Header.Tenant, message.Header.OrderingKey,
                        message.Header.Subject, null, message.Header.ExpiresAt, message.Header.ContentType, CloudEventsHeaders.Write(message.Header), message.Payload));
                }

                var recorder = new Recorder(scenario.Messages, index);
                var sink = new OrderedMessageSink(recorder, CloudEventsWireProfile.Instance, shop.Time, TimeSpan.Zero, TimeSpan.FromSeconds(10), "property");
                var receiver = await shop.Broker.CreateReceiverAsync(
                    new SubscriptionDescriptor { Subscription = "p", Source = "q", Ordered = true, MaxInFlight = scenario.MaxInFlight }, sink, TestContext.Current.CancellationToken);
                await receiver.StartAsync(TestContext.Current.CancellationToken);
                var sender = await shop.Broker.CreateSenderAsync(new SenderDescriptor { Route = "q", Destination = "q", Ordered = true }, TestContext.Current.CancellationToken);

                await sender.SendBatchAsync(envelopes.ToArray(), TestContext.Current.CancellationToken);

                var guard = System.Diagnostics.Stopwatch.StartNew();
                while (recorder.FinishedCount < scenario.Messages.Length)
                {
                    Assert.True(guard.Elapsed < TimeSpan.FromSeconds(30), $"Only {recorder.FinishedCount} of {scenario.Messages.Length} messages finished.");
                    await Task.Delay(1, TestContext.Current.CancellationToken);
                }

                await receiver.DisposeAsync();

                Assert.False(recorder.Overlapped, "Two messages of one key ran at the same time.");
                for (var key = 0; key < Keys.Length; key++)
                {
                    var sent = Enumerable.Range(0, scenario.Messages.Length).Where(i => scenario.Messages[i].KeyIndex == key).ToArray();
                    Assert.Equal(sent, recorder.Finished[key]);
                }

                // The recorder counts a message as finished inside the handler; the sink drops the lane a moment later, when the
                // delivery returns. Asserting at once would race that, so wait for the lanes to drain.
                while (sink.ActiveKeys != 0)
                {
                    Assert.True(guard.Elapsed < TimeSpan.FromSeconds(30), $"{sink.ActiveKeys} lanes were never released.");
                    await Task.Delay(1, TestContext.Current.CancellationToken);
                }
            },
            seed: Seed,
            iter: 150);
    }
}
