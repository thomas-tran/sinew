using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Sinew.Testing.Conformance;

namespace Sinew.Messaging.Tests;

public sealed class InMemoryStoreConformance : StoreConformanceTests
{
    protected override ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct) =>
        new(new InMemoryMessageStore(time));
}
