using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Store.EntityFrameworkCore.Tests;

/// <summary>
/// The client side of the SQL Server commit step: which staged rows get a sequence, and when the store stops remembering them.
/// It runs against <see cref="FakeSqlServer"/>, so what is proved is which rows the step is asked to sequence, not the SQL.
/// </summary>
public sealed class CommitOrderTests
{
    private static readonly FakeTimeProvider Time = new(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero));

    private static OutboxMessage Message(string id) => new()
    {
        MessageId = id,
        MessageType = "orders.order-placed",
        ContractVersion = 1,
        Destination = "orders",
        Envelope = new byte[] { 123, 125 },
        Payload = new byte[] { 1 },
        PayloadHash = new byte[] { 9 },
        DueAt = Time.GetUtcNow(),
    };

    private static async Task StageAsync(IServiceProvider services, TestDb db, string id) =>
        await services.GetRequiredService<EfCoreMessageStore<TestDb>>().Join(db).StageAsync(Message(id), TestContext.Current.CancellationToken);

    private static string[] Ids(FakeSqlServer server, int batch) => server.AssignBatches[batch].Select(k => k.MessageId).ToArray();

    [Fact]
    public async Task A_save_retried_after_the_commit_failed_still_gives_the_rows_a_sequence()
    {
        var server = new FakeSqlServer { FailingCommits = 1 };
        await using var services = server.Services(time: Time);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDb>();
        await StageAsync(services, db, "m1");

        await Assert.ThrowsAnyAsync<Exception>(async () => await db.SaveChangesAsync(TestContext.Current.CancellationToken));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["m1"], server.Committed);
        Assert.Empty(server.CommittedWithoutSequence);
    }

    [Fact]
    public async Task A_row_that_was_never_saved_is_not_sequenced_by_the_next_use_of_a_pooled_context()
    {
        var server = new FakeSqlServer { FailingInserts = 1 };
        await using var services = server.Services(pooled: true, time: Time);
        await using (var first = services.CreateAsyncScope())
        {
            var db = first.ServiceProvider.GetRequiredService<TestDb>();
            await StageAsync(services, db, "never-saved");
            await Assert.ThrowsAnyAsync<Exception>(async () => await db.SaveChangesAsync(TestContext.Current.CancellationToken));
        }

        await using (var second = services.CreateAsyncScope())
        {
            var db = second.ServiceProvider.GetRequiredService<TestDb>();
            await StageAsync(services, db, "m2");
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal(["m2"], Ids(server, 0));
    }

    [Fact]
    public async Task Rows_that_were_dropped_from_the_context_are_forgotten_after_the_next_commit()
    {
        var server = new FakeSqlServer { FailingInserts = 1 };
        await using var services = server.Services(time: Time);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDb>();
        await StageAsync(services, db, "dropped");
        await Assert.ThrowsAnyAsync<Exception>(async () => await db.SaveChangesAsync(TestContext.Current.CancellationToken));
        db.ChangeTracker.Clear();

        await StageAsync(services, db, "m2");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await StageAsync(services, db, "m3");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["m3"], Ids(server, server.AssignBatches.Count - 1));
    }

    [Fact]
    public async Task A_rolled_back_application_transaction_does_not_leave_its_rows_to_be_sequenced_later()
    {
        var server = new FakeSqlServer();
        await using var services = server.Services(time: Time);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDb>();
        await using (var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            await StageAsync(services, db, "rolled-back");
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        }

        await StageAsync(services, db, "m2");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["m2"], Ids(server, 0));
    }
}
