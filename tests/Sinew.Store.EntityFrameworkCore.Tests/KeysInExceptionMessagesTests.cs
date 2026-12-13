using System;
using System.Threading.Tasks;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Store.EntityFrameworkCore.Tests;

/// <summary>
/// Threat model F6 against the EF Core store: a saga correlation ID can be a business identifier, and exception text reaches logs and
/// dead-letter descriptions, so the message names the length and the saga type, never the value. The value stays on the exception.
/// </summary>
[Trait("Category", "Integration")]
public sealed class KeysInExceptionMessagesTests(PostgresFixture database)
{
    private const string BusinessKey = "customer@example.test|ORDER-90210";

    private static SagaRecord Record() => new()
    {
        Key = new SagaKey("tenant-77", "OrderSaga", BusinessKey),
        Id = Guid.NewGuid(),
        Version = 0,
        State = new byte[] { 1 },
    };

    private static void AssertNoValues(SagaConflictException failure)
    {
        Assert.DoesNotContain("ORDER-90210", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("customer@example.test", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("tenant-77", failure.Message, StringComparison.Ordinal);
        Assert.Contains("OrderSaga", failure.Message, StringComparison.Ordinal);
        Assert.Equal(BusinessKey, failure.Key.CorrelationId);
    }

    [Fact]
    public async Task Inserting_a_saga_that_already_exists_names_no_correlation_id()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        var record = Record();
        await using var tx = await env.Store.BeginTransactionAsync(TestEnvironment.Ct);
        await tx.InsertSagaAsync(record, TestEnvironment.Ct);

        var failure = await Assert.ThrowsAsync<SagaConflictException>(async () => await tx.InsertSagaAsync(record, TestEnvironment.Ct));

        AssertNoValues(failure);
    }

    [Fact]
    public async Task Updating_a_saga_at_the_wrong_version_names_no_correlation_id()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        var record = Record();
        await using var tx = await env.Store.BeginTransactionAsync(TestEnvironment.Ct);
        await tx.InsertSagaAsync(record, TestEnvironment.Ct);

        var failure = await Assert.ThrowsAsync<SagaConflictException>(async () => await tx.UpdateSagaAsync(record, 5, TestEnvironment.Ct));

        AssertNoValues(failure);
    }
}
