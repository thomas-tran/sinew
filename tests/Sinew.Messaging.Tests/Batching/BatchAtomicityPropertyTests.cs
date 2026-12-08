using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CsCheck;
using static Sinew.Messaging.Tests.Lifecycle.ConsumerLifecycleTests;

namespace Sinew.Messaging.Tests.Batching;

/// <summary>
/// A batch is atomic, checked with random batch sizes and random failures. What a batch commits is exactly what the rule says:
/// with isolation, every message that does not fail on its own; without it, or when the commit itself fails for a lone message,
/// nothing. The inbox and the handler's staged messages never disagree. Seeds are fixed so a failure reproduces.
/// </summary>
[Trait("Category", "Property")]
public class BatchAtomicityPropertyTests
{
    private const string Seed = "3dVq9Hk2Ye7P";

    private sealed record Scenario(bool[] Poison, bool Isolate, bool FailCommit);

    // A commit failure is only combined with a batch that has no failing message: the injected failure waits for the next commit, so with a
    // handler that throws first it would hit a later, unrelated run and the expectation would depend on the isolation order.
    private static readonly Gen<Scenario> Scenarios = Gen.Select(
        Gen.Bool.Array[1, 8],
        Gen.Bool,
        Gen.Bool,
        (poison, isolate, failCommit) => new Scenario(poison, isolate, failCommit && !poison.Any(p => p)));

    private static async Task<int> StagedCount(ShopHarness shop) =>
        (await shop.InnerStore.ClaimOutboxAsync(new OutboxClaim(0, "probe", 99, 1000, TimeSpan.FromMinutes(1)), TestContext.Current.CancellationToken)).Count;

    [Fact]
    public async Task A_batch_commits_exactly_what_the_failure_rule_allows_and_the_inbox_agrees_with_the_staged_messages()
    {
        await Scenarios.SampleAsync(
            async scenario =>
            {
                var ct = TestContext.Current.CancellationToken;
                await using var shop = new ShopHarness();
                var n = scenario.Poison.Length;
                var messages = Enumerable.Range(0, n)
                    .Select(i => shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), scenario.Poison[i] ? "poison" : "ok", i + 1)))
                    .ToArray();
                var consumer = Consumer(shop, o => o.IsolateBatchFailures = scenario.Isolate).HandleBatch<OrderPlaced>(async (batch, token) =>
                {
                    foreach (var item in batch)
                    {
                        await item.Context.StageAsync(new ReserveStock(item.Message.OrderId, item.Message.Sku, item.Message.Quantity), null, token);
                    }

                    if (batch.Any(i => i.Message.Sku == "poison"))
                    {
                        throw new InvalidOperationException("poison");
                    }
                });
                shop.Store.FailNextCommit = scenario.FailCommit;

                var decisions = await consumer.OnBatchAsync(messages.Select(m => Envelope(m)).ToArray(), ct);

                // The rule. A batch of one is its own isolation, so it commits or fails as a unit either way.
                var anyFailure = scenario.Poison.Any(p => p) || scenario.FailCommit;
                var isolated = scenario.Isolate && n > 1;
                bool[] committed;
                if (!anyFailure)
                {
                    committed = Enumerable.Repeat(true, n).ToArray();
                }
                else if (isolated)
                {
                    // The commit failure hits the whole batch once; each message then runs alone and commits.
                    committed = scenario.Poison.Select(p => !p).ToArray();
                }
                else
                {
                    committed = new bool[n];
                }

                Assert.Equal(committed.Count(c => c), await StagedCount(shop));
                Assert.Equal(committed.Select(c => c ? SettlementKind.Complete : SettlementKind.RetryLater), decisions.Select(d => d.Kind));

                // The inbox holds exactly the committed messages: a replay hands the handler only the others.
                var fresh = new List<string>();
                var replay = Consumer(shop).HandleBatch<OrderPlaced>((batch, _) =>
                {
                    fresh.AddRange(batch.Select(i => i.Message.Quantity.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    return default;
                });
                await replay.OnBatchAsync(messages.Select(m => Envelope(m, 2)).ToArray(), ct);

                Assert.Equal(
                    Enumerable.Range(0, n).Where(i => !committed[i]).Select(i => (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)).Order(),
                    fresh.Order());
            },
            seed: Seed,
            iter: 300);
    }
}
