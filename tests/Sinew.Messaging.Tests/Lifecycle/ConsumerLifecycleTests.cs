using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging.Tests.Lifecycle;

/// <summary>Documented order: validate, dedupe, handler, OnSucceeded, settle. No user code runs after settlement.</summary>
public class ConsumerLifecycleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Stands in for the transport's handle: records what the consumer asked of it. The consumer must only renew.</summary>
    internal sealed class SpyReceived : IReceivedMessage
    {
        private int _renewals;

        public List<string> Settlements { get; } = [];

        public Func<Exception?>? RenewFailure { get; set; }

        public int Renewals => Volatile.Read(ref _renewals);

        public ValueTask CompleteAsync(CancellationToken ct) => Record("complete");

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => Record("retry");

        public ValueTask RejectAsync(string reason, CancellationToken ct) => Record("reject");

        public ValueTask RenewLeaseAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _renewals);
            return RenewFailure?.Invoke() is { } failure ? throw failure : default;
        }

        private ValueTask Record(string what)
        {
            Settlements.Add(what);
            return default;
        }
    }

    internal sealed class CollectingLogger : ILogger<MessageConsumer>
    {
        public List<(LogLevel Level, int EventId, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, eventId.Id, formatter(state, exception)));
            }
        }
    }

    internal static IncomingEnvelope Envelope(SerializedMessage message, int deliveryCount = 1, SpyReceived? received = null) => new()
    {
        Headers = CloudEventsHeaders.Write(message.Header),
        Payload = message.Payload,
        DeliveryCount = deliveryCount,
        Received = received ?? new SpyReceived(),
    };

    internal static MessageConsumer Consumer(ShopHarness shop, Action<MessageConsumerOptions>? configure = null, ILogger<MessageConsumer>? logger = null)
    {
        var options = new MessageConsumerOptions { Name = "inventory" };
        configure?.Invoke(options);
        return new MessageConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time, options, shop.Meters, logger);
    }

    internal static SerializedMessage Placed(ShopHarness shop) => shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "SKU-1", 2));

    [Fact]
    public async Task Handler_then_OnSucceeded_run_in_order_and_the_consumer_only_returns_the_decision()
    {
        await using var shop = new ShopHarness();
        var steps = new List<string>();
        var received = new SpyReceived();
        var consumer = Consumer(shop, o => o.OnSucceeded = (_, _) =>
        {
            steps.Add("onSucceeded");
            return default;
        }).Handle<OrderPlaced>((_, _, _) =>
        {
            steps.Add("handler");
            return default;
        });

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop), received: received), Ct);

        Assert.Equal(["handler", "onSucceeded"], steps);
        Assert.Equal(SettlementKind.Complete, decision.Kind);
        // Settling is the transport's job, after the sink returns. If the consumer settled itself, user code could run after settlement.
        Assert.Empty(received.Settlements);
    }

    [Fact]
    public async Task OnSucceeded_sees_the_handlers_effects_already_committed()
    {
        await using var shop = new ShopHarness();
        InboxOutcome? seen = null;
        var message = Placed(shop);
        var consumer = Consumer(shop, o => o.OnSucceeded = async (context, ct) =>
        {
            await using var tx = await shop.Store.BeginTransactionAsync(ct);
            seen = await tx.RecordInboxAsync(new InboxEntry(context.Header.Tenant, "inventory", context.Header.Id, PayloadHash.Compute(message.Payload.Span)), ct);
        }).Handle<OrderPlaced>((_, _, _) => default);

        await consumer.OnMessageAsync(Envelope(message), Ct);

        // A committed inbox record is a duplicate to anyone else. Seeing Recorded would mean the hook ran inside the open transaction.
        Assert.Equal(InboxOutcome.Duplicate, seen);
    }

    [Fact]
    public async Task OnSucceeded_context_carries_the_envelope_the_delivery_count_and_that_it_is_not_a_duplicate()
    {
        await using var shop = new ShopHarness();
        ConsumerSucceededContext? seen = null;
        var message = Placed(shop);
        var consumer = Consumer(shop, o => o.OnSucceeded = (context, _) =>
        {
            seen = context;
            return default;
        }).Handle<OrderPlaced>((_, _, _) => default);

        await consumer.OnMessageAsync(Envelope(message, 2), Ct);

        Assert.NotNull(seen);
        Assert.Equal("inventory", seen.Consumer);
        Assert.Equal(message.Header.Id, seen.Header.Id);
        Assert.Equal(2, seen.DeliveryCount);
        Assert.False(seen.IsDuplicate);
        Assert.Equal("inventory:" + message.Header.Id, seen.IdempotencyKey);
    }

    [Fact]
    public async Task OnSucceeded_throwing_prevents_completion_and_runs_the_failure_policy()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop, o =>
        {
            o.RetryBaseDelay = TimeSpan.FromSeconds(4);
            o.OnSucceeded = (_, _) => throw new InvalidOperationException("downstream unavailable");
        }).Handle<OrderPlaced>((_, _, _) => default);

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.Equal(SettlementKind.RetryLater, decision.Kind);
        Assert.Equal(TimeSpan.FromSeconds(4), decision.Delay);
    }

    [Fact]
    public async Task OnSucceeded_throwing_on_the_last_attempt_rejects_as_retries_exhausted()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop, o =>
        {
            o.MaxDeliveryAttempts = 2;
            o.OnSucceeded = (_, _) => throw new InvalidOperationException("downstream unavailable");
        }).Handle<OrderPlaced>((_, _, _) => default);

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop), 2), Ct);

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.Equal(RejectReason.RetriesExhausted, decision.Reason);
    }

    [Fact]
    public async Task A_redelivery_the_inbox_calls_a_duplicate_still_runs_OnSucceeded_so_a_hook_that_failed_once_is_not_lost()
    {
        await using var shop = new ShopHarness();
        var handlerRuns = 0;
        var hookRuns = new List<bool>();
        var consumer = Consumer(shop, o => o.OnSucceeded = (context, _) =>
        {
            hookRuns.Add(context.IsDuplicate);
            return hookRuns.Count == 1 ? throw new InvalidOperationException("first hook fails") : default;
        }).Handle<OrderPlaced>((_, _, _) =>
        {
            handlerRuns++;
            return default;
        });
        var message = Placed(shop);

        var first = await consumer.OnMessageAsync(Envelope(message, 1), Ct);
        var second = await consumer.OnMessageAsync(Envelope(message, 2), Ct);

        Assert.Equal(SettlementKind.RetryLater, first.Kind);
        Assert.Equal(SettlementKind.Complete, second.Kind);
        Assert.Equal(1, handlerRuns);
        Assert.Equal([false, true], hookRuns);
    }

    [Fact]
    public async Task OnFailed_runs_with_the_retry_decision_before_the_consumer_returns()
    {
        await using var shop = new ShopHarness();
        ConsumerFailedContext? seen = null;
        var boom = new InvalidOperationException("boom");
        var consumer = Consumer(shop, o => o.OnFailed = (context, _) =>
        {
            seen = context;
            return default;
        }).Handle<OrderPlaced>((_, _, _) => throw boom);

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop), 2), Ct);

        Assert.NotNull(seen);
        Assert.Equal(ConsumerStage.Handler, seen.Stage);
        Assert.Same(boom, seen.Exception);
        Assert.Equal(2, seen.DeliveryCount);
        Assert.Equal(SettlementKind.RetryLater, seen.Decision.Kind);
        Assert.Equal(decision, seen.Decision);
    }

    [Fact]
    public async Task OnFailed_runs_before_a_reject_and_sees_the_stage_that_failed()
    {
        await using var shop = new ShopHarness();
        ConsumerFailedContext? seen = null;
        var consumer = Consumer(shop, o =>
        {
            o.MaxDeliveryAttempts = 1;
            o.OnSucceeded = (_, _) => throw new InvalidOperationException("hook");
            o.OnFailed = (context, _) =>
            {
                seen = context;
                return default;
            };
        }).Handle<OrderPlaced>((_, _, _) => default);

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.NotNull(seen);
        Assert.Equal(ConsumerStage.OnSucceeded, seen.Stage);
        Assert.Equal(SettlementKind.Reject, seen.Decision.Kind);
        Assert.Equal(RejectReason.RetriesExhausted, seen.Decision.Reason);
    }

    [Fact]
    public async Task OnFailed_runs_when_the_handler_refuses_the_message_for_good()
    {
        await using var shop = new ShopHarness();
        ConsumerFailedContext? seen = null;
        var consumer = Consumer(shop, o => o.OnFailed = (context, _) =>
        {
            seen = context;
            return default;
        }).Handle<OrderPlaced>((_, _, _) => throw new RejectMessageException("OutOfStock", "No stock."));

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.Equal("OutOfStock", decision.Reason);
        Assert.Equal("OutOfStock", seen?.Decision.Reason);
        Assert.Equal(ConsumerStage.Handler, seen?.Stage);
    }

    [Fact]
    public async Task OnFailed_runs_when_validation_refuses_the_message()
    {
        await using var shop = new ShopHarness();
        ConsumerFailedContext? seen = null;
        var consumer = Consumer(shop, o => o.OnFailed = (context, _) =>
        {
            seen = context;
            return default;
        });

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.Equal(RejectReason.NoHandler, decision.Reason);
        Assert.Equal(ConsumerStage.Validation, seen?.Stage);
        Assert.Null(seen?.Exception);
    }

    [Fact]
    public async Task OnFailed_throwing_is_logged_and_the_failure_decision_stands()
    {
        await using var shop = new ShopHarness();
        var logger = new CollectingLogger();
        var consumer = Consumer(shop, o => o.OnFailed = (_, _) => throw new InvalidOperationException("alert sink down"), logger)
            .Handle<OrderPlaced>((_, _, _) => throw new InvalidOperationException("boom"));

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.Equal(SettlementKind.RetryLater, decision.Kind);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.EventId == 202);
        Assert.Equal(1, shop.Measure.Sum("sinew.consumer.hook.failures", "sinew.hook", "on-failed"));
    }

    [Fact]
    public async Task OnSucceeded_failing_is_counted_by_hook()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop, o => o.OnSucceeded = (_, _) => throw new InvalidOperationException("hook"))
            .Handle<OrderPlaced>((_, _, _) => default);

        await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.Equal(1, shop.Measure.Sum("sinew.consumer.hook.failures", "sinew.hook", "on-succeeded"));
    }

    [Fact]
    public async Task A_handler_exception_does_not_run_OnSucceeded()
    {
        await using var shop = new ShopHarness();
        var hookRuns = 0;
        var consumer = Consumer(shop, o => o.OnSucceeded = (_, _) =>
        {
            hookRuns++;
            return default;
        }).Handle<OrderPlaced>((_, _, _) => throw new InvalidOperationException("boom"));

        await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.Equal(0, hookRuns);
    }

    [Fact]
    public async Task Cancellation_during_OnSucceeded_is_not_a_failure_and_reaches_the_receiver()
    {
        await using var shop = new ShopHarness();
        using var stop = new CancellationTokenSource();
        var failedRuns = 0;
        var consumer = Consumer(shop, o =>
        {
            o.OnSucceeded = async (_, ct) =>
            {
                await stop.CancelAsync();
                ct.ThrowIfCancellationRequested();
            };
            o.OnFailed = (_, _) =>
            {
                failedRuns++;
                return default;
            };
        }).Handle<OrderPlaced>((_, _, _) => default);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await consumer.OnMessageAsync(Envelope(Placed(shop)), stop.Token));

        Assert.Equal(0, failedRuns);
    }

    [Fact]
    public async Task The_lease_is_renewed_while_OnSucceeded_runs_and_not_after_it_returns()
    {
        await using var shop = new ShopHarness();
        var received = new SpyReceived();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var consumer = Consumer(shop, o =>
        {
            o.HookLeaseRenewInterval = TimeSpan.FromSeconds(10);
            o.OnSucceeded = async (_, _) =>
            {
                entered.SetResult();
                await release.Task;
            };
        }).Handle<OrderPlaced>((_, _, _) => default);

        var running = consumer.OnMessageAsync(Envelope(Placed(shop), received: received), Ct).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (received.Renewals < 4)
        {
            guard.Token.ThrowIfCancellationRequested();
            shop.Time.Advance(TimeSpan.FromSeconds(10));
            await Task.Yield();
        }

        release.SetResult();
        await running;
        var after = received.Renewals;
        shop.Time.Advance(TimeSpan.FromMinutes(5));
        await Task.Yield();

        Assert.True(after >= 4, "One renewal at the start and one per interval while the hook ran.");
        Assert.Equal(after, received.Renewals);
    }

    [Fact]
    public async Task A_renewal_that_fails_does_not_fail_the_hook_and_is_logged()
    {
        await using var shop = new ShopHarness();
        var logger = new CollectingLogger();
        var received = new SpyReceived { RenewFailure = () => new InvalidOperationException("broker said no") };
        var consumer = Consumer(shop, o => o.OnSucceeded = (_, _) => default, logger).Handle<OrderPlaced>((_, _, _) => default);

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop), received: received), Ct);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.EventId == 203);
    }

    [Fact]
    public async Task Without_hooks_the_lease_is_not_touched()
    {
        await using var shop = new ShopHarness();
        var received = new SpyReceived();
        var consumer = Consumer(shop).Handle<OrderPlaced>((_, _, _) => default);

        await consumer.OnMessageAsync(Envelope(Placed(shop), received: received), Ct);

        Assert.Equal(0, received.Renewals);
    }

    [Fact]
    public async Task Rejections_carry_their_detail_as_the_settlement_description()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop, o => o.MaxDeliveryAttempts = 1).Handle<OrderPlaced>((_, _, _) => throw new InvalidOperationException("secret detail"));

        var decision = await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);

        Assert.Equal(RejectReason.RetriesExhausted, decision.Reason);
        Assert.Equal("The handler failed on 1 deliveries.", decision.Description);
        // The exception message can hold data from the payload, so only its type travels to the broker.
        Assert.DoesNotContain("secret", decision.Description, StringComparison.Ordinal);
        Assert.Equal(typeof(InvalidOperationException).FullName, decision.Properties?["exception.type"]);
    }
}
