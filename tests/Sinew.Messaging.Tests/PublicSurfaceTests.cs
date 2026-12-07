using System;
using System.Linq;
using System.Reflection;
using Sinew.Messaging;

namespace Sinew.Messaging.Tests;

/// <summary>
/// Types with no use outside the package are internal: hiding is reversible in 1.1, exposing is not. Each one is reached
/// by the supported public path (the relay, <c>AddSagaTimeouts</c>, the contract registry builder).
/// </summary>
public class PublicSurfaceTests
{
    private static readonly Assembly Messaging = typeof(MessageSerializer).Assembly;

    [Theory]
    [InlineData("Sinew.Messaging.BackoffPolicy")]
    [InlineData("Sinew.Messaging.SagaTimeout")]
    [InlineData("Sinew.Messaging.JsonContractCodec`1")]
    public void Implementation_type_is_not_public(string fullName)
    {
        var type = Messaging.GetType(fullName, throwOnError: true);

        Assert.NotNull(type);
        Assert.False(type.IsPublic, $"{fullName} must be internal.");
    }

    [Fact]
    public void Saga_timeout_wire_name_stays_public_and_unchanged()
    {
        Assert.Equal("sinew.saga-timeout", SagaContracts.TimeoutWireName);
    }
}
