using System;
using System.Collections.Generic;

namespace Sinew.Messaging.Tests;

internal static class Samples
{
    public static readonly Guid OrderId = Guid.Parse("0192f3c1-7d2e-7a10-9c4b-5e8f0a1b2c3d");

    public static EnvelopeHeader FullHeader() => new()
    {
        Id = Guid.Parse("0192f3c1-7d2e-7a10-9c4b-5e8f0a1b2c3d"),
        Source = "/services/orders",
        Contract = new ContractKey("orders.order-placed", 1),
        Time = new DateTimeOffset(2026, 12, 5, 10, 15, 30, 123, TimeSpan.Zero),
        ContentType = "application/json",
        Subject = "orders.au",
        CorrelationId = Guid.Parse("0192f3c1-7d2e-7a10-9c4b-5e8f0a1b2c3e"),
        CausationId = Guid.Parse("0192f3c1-7d2e-7a10-9c4b-5e8f0a1b2c3f"),
        Tenant = "seller-42",
        OrderingKey = "0192f3c1",
        ExpiresAt = new DateTimeOffset(2026, 12, 5, 10, 20, 30, TimeSpan.Zero),
        OriginSubject = "c-8a1f",
        Headers = new Dictionary<string, string> { ["x-channel"] = "web" },
    };

    public static EnvelopeHeader MinimalHeader() => new()
    {
        Id = Guid.Parse("0192f3c1-7d2e-7a10-9c4b-5e8f0a1b2c3d"),
        Source = "/services/orders",
        Contract = new ContractKey("orders.order-placed", 1),
        Time = new DateTimeOffset(2026, 12, 5, 10, 15, 30, 123, TimeSpan.Zero),
        ContentType = "application/json",
    };
}
