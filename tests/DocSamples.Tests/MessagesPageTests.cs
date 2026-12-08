using System;
using System.Text.Json.Serialization;
using DocSamples.MessagesPage;
using Sinew;
using Sinew.Messaging;
using Xunit;

namespace DocSamples.Tests;

[JsonSerializable(typeof(OrderPlaced))]
[JsonSerializable(typeof(OrderPlacedV2))]
internal sealed partial class MessagesPageJson : JsonSerializerContext;

public sealed class MessagesPageTests
{
    // #region test-contract-versions
    [Fact]
    public void A_wire_name_and_version_identify_one_contract()
    {
        var registry = new ContractRegistryBuilder()
            .Add("orders.order-placed", 1, MessagesPageJson.Default.OrderPlaced, "events")
            .Add("orders.order-placed", 2, MessagesPageJson.Default.OrderPlacedV2, "events")
            .Build();

        Assert.True(registry.TryResolve(new ContractKey("orders.order-placed", 2), out _));
        Assert.False(registry.TryResolve(new ContractKey("orders.order-placed", 3), out _));
    }
    // #endregion test-contract-versions

    [Fact]
    public void Registering_the_same_wire_name_and_version_twice_is_refused()
    {
        var builder = new ContractRegistryBuilder()
            .Add("orders.order-placed", 1, MessagesPageJson.Default.OrderPlaced, "events");

        Assert.Throws<InvalidOperationException>(
            () => builder.Add("orders.order-placed", 1, MessagesPageJson.Default.OrderPlacedV2, "events"));
    }
}
