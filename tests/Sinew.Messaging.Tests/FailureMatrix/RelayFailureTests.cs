using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests.FailureMatrix;

/// <summary>Relay rows of the failure matrix that the other relay tests do not reach.</summary>
public class RelayFailureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Characterises a limit, not a design goal: the relay has no quarantine for outbox rows. A row whose stored envelope cannot be read
    /// throws out of every cycle, and the rows behind it in the same shard wait. The operator sees the cycle failure and the unhealthy relay check.
    /// </summary>
    [Fact]
    public async Task A_row_with_an_unreadable_envelope_fails_every_cycle_and_holds_back_the_rows_behind_it()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        const string badId = "bad-row";
        var secretPayload = System.Text.Encoding.UTF8.GetBytes("SKU-PAYLOAD-4e19c2");
        await using (var tx = await shop.Store.BeginTransactionAsync(Ct))
        {
            await tx.StageAsync(
                new OutboxMessage
                {
                    MessageId = badId,
                    MessageType = Contracts.OrderPlacedName,
                    ContractVersion = 1,
                    Destination = "orders",
                    Envelope = new byte[] { 0xFF, 0xFE, 0xFD },
                    Payload = secretPayload,
                    PayloadHash = new byte[16],
                    DueAt = shop.Time.GetUtcNow(),
                },
                Ct);
            await tx.CommitAsync(Ct);
        }

        var behind = await shop.StageAsync(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1));
        var relay = shop.CreateRelay();

        var first = await Assert.ThrowsAsync<InvalidOperationException>(async () => await relay.RunOnceAsync(Ct));
        shop.Time.Advance(TimeSpan.FromMinutes(5));
        var second = await Assert.ThrowsAsync<InvalidOperationException>(async () => await relay.RunOnceAsync(Ct));

        Assert.Contains(badId, first.Message, StringComparison.Ordinal);
        Assert.Contains(badId, second.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SKU-PAYLOAD-4e19c2", first.ToString(), StringComparison.Ordinal);
        Assert.Empty(sink.Deliveries);
        Assert.DoesNotContain(behind, sink.Deliveries.Select(CollectingSink.IdOf));
    }
}
