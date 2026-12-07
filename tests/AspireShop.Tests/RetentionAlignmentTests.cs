using System;
using AspireShop.Common;
using AspireShop.Notifications;
using Microsoft.Extensions.Configuration;

namespace AspireShop.Tests;

/// <summary>
/// Sinew advises that a saga tombstone lives at least as long as the dedupe window (<c>SagaDefinition.Retention</c>). These tests
/// need no containers: they read the sample's own configuration code.
/// </summary>
public sealed class RetentionAlignmentTests
{
    private static IConfiguration Configuration(params (string Key, string Value)[] values)
    {
        var data = new System.Collections.Generic.Dictionary<string, string?>();
        foreach (var (key, value) in values)
        {
            data[key] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
    }

    [Fact]
    public void Saga_tombstone_with_default_settings_lasts_as_long_as_the_inbox_window()
    {
        var configuration = Configuration();

        var settings = OrderSagaSettings.From(configuration);
        var saga = OrderSaga.Definition(settings);

        Assert.True(saga.Retention >= ShopInfrastructure.InboxWindow(configuration), $"Tombstone {saga.Retention} is shorter than the inbox window.");
    }

    [Fact]
    public void Saga_tombstone_follows_a_longer_configured_inbox_window()
    {
        var configuration = Configuration(("Shop:Retention:Inbox", "30.00:00:00"));

        var saga = OrderSaga.Definition(OrderSagaSettings.From(configuration));

        Assert.Equal(TimeSpan.FromDays(30), saga.Retention);
    }
}
