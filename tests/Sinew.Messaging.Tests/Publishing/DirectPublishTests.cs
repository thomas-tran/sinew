using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Messaging.Tests.Publishing;

/// <summary>SG-12: publishing straight to the transport, with no outbox row and no atomicity with a database write.</summary>
public class DirectPublishTests
{
    private sealed class TenantCaller(string tenant) : ICallerContext
    {
        public CallerKind Kind => CallerKind.User;

        public string? UserId => "alice";

        public string? ServiceId => null;

        public string? Tenant => tenant;

        public DateTimeOffset? Deadline => null;

        public string? ActingFor => null;

        public IReadOnlyList<Claim> Claims => [];
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Action<SinewMessagingBuilder> Cancelled() =>
        m => m.AddContract(PublishingJsonContext.Default.OrderCancelled, destination: "billing");

    private static IDirectPublisher Publisher(OutboxApp app) => app.Services.GetRequiredService<IDirectPublisher>();

    private static async Task<int> OutboxRowsAsync(OutboxApp app) => (await app.ClaimAllAsync()).Count;

    /// <summary>A profile that renames the message ID header, so a test can see that the route's profile shaped the send.</summary>
    private sealed class RenamingProfile(string? refuse = null) : IWireProfile
    {
        public string Name => "renaming";

        public string? Validate(EnvelopeHeader header, ReadOnlyMemory<byte> payload) => refuse;

        public WireOutput Write(EnvelopeHeader header, ReadOnlyMemory<byte> payload) =>
            new(new Dictionary<string, string> { ["X-Id"] = header.Id, ["X-Type"] = header.Contract.Name }, payload);

        public bool TryRead(IncomingEnvelope envelope, [NotNullWhen(true)] out ReceivedWire? received, [NotNullWhen(false)] out string? failure)
        {
            received = null;
            failure = "not used";
            return false;
        }
    }

    [Fact]
    public async Task Direct_publish_reaches_the_broker_before_it_returns_and_stages_no_outbox_row()
    {
        await using var app = OutboxApp.Create();
        var sink = await app.ListenAsync("shipping");

        var id = await Publisher(app).PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), ct: Ct);

        var delivered = await sink.NextAsync();
        Assert.Equal(id, CollectingSink.IdOf(delivered));
        Assert.Equal(0, await OutboxRowsAsync(app));
    }

    [Fact]
    public async Task Direct_publish_returns_the_id_the_caller_chose_so_a_retry_after_a_failure_carries_the_same_id()
    {
        await using var app = OutboxApp.Create();
        var sink = await app.ListenAsync("shipping");

        var id = await Publisher(app).PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), new StageOptions { MessageId = "order-17-shipped" }, Ct);

        Assert.Equal("order-17-shipped", id);
        Assert.Equal("order-17-shipped", CollectingSink.IdOf(await sink.NextAsync()));
    }

    [Fact]
    public async Task Direct_publish_throws_the_send_failure_to_the_caller_and_leaves_nothing_behind()
    {
        await using var app = OutboxApp.Create();
        app.Transport.BeforeSend = _ => new TimeoutException("broker unreachable");

        var failure = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await Publisher(app).PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), ct: Ct));

        Assert.Equal("broker unreachable", failure.Message);
        Assert.Equal(0, await OutboxRowsAsync(app));
    }

    [Fact]
    public async Task Direct_publish_applies_the_wire_profile_of_the_route()
    {
        await using var app = OutboxApp.Create(m => m.UseWireProfile("shipping", new RenamingProfile()));
        var sink = await app.ListenAsync("shipping");

        var id = await Publisher(app).PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), ct: Ct);

        var delivered = await sink.NextAsync();
        Assert.Equal(id, delivered.Headers["X-Id"]);
        Assert.Equal("orders.order-shipped", delivered.Headers["X-Type"]);
    }

    [Fact]
    public async Task Direct_publish_refuses_a_message_the_profile_cannot_write_and_sends_nothing()
    {
        await using var app = OutboxApp.Create(m => m.UseWireProfile("shipping", new RenamingProfile(refuse: "no tenants here")));
        var sink = await app.ListenAsync("shipping");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Publisher(app).PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), ct: Ct));

        Assert.Contains("no tenants here", failure.Message, StringComparison.Ordinal);
        Assert.Contains("renaming", failure.Message, StringComparison.Ordinal);
        Assert.Empty(sink.Deliveries);
    }

    [Fact]
    public async Task Direct_publish_refuses_a_delayed_message_because_nothing_holds_it()
    {
        await using var app = OutboxApp.Create();
        var sink = await app.ListenAsync("shipping");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Publisher(app).PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), new StageOptions { DeliverAt = app.Time.GetUtcNow().AddHours(1) }, Ct));

        Assert.Contains("ScheduleAsync", failure.Message, StringComparison.Ordinal);
        Assert.Empty(sink.Deliveries);
    }

    [Fact]
    public async Task Direct_publish_with_an_already_cancelled_token_sends_nothing()
    {
        await using var app = OutboxApp.Create();
        var sink = await app.ListenAsync("shipping");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await Publisher(app).PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), ct: cancelled.Token));

        Assert.Empty(sink.Deliveries);
    }

    [Fact]
    public async Task Direct_publish_copies_the_tenant_of_the_caller_like_PublishAsync_does()
    {
        await using var app = OutboxApp.Create();
        var sink = await app.ListenAsync("shipping");
        await using var scope = app.NewScope(new TenantCaller("acme"));

        await scope.ServiceProvider.GetRequiredService<IDirectPublisher>().PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), ct: Ct);

        Assert.True(CloudEventsHeaders.TryRead((await sink.NextAsync()).Headers, out var header, out var error), error);
        Assert.Equal("acme", header.Tenant);
    }

    [Fact]
    public async Task Direct_publish_counts_sent_and_failed_sends_per_destination()
    {
        await using var app = OutboxApp.Create();
        await app.ListenAsync("shipping");
        await Publisher(app).PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), ct: Ct);
        app.Transport.BeforeSend = _ => new TimeoutException();
        await Assert.ThrowsAsync<TimeoutException>(async () => await Publisher(app).PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), ct: Ct));

        Assert.Equal(1, app.Measure.Sum("sinew.direct.publish", "sinew.outcome", "sent"));
        Assert.Equal(1, app.Measure.Sum("sinew.direct.publish", "sinew.outcome", "failed"));
        Assert.Equal(2, app.Measure.Sum("sinew.direct.publish", "messaging.destination.name", "shipping"));
    }

    [Fact]
    public async Task A_direct_route_sends_PublishAsync_events_without_a_transaction_or_an_outbox_row()
    {
        await using var app = OutboxApp.Create(m => m.PublishDirect("shipping"));
        var sink = await app.ListenAsync("shipping");

        await app.Dispatcher.PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), Ct);

        await sink.NextAsync();
        Assert.Equal(0, await OutboxRowsAsync(app));
        Assert.Equal(0, app.Measure.Sum("sinew.outbox.publish"));
    }

    [Fact]
    public async Task A_direct_route_leaves_the_other_routes_in_the_outbox()
    {
        await using var app = OutboxApp.Create(m =>
        {
            Cancelled()(m);
            m.PublishDirect("shipping");
        });
        var sink = await app.ListenAsync("shipping");

        await app.Dispatcher.PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), Ct);
        await app.Dispatcher.PublishAsync(new OrderCancelled(Guid.NewGuid()), Ct);

        await sink.NextAsync();
        Assert.Equal(1, await OutboxRowsAsync(app));
    }

    [Fact]
    public async Task A_direct_route_throws_the_send_failure_from_PublishAsync()
    {
        await using var app = OutboxApp.Create(m => m.PublishDirect("shipping"));
        app.Transport.BeforeSend = _ => new TimeoutException("broker unreachable");

        await Assert.ThrowsAsync<TimeoutException>(async () =>
            await app.Dispatcher.PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), Ct));

        Assert.Equal(0, await OutboxRowsAsync(app));
    }

    [Fact]
    public void PublishDirect_for_a_destination_no_contract_uses_fails_and_names_it()
    {
        var failure = Assert.Throws<InvalidOperationException>(() => OutboxApp.Create(m => m.PublishDirect("shiping")));

        Assert.Contains("shiping", failure.Message, StringComparison.Ordinal);
    }
}
