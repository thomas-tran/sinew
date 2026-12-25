using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;

namespace Sinew.Store.CosmosDb.Tests;

/// <summary>What this store adds to the conformance kits: enlisted writes, documents of the application next to its own, and its clock.</summary>
[Trait("Category", "Integration")]
public sealed class CosmosTransactionTests(CosmosEmulatorFixture emulator) : IDisposable
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));

    // A lost lock shows as a wait without end, so every case has a limit.
    private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(60));

    private CancellationToken Ct => _limit.Token;

    public void Dispose() => _limit.Dispose();

    [Fact]
    public async Task An_enlisted_write_commits_with_the_message()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);

        await TestStore.CommitAsync(test.Store, async tx =>
        {
            tx.Enlist(batch => batch.CreateItem(new Stock { Id = "stock-1", Pk = test.Options.Partition, Count = 5 }));
            await tx.StageAsync(test.Message(), Ct);
        }, Ct);

        Assert.Equal(5, (await test.Container.ReadItemAsync<Stock>("stock-1", test.PartitionKey, cancellationToken: Ct)).Resource.Count);
        Assert.Single(await test.ClaimAllAsync(Ct));
    }

    [Fact]
    public async Task A_refused_enlisted_write_takes_the_message_back_and_reports_its_status()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);
        var stock = new Stock { Id = "stock-1", Pk = test.Options.Partition, Count = 5 };
        await test.Container.CreateItemAsync(stock, test.PartitionKey, cancellationToken: Ct);

        var ex = await Assert.ThrowsAsync<CosmosException>(() => TestStore.CommitAsync(test.Store, async tx =>
        {
            tx.Enlist(batch => batch.CreateItem(stock));
            await tx.StageAsync(test.Message(), Ct);
        }, Ct));

        Assert.Equal(HttpStatusCode.Conflict, ex.StatusCode);
        Assert.Empty(await test.ClaimAllAsync(Ct));
    }

    [Fact]
    public async Task An_enlisted_document_of_another_partition_is_refused_and_named()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);

        var ex = await Assert.ThrowsAsync<CosmosException>(() => TestStore.CommitAsync(test.Store, async tx =>
        {
            tx.Enlist(batch => batch.CreateItem(new Stock { Id = "stock-1", Pk = "elsewhere", Count = 5 }));
            await tx.StageAsync(test.Message(), Ct);
        }, Ct));

        Assert.Contains("Enlisted write 1", ex.Message, StringComparison.Ordinal);
        Assert.Empty(await test.ClaimAllAsync(Ct));
    }

    [Fact]
    public async Task An_enlisted_write_of_a_rolled_back_transaction_is_not_applied()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);

        await using (var tx = (CosmosDbStoreTransaction)await test.Store.BeginTransactionAsync(Ct))
        {
            tx.Enlist(batch => batch.CreateItem(new Stock { Id = "stock-1", Pk = test.Options.Partition, Count = 5 }));
        }

        using var read = await test.Container.ReadItemStreamAsync("stock-1", test.PartitionKey, cancellationToken: Ct);
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
    }

    [Fact]
    public async Task Retention_leaves_documents_of_the_application_alone()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);
        await test.Container.CreateItemAsync(new Stock { Id = "stock-1", Pk = test.Options.Partition, Count = 5 }, test.PartitionKey, cancellationToken: Ct);

        Assert.Equal(0, await test.Store.DeleteSentOutboxAsync(TimeSpan.FromHours(1), 100, Ct));
        Assert.Equal(5, (await test.Container.ReadItemAsync<Stock>("stock-1", test.PartitionKey, cancellationToken: Ct)).Resource.Count);
    }

    [Fact]
    public async Task Buffers_the_caller_reuses_after_staging_do_not_change_the_message()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);
        byte[] buffer = [1, 2, 3];

        await TestStore.CommitAsync(test.Store, async tx =>
        {
            await tx.StageAsync(test.Message() with { Payload = buffer }, Ct);
            Array.Clear(buffer);
        }, Ct);

        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.Single(await test.ClaimAllAsync(Ct)).Message.Payload);
    }

    [Fact]
    public async Task A_message_can_be_cancelled_and_staged_again_under_its_id_in_one_transaction()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);
        await TestStore.CommitAsync(test.Store, async tx => await tx.StageAsync(test.Message("reminder") with { Payload = new byte[] { 1 } }, Ct), Ct);

        await TestStore.CommitAsync(test.Store, async tx =>
        {
            Assert.True(await tx.CancelStagedAsync("reminder", null, Ct));
            await tx.StageAsync(test.Message("reminder") with { Payload = new byte[] { 2 } }, Ct);
        }, Ct);

        Assert.Equal(new byte[] { 2 }, Assert.Single(await test.ClaimAllAsync(Ct)).Message.Payload);
    }

    [Fact]
    public async Task A_duplicate_leaves_no_lock_behind_while_its_transaction_stays_open()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);
        var entry = new InboxEntry("acme", "inventory", "m-1", new byte[] { 1 });
        await TestStore.CommitAsync(test.Store, async tx => await tx.RecordInboxAsync(entry, Ct), Ct);

        await using var first = await test.Store.BeginTransactionAsync(Ct);
        await using var second = await test.Store.BeginTransactionAsync(Ct);

        Assert.Equal(InboxOutcome.Duplicate, await first.RecordInboxAsync(entry, Ct));
        Assert.Equal(InboxOutcome.Duplicate, await second.RecordInboxAsync(entry, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }

    [Fact]
    public async Task Instances_that_start_together_register_one_schedule_without_failing()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => TestStore.CommitAsync(
            test.Store, async tx => await tx.SyncRecurringAsync("rebuild", "every 900s", _time.GetUtcNow(), Ct), Ct)));

        await using var check = (CosmosDbStoreTransaction)await test.Store.BeginTransactionAsync(Ct);
        Assert.Equal(0, Assert.Single(await check.ListDueRecurringAsync(10, Ct)).Version);
    }

    [Fact]
    public async Task Exceptions_name_no_tenant_and_no_receipt_key()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);
        await using var tx = (CosmosDbStoreTransaction)await test.Store.BeginTransactionAsync(Ct);

        var receipt = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await tx.CompleteReceiptAsync(new ReceiptKey("tenant-secret", "orders", "key-secret"), [1], Ct));
        await TestStore.CommitAsync(test.Store, async first => await first.StageAsync(test.Message("m-1") with { Tenant = "tenant-secret" }, Ct), Ct);
        var duplicate = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            TestStore.CommitAsync(test.Store, async second => await second.StageAsync(test.Message("m-1") with { Tenant = "tenant-secret" }, Ct), Ct));

        Assert.DoesNotContain("secret", receipt.ToString() + duplicate, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_store_clock_is_the_clock_of_the_service()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);

        var serviceTime = await test.Store.GetStoreTimeAsync(Ct);

        // The test clock stands in 2026-12-25T10:00Z; the emulator runs on this machine's clock.
        Assert.InRange((serviceTime - TimeProvider.System.GetUtcNow()).Duration(), TimeSpan.Zero, TimeSpan.FromMinutes(5));
    }
}
