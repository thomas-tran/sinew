using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Sinew.Testing.Conformance;

namespace Sinew.Messaging.Tests;

public sealed class InMemoryReceiptConformance : ReceiptStoreConformanceTests
{
    protected override ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct) =>
        new(new InMemoryMessageStore(time));
}

public sealed class InMemoryRecurringConformance : RecurringStoreConformanceTests
{
    protected override ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct) =>
        new(new InMemoryMessageStore(time));
}

public sealed class InMemoryQuarantineConformance : QuarantineStoreConformanceTests
{
    protected override ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct) =>
        new(new InMemoryMessageStore(time));
}

public sealed class InMemoryRetentionConformance : RetentionStoreConformanceTests
{
    protected override ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct) =>
        new(new InMemoryMessageStore(time));
}

public sealed class InMemoryOutboxQuarantineConformance : OutboxQuarantineStoreConformanceTests
{
    protected override ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct) =>
        new(new InMemoryMessageStore(time));
}

public sealed class RecordingClaimCheckConformance : ClaimCheckStoreConformanceTests
{
    protected override ValueTask<IClaimCheckStore> CreateStoreAsync(CancellationToken ct) => new(new ClaimChecks.RecordingClaimCheckStore());
}
