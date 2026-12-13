using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>Threat model F6 against PostgreSQL: exception text names lengths, never an idempotency key, scope or saga correlation ID.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlKeysInExceptionMessagesTests(PostgresFixture postgres)
{
    private const string BusinessKey = "customer@example.test|ORDER-90210";
    private const string BusinessScope = "http|orders.place|User|user-8841";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<PostgreSqlMessageStore> NewStoreAsync()
    {
        var time = new FakeTimeProvider();
        var dataSource = postgres.CreateDataSource();
        var schema = PostgresFixture.NewSchema();
        await PostgreSqlSchema.EnsureAsync(dataSource, schema, time, Ct);
        return new PostgreSqlMessageStore(dataSource, time, new PostgreSqlStoreOptions { Schema = schema });
    }

    private static void AssertNoValues(Exception exception)
    {
        Assert.DoesNotContain("ORDER-90210", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("user-8841", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Completing_a_receipt_that_was_not_claimed_names_no_key_or_scope()
    {
        var store = await NewStoreAsync();
        await using var tx = await store.BeginTransactionAsync(Ct);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await ((IReceiptTransaction)tx).CompleteReceiptAsync(new ReceiptKey(null, BusinessScope, BusinessKey), [1], Ct));

        AssertNoValues(failure);
    }

    [Fact]
    public async Task Inserting_a_saga_that_already_exists_names_no_correlation_id()
    {
        var store = await NewStoreAsync();
        var record = new SagaRecord { Key = new SagaKey(null, "OrderSaga", BusinessKey), Id = Guid.NewGuid(), Version = 0, State = new byte[] { 1 } };
        await using var tx = await store.BeginTransactionAsync(Ct);
        await tx.InsertSagaAsync(record, Ct);

        var failure = await Assert.ThrowsAsync<SagaConflictException>(async () => await tx.InsertSagaAsync(record, Ct));

        AssertNoValues(failure);
    }

    [Fact]
    public async Task Updating_a_saga_at_the_wrong_version_names_no_correlation_id_but_keeps_it_on_the_exception()
    {
        var store = await NewStoreAsync();
        var record = new SagaRecord { Key = new SagaKey(null, "OrderSaga", BusinessKey), Id = Guid.NewGuid(), Version = 0, State = new byte[] { 1 } };
        await using var tx = await store.BeginTransactionAsync(Ct);
        await tx.InsertSagaAsync(record, Ct);

        var failure = await Assert.ThrowsAsync<SagaConflictException>(async () => await tx.UpdateSagaAsync(record, 5, Ct));

        AssertNoValues(failure);
        Assert.Contains("OrderSaga", failure.Message, StringComparison.Ordinal);
        Assert.Equal(BusinessKey, failure.Key.CorrelationId);
    }
}
