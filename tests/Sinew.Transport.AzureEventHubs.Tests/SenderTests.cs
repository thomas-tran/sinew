using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs;
using Sinew.Messaging;

namespace Sinew.Transport.AzureEventHubs.Tests;

/// <summary>How envelopes become events and what is reported when some are not accepted.</summary>
public sealed class SenderTests
{
    private static OutgoingEnvelope Envelope(string id, string? key = null, byte[]? payload = null) => EventHubsHarness.Envelope(id, payload, orderingKey: key);

    [Fact]
    public async Task The_partition_key_is_the_ordering_key_within_its_tenant()
    {
        await using var harness = new EventHubsHarness();

        await harness.SendAsync(
            EventHubsHarness.Envelope("a", orderingKey: "order-1", tenant: "seller-42"),
            EventHubsHarness.Envelope("b", orderingKey: "order-1"),
            EventHubsHarness.Envelope("c", tenant: "seller-42"));

        Assert.Equal(["seller-42/order-1", "order-1", null], harness.Namespace.Batches.Select(b => b.Key));
    }

    [Fact]
    public async Task A_key_longer_than_the_service_allows_is_replaced_by_its_hash()
    {
        await using var harness = new EventHubsHarness();
        var fits = new string('k', 128);
        var tooLong = new string('k', 129);

        await harness.SendAsync(Envelope("a", fits), Envelope("b", tooLong), Envelope("c", tooLong), Envelope("d", tooLong + "x"));

        var keys = harness.Namespace.Batches.Select(b => b.Key!).ToArray();
        Assert.Equal(3, keys.Length);
        Assert.Equal(fits, keys[0]);
        Assert.All(keys[1..], key => Assert.InRange(key.Length, 1, 128));
        Assert.NotEqual(keys[1], keys[2]);
    }

    [Fact]
    public async Task Neighbours_with_one_key_share_a_batch_and_the_order_of_the_call_is_kept()
    {
        await using var harness = new EventHubsHarness();

        await harness.SendAsync(Envelope("a1", "a"), Envelope("a2", "a"), Envelope("b1", "b"), Envelope("a3", "a"));

        Assert.Equal(
            [["a1", "a2"], ["b1"], ["a3"]],
            harness.Namespace.Batches.Select(b => b.MessageIds));
    }

    [Fact]
    public async Task A_batch_that_is_full_is_sent_and_a_new_one_started()
    {
        await using var harness = new EventHubsHarness();
        var half = new byte[600 * 1024];

        await harness.SendAsync(Envelope("a", "k", half), Envelope("b", "k", half), Envelope("c", "k"));

        Assert.Equal([["a"], ["b", "c"]], harness.Namespace.Batches.Select(b => b.MessageIds));
    }

    [Fact]
    public async Task A_failed_batch_reports_its_first_message_and_all_after_it_and_sends_nothing_more()
    {
        await using var harness = new EventHubsHarness();
        var failure = new EventHubsException(true, "orders", "busy", EventHubsException.FailureReason.ServiceBusy);
        harness.Namespace.FailSend = events => events.Any(e => e.MessageId == "b2") ? failure : null;

        var error = await Assert.ThrowsAsync<SendBatchException>(() => harness.SendAsync(Envelope("a", "a"), Envelope("b1", "b"), Envelope("b2", "b"), Envelope("c", "c")));

        Assert.Equal([1, 2, 3], error.FailedIndexes);
        Assert.Same(failure, error.InnerException);
        Assert.Equal([["a"]], harness.Namespace.Batches.Select(b => b.MessageIds));
    }

    [Fact]
    public async Task A_batch_that_cannot_be_opened_leaves_the_earlier_ones_sent_and_reports_the_rest()
    {
        await using var harness = new EventHubsHarness();
        harness.Namespace.FailOpen = key => key == "b" ? new EventHubsException(true, "orders", "busy") : null;

        var error = await Assert.ThrowsAsync<SendBatchException>(() => harness.SendAsync(Envelope("a", "a"), Envelope("b", "b")));

        Assert.Equal([1], error.FailedIndexes);
        Assert.Equal([["a"]], harness.Namespace.Batches.Select(b => b.MessageIds));
    }

    [Fact]
    public async Task A_message_that_does_not_fit_is_named_and_the_ones_before_it_are_sent()
    {
        await using var harness = new EventHubsHarness();

        var error = await Assert.ThrowsAsync<SendBatchException>(() => harness.SendAsync(Envelope("a", "k"), Envelope("big", "k", new byte[2 * 1024 * 1024]), Envelope("c", "k")));

        Assert.Equal([1, 2], error.FailedIndexes);
        Assert.Contains("big", error.Message, StringComparison.Ordinal);
        Assert.Contains("claim check", error.Message, StringComparison.Ordinal);
        Assert.Equal([["a"]], harness.Namespace.Batches.Select(b => b.MessageIds));
    }

    [Fact]
    public async Task A_message_for_later_is_refused_because_the_service_cannot_delay()
    {
        await using var harness = new EventHubsHarness();
        var now = harness.Time.GetUtcNow();

        await harness.SendAsync(EventHubsHarness.Envelope("due", deliverAt: now));
        var error = await Assert.ThrowsAsync<SendBatchException>(() => harness.SendAsync(Envelope("a"), EventHubsHarness.Envelope("later", deliverAt: now.AddMinutes(1))));

        Assert.Equal([1], error.FailedIndexes);
        Assert.Contains("later", error.Message, StringComparison.Ordinal);
        Assert.Equal([["due"], ["a"]], harness.Namespace.Batches.Select(b => b.MessageIds));
    }

    [Fact]
    public async Task A_header_with_the_reserved_prefix_is_refused()
    {
        await using var harness = new EventHubsHarness();
        var spoof = EventHubsHarness.Envelope("a", extraHeaders: new Dictionary<string, string> { ["sinew.redeliveries"] = "9" });

        var error = await Assert.ThrowsAsync<SendBatchException>(() => harness.SendAsync(spoof));

        Assert.Contains("sinew.redeliveries", error.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Namespace.Batches);
    }

    [Fact]
    public async Task A_cancelled_send_ends_as_cancelled_and_not_as_a_failed_batch()
    {
        await using var harness = new EventHubsHarness();
        var sender = await harness.SenderAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await sender.SendBatchAsync(new[] { Envelope("a") }, cancelled.Token));
    }

    [Fact]
    public async Task An_empty_batch_sends_nothing()
    {
        await using var harness = new EventHubsHarness();

        await harness.SendAsync();

        Assert.Empty(harness.Namespace.Batches);
    }

    [Fact]
    public async Task Senders_of_one_hub_share_a_connection_that_the_transport_closes()
    {
        var harness = new EventHubsHarness(o => o.Hub("invoices", "orders"));
        await harness.SenderAsync();
        await harness.SenderAsync("invoices");

        await harness.DisposeAsync();

        Assert.True(Assert.Single(harness.Connector.Producers).Disposed);
    }
}
