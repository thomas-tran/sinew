using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging.Tests.Checkout;
using Sinew.Messaging.Tests.DocSamples;
using Sinew.Messaging.Tests.Hosting;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests;

/// <summary>A setting that cannot work is refused when the service is configured, not left to hang or fail on the first message.</summary>
public class OptionValidationTests
{
    private static void Refuses(string setting, Action<SinewMessagingBuilder> configure)
    {
        var failure = Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            configure(messaging);
        }));
        Assert.Equal(setting, failure.ParamName);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1000)]
    public void A_relay_lease_that_is_not_positive_is_refused(int milliseconds) =>
        Refuses(nameof(RelayOptions.LeaseTtl), m => m.ConfigureRelay(o => o.LeaseTtl = TimeSpan.FromMilliseconds(milliseconds)));

    [Theory]
    [InlineData(0)]
    [InlineData(-1000)]
    public void A_relay_poll_interval_that_is_not_positive_is_refused(int milliseconds)
    {
        Refuses(nameof(RelayOptions.ActivePollInterval), m => m.ConfigureRelay(o => o.ActivePollInterval = TimeSpan.FromMilliseconds(milliseconds)));
        Refuses(nameof(RelayOptions.IdlePollInterval), m => m.ConfigureRelay(o => o.IdlePollInterval = TimeSpan.FromMilliseconds(milliseconds)));
    }

    [Fact]
    public void A_relay_backoff_that_cannot_grow_is_refused()
    {
        Refuses(nameof(RelayOptions.BackoffInitial), m => m.ConfigureRelay(o => o.BackoffInitial = TimeSpan.Zero));
        Refuses(nameof(RelayOptions.BackoffMax), m => m.ConfigureRelay(o =>
        {
            o.BackoffInitial = TimeSpan.FromSeconds(10);
            o.BackoffMax = TimeSpan.FromSeconds(1);
        }));
        Refuses(nameof(RelayOptions.BatchSize), m => m.ConfigureRelay(o => o.BatchSize = 0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1000)]
    public void An_idempotency_window_or_wait_that_is_not_positive_is_refused(int milliseconds)
    {
        Refuses(nameof(IdempotencyOptions.DefaultWindow), m => m.ConfigureIdempotency(o => o.DefaultWindow = TimeSpan.FromMilliseconds(milliseconds)));
        Refuses(nameof(IdempotencyOptions.ConcurrentWait), m => m.ConfigureIdempotency(o => o.ConcurrentWait = TimeSpan.FromMilliseconds(milliseconds)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1000)]
    public void A_recurring_tick_that_is_not_positive_is_refused(int milliseconds) =>
        Refuses(nameof(RecurringOptions.TickInterval), m => m.ConfigureRecurring(o => o.TickInterval = TimeSpan.FromMilliseconds(milliseconds)));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_recurring_scheduler_that_handles_no_schedule_per_tick_is_refused(int count) =>
        Refuses(nameof(RecurringOptions.MaxSchedulesPerTick), m => m.ConfigureRecurring(o => o.MaxSchedulesPerTick = count));

    [Fact]
    public void A_negative_missed_threshold_is_refused() =>
        Refuses(nameof(RecurringOptions.MissedThreshold), m => m.ConfigureRecurring(o => o.MissedThreshold = TimeSpan.FromSeconds(-1)));

    [Fact]
    public void A_negative_retry_delay_on_a_subscription_is_refused()
    {
        Refuses(nameof(SubscriptionOptions.RetryBaseDelay), m => m.Subscribe("orders", "billing", o => o.RetryBaseDelay = TimeSpan.FromSeconds(-1)));
        Refuses(nameof(SubscriptionOptions.RetryMaxDelay), m => m.Subscribe("orders", "billing", o => o.RetryMaxDelay = TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void Edge_values_that_work_are_still_accepted()
    {
        var services = new ServiceCollection();

        services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            messaging.UseHost();
            messaging.AddContract(HostingJsonContext.Default.ShipmentBooked, destination: "orders");
            messaging.ConfigureRecurring(o => o.MissedThreshold = TimeSpan.Zero);
            messaging.Subscribe("orders", "billing", o =>
            {
                o.RetryBaseDelay = TimeSpan.Zero;
                o.RetryMaxDelay = TimeSpan.Zero;
            });
        });
    }

    [Fact]
    public async Task A_consumer_built_by_hand_refuses_a_negative_retry_delay()
    {
        await using var shop = new ShopHarness();

        Assert.Throws<ArgumentOutOfRangeException>(() => new MessageConsumer(
            shop.Store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "orders", RetryBaseDelay = TimeSpan.FromSeconds(-1) }, shop.Meters));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MessageConsumer(
            shop.Store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "orders", RetryMaxDelay = TimeSpan.FromSeconds(-1) }, shop.Meters));
    }

    [Fact]
    public void A_saga_host_refuses_settings_that_cannot_work()
    {
        var time = TimeProvider.System;

        Assert.Equal(nameof(SagaOptions.ConflictRetries), Assert.Throws<ArgumentOutOfRangeException>(() => new SagaHost(time, new SagaOptions { ConflictRetries = -1 })).ParamName);
        Assert.Equal(nameof(SagaOptions.NotFoundRetryWindow), Assert.Throws<ArgumentOutOfRangeException>(() => new SagaHost(time, new SagaOptions { NotFoundRetryWindow = TimeSpan.FromSeconds(-1) })).ParamName);
        Assert.Equal(nameof(SagaOptions.RecentMessageIds), Assert.Throws<ArgumentOutOfRangeException>(() => new SagaHost(time, new SagaOptions { RecentMessageIds = 0 })).ParamName);
    }

    [Fact]
    public void A_saga_host_accepts_no_inline_retry_and_no_not_found_window()
    {
        _ = new SagaHost(TimeProvider.System, new SagaOptions { ConflictRetries = 0, NotFoundRetryWindow = TimeSpan.Zero, RecentMessageIds = 1 });
    }

    [Fact]
    public void A_saga_timeout_or_retention_that_is_not_positive_is_refused()
    {
        Assert.Equal(nameof(SagaDefinition<CheckoutSaga, CheckoutState>.Timeout), Assert.Throws<ArgumentOutOfRangeException>(() => CheckoutSaga.Definition().Timeout = TimeSpan.Zero).ParamName);
        Assert.Equal(nameof(SagaDefinition<CheckoutSaga, CheckoutState>.Retention), Assert.Throws<ArgumentOutOfRangeException>(() => CheckoutSaga.Definition().Retention = TimeSpan.FromSeconds(-1)).ParamName);
    }

    [Fact]
    public void A_saga_can_still_run_without_a_timeout()
    {
        var definition = CheckoutSaga.Definition();

        definition.Timeout = null;

        Assert.Null(definition.Timeout);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_serializer_that_accepts_no_payload_is_refused(int maxPayloadBytes)
    {
        var failure = Assert.Throws<ArgumentOutOfRangeException>(() => new MessageSerializer(
            MessagingSamples.BuildContracts(), TimeProvider.System, new MessageSerializerOptions { ServiceName = "orders", MaxPayloadBytes = maxPayloadBytes }));

        Assert.Equal(nameof(MessageSerializerOptions.MaxPayloadBytes), failure.ParamName);
    }
}
