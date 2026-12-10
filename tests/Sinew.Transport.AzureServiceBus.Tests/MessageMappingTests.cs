using System.Collections.Generic;
using Azure.Messaging.ServiceBus;

namespace Sinew.Transport.AzureServiceBus.Tests;

/// <summary>The delivery count adds the deliveries before a retry copy, and a sender cannot lower it or overflow it through that property.</summary>
public class MessageMappingTests
{
    private static ServiceBusReceivedMessage Received(int deliveryCount, object? redeliveries) =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(
            messageId: "m-1",
            deliveryCount: deliveryCount,
            properties: redeliveries is null ? new Dictionary<string, object>() : new Dictionary<string, object> { [MessageProperties.Redeliveries] = redeliveries });

    [Theory]
    [InlineData(1, null, 1)]
    [InlineData(2, 3, 5)]
    [InlineData(1, -1000, 1)]
    [InlineData(1, "7", 1)]
    [InlineData(3, int.MaxValue, int.MaxValue)]
    public void Total_deliveries_add_only_a_positive_whole_number_of_earlier_deliveries(int deliveryCount, object? redeliveries, int expected) =>
        Assert.Equal(expected, ServiceBusMessageMapping.TotalDeliveries(Received(deliveryCount, redeliveries)));
}
