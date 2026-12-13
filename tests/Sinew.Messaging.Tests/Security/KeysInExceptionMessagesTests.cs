using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;

namespace Sinew.Messaging.Tests.Security;

/// <summary>
/// Threat model F6: idempotency keys and saga correlation IDs can be business identifiers (an order number, an email address), and
/// exception text reaches logs, error pages and dead-letter descriptions. The messages name the operation and the lengths, never the
/// value. The values stay available to code through <see cref="SagaConflictException.Key"/>.
/// </summary>
public class KeysInExceptionMessagesTests
{
    private const string BusinessKey = "customer@example.test|ORDER-90210";
    private const string BusinessScope = "http|orders.place|User|user-8841";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ReceiptKey Receipt = new("tenant-77", BusinessScope, BusinessKey);

    private static InMemoryMessageStore NewStore() => new(new FakeTimeProvider());

    private static void AssertNoValues(Exception exception)
    {
        Assert.DoesNotContain(BusinessKey, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ORDER-90210", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(BusinessScope, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("user-8841", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("tenant-77", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Completing_a_receipt_that_was_not_claimed_names_no_key_or_scope()
    {
        await using var tx = await NewStore().BeginTransactionAsync(Ct);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await ((IReceiptTransaction)tx).CompleteReceiptAsync(Receipt, [1], Ct));

        AssertNoValues(failure);
        Assert.Contains("Call ClaimReceiptAsync first", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Committing_a_claimed_receipt_without_a_result_names_no_key_or_scope()
    {
        var store = NewStore();
        await using var first = await store.BeginTransactionAsync(Ct);
        await ((IReceiptTransaction)first).ClaimReceiptAsync(Receipt, [1, 2, 3], TimeSpan.FromHours(1), Ct);
        await first.CommitAsync(Ct);
        await using var second = await store.BeginTransactionAsync(Ct);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await ((IReceiptTransaction)second).ClaimReceiptAsync(Receipt, [1, 2, 3], TimeSpan.FromHours(1), Ct));

        AssertNoValues(failure);
    }

    [Fact]
    public async Task Inserting_a_saga_that_already_exists_names_no_correlation_id_but_keeps_it_on_the_exception()
    {
        var key = new SagaKey("tenant-77", "OrderSaga", BusinessKey);
        var record = new SagaRecord { Key = key, Id = Guid.NewGuid(), Version = 0, State = new byte[] { 1 } };
        await using var tx = await NewStore().BeginTransactionAsync(Ct);
        await tx.InsertSagaAsync(record, Ct);

        var failure = await Assert.ThrowsAsync<SagaConflictException>(async () => await tx.InsertSagaAsync(record, Ct));

        AssertNoValues(failure);
        Assert.Contains("OrderSaga", failure.Message, StringComparison.Ordinal);
        Assert.Equal(BusinessKey, failure.Key.CorrelationId);
    }

    [Fact]
    public async Task Updating_a_saga_at_the_wrong_version_names_no_correlation_id_but_keeps_it_on_the_exception()
    {
        var key = new SagaKey("tenant-77", "OrderSaga", BusinessKey);
        var record = new SagaRecord { Key = key, Id = Guid.NewGuid(), Version = 0, State = new byte[] { 1 } };
        var store = NewStore();
        await using (var setup = await store.BeginTransactionAsync(Ct))
        {
            await setup.InsertSagaAsync(record, Ct);
            await setup.CommitAsync(Ct);
        }

        await using var tx = await store.BeginTransactionAsync(Ct);
        var failure = await Assert.ThrowsAsync<SagaConflictException>(async () => await tx.UpdateSagaAsync(record, 5, Ct));

        AssertNoValues(failure);
        Assert.Contains("OrderSaga", failure.Message, StringComparison.Ordinal);
        Assert.Equal(BusinessKey, failure.Key.CorrelationId);
    }

    [Fact]
    public void A_saga_that_has_no_instance_yet_names_no_correlation_id_but_keeps_it_on_the_exception()
    {
        var key = new SagaKey("tenant-77", "OrderSaga", BusinessKey);

        var failure = new SagaNotFoundException(key);

        AssertNoValues(failure);
        Assert.Contains("OrderSaga", failure.Message, StringComparison.Ordinal);
        Assert.Equal(BusinessKey, failure.Key.CorrelationId);
    }

    [Fact]
    public async Task A_saga_that_changed_before_commit_names_no_correlation_id_but_keeps_it_on_the_exception()
    {
        var key = new SagaKey("tenant-77", "OrderSaga", BusinessKey);
        var record = new SagaRecord { Key = key, Id = Guid.NewGuid(), Version = 0, State = new byte[] { 1 } };
        var store = NewStore();
        await using (var setup = await store.BeginTransactionAsync(Ct))
        {
            await setup.InsertSagaAsync(record, Ct);
            await setup.CommitAsync(Ct);
        }

        await using var slow = await store.BeginTransactionAsync(Ct);
        await slow.UpdateSagaAsync(record with { State = new byte[] { 2 } }, 0, Ct);
        await using (var fast = await store.BeginTransactionAsync(Ct))
        {
            await fast.UpdateSagaAsync(record with { State = new byte[] { 3 } }, 0, Ct);
            await fast.CommitAsync(Ct);
        }

        var failure = await Assert.ThrowsAsync<SagaConflictException>(async () => await slow.CommitAsync(Ct));

        AssertNoValues(failure);
        Assert.Equal(BusinessKey, failure.Key.CorrelationId);
    }
}
