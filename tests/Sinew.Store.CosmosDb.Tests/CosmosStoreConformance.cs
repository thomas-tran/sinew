using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Sinew.Testing.Conformance;

namespace Sinew.Store.CosmosDb.Tests;

[Trait("Category", "Integration")]
public sealed class CosmosStoreConformance(CosmosEmulatorFixture emulator) : StoreConformanceTests
{
    protected override int MaxRowsPerTransaction => 99;

    protected override async ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct) =>
        (await TestStore.CreateAsync(emulator, time, ct)).Store;
}

[Trait("Category", "Integration")]
public sealed class CosmosRetentionConformance(CosmosEmulatorFixture emulator) : RetentionStoreConformanceTests
{
    protected override int MaxRowsPerTransaction => 99;

    protected override async ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct) =>
        (await TestStore.CreateAsync(emulator, time, ct)).Store;
}

[Trait("Category", "Integration")]
public sealed class CosmosReceiptConformance(CosmosEmulatorFixture emulator) : ReceiptStoreConformanceTests
{
    protected override async ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct) =>
        (await TestStore.CreateAsync(emulator, time, ct)).Store;
}

[Trait("Category", "Integration")]
public sealed class CosmosRecurringConformance(CosmosEmulatorFixture emulator) : RecurringStoreConformanceTests
{
    protected override async ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct) =>
        (await TestStore.CreateAsync(emulator, time, ct)).Store;
}

[Trait("Category", "Integration")]
public sealed class CosmosQuarantineConformance(CosmosEmulatorFixture emulator) : QuarantineStoreConformanceTests
{
    protected override async ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct) =>
        (await TestStore.CreateAsync(emulator, time, ct)).Store;
}

[Trait("Category", "Integration")]
public sealed class CosmosOutboxQuarantineConformance(CosmosEmulatorFixture emulator) : OutboxQuarantineStoreConformanceTests
{
    protected override async ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct) =>
        (await TestStore.CreateAsync(emulator, time, ct)).Store;
}
