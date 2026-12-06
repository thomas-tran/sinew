using System;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Messaging.Tests.Publishing;

public class OutboxPublishTests
{
    private sealed class TenantCaller(string tenant, string userId) : ICallerContext
    {
        public CallerKind Kind => CallerKind.User;

        public string? UserId => userId;

        public string? ServiceId => null;

        public string? Tenant => tenant;

        public DateTimeOffset? Deadline => null;

        public string? ActingFor => null;

        public IReadOnlyList<Claim> Claims => [];
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OrderShipped Shipped(Guid? id = null) => new(id ?? Guid.NewGuid(), "post");

    [Fact]
    public async Task Publish_in_a_scope_transaction_is_sent_after_commit_with_the_contract_name_and_version()
    {
        await using var app = OutboxApp.Create();
        var sink = await app.ListenAsync("shipping");
        var evt = Shipped();
        await using (var transaction = await app.Store.BeginTransactionAsync(Ct))
        {
            using var _ = app.Transactions.Use(transaction);
            await app.Dispatcher.PublishAsync(evt, Ct);
            await transaction.CommitAsync(Ct);
        }

        var result = await app.Relay.RunOnceAsync(Ct);

        var delivered = await sink.NextAsync();
        Assert.Equal(1, result.Sent);
        Assert.True(CloudEventsHeaders.TryRead(delivered.Headers, out var header, out var error), error);
        Assert.Equal(new ContractKey("orders.order-shipped", 2), header.Contract);
        Assert.Equal(evt.OrderId.ToString(), header.OrderingKey);
    }

    [Fact]
    public async Task Publish_in_a_scope_transaction_stages_nothing_until_it_commits()
    {
        await using var app = OutboxApp.Create();
        await using var transaction = await app.Store.BeginTransactionAsync(Ct);
        using var _ = app.Transactions.Use(transaction);

        await app.Dispatcher.PublishAsync(Shipped(), Ct);
        var beforeCommit = await app.Relay.RunOnceAsync(Ct);
        await transaction.CommitAsync(Ct);
        var afterCommit = await app.Relay.RunOnceAsync(Ct);

        Assert.Equal(0, beforeCommit.Sent);
        Assert.Equal(1, afterCommit.Sent);
    }

    [Fact]
    public async Task Publish_in_a_transaction_that_rolls_back_sends_nothing()
    {
        await using var app = OutboxApp.Create();
        var sink = await app.ListenAsync("shipping");
        await using (var transaction = await app.Store.BeginTransactionAsync(Ct))
        {
            using var _ = app.Transactions.Use(transaction);
            await app.Dispatcher.PublishAsync(Shipped(), Ct);
        }

        var result = await app.Relay.RunOnceAsync(Ct);

        Assert.Equal(0, result.Sent);
        Assert.Empty(sink.Deliveries);
    }

    [Fact]
    public async Task Publish_when_the_business_step_fails_afterwards_rolls_the_event_back_too()
    {
        await using var app = OutboxApp.Create();
        var sink = await app.ListenAsync("shipping");

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var transaction = await app.Store.BeginTransactionAsync(Ct);
            using var _ = app.Transactions.Use(transaction);
            await app.Dispatcher.PublishAsync(Shipped(), Ct);
            throw new InvalidOperationException("the business write failed after the event was published");
        });

        Assert.Equal(0, (await app.Relay.RunOnceAsync(Ct)).Sent);
        Assert.Empty(sink.Deliveries);
    }

    [Fact]
    public async Task Publish_without_a_transaction_is_durable_when_it_returns()
    {
        await using var app = OutboxApp.Create();
        var sink = await app.ListenAsync("shipping");

        await app.Dispatcher.PublishAsync(Shipped(), Ct);
        var result = await app.Relay.RunOnceAsync(Ct);

        await sink.NextAsync();
        Assert.Equal(1, result.Sent);
    }

    [Fact]
    public async Task Publish_after_the_scope_transaction_was_released_stages_in_its_own_transaction()
    {
        await using var app = OutboxApp.Create();
        await using var transaction = await app.Store.BeginTransactionAsync(Ct);
        app.Transactions.Use(transaction).Dispose();

        await app.Dispatcher.PublishAsync(Shipped(), Ct);

        Assert.Equal(1, (await app.Relay.RunOnceAsync(Ct)).Sent);
    }

    [Fact]
    public async Task Publish_of_an_unregistered_contract_fails_and_stages_nothing()
    {
        await using var app = OutboxApp.Create();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await app.Dispatcher.PublishAsync(new NeverRegistered(Guid.NewGuid()), Ct));

        Assert.Contains("NeverRegistered", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, (await app.Relay.RunOnceAsync(Ct)).Sent);
    }

    [Fact]
    public async Task Publish_copies_the_tenant_of_the_caller_and_not_the_user_to_the_envelope()
    {
        await using var app = OutboxApp.Create();
        var sink = await app.ListenAsync("shipping");
        var caller = new TenantCaller("seller-42", "user-7");
        await using var scope = app.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(caller);

        await scope.ServiceProvider.GetRequiredService<IDispatcher>().PublishAsync(Shipped(), Ct);
        await app.Relay.RunOnceAsync(Ct);

        var delivered = await sink.NextAsync();
        Assert.True(CloudEventsHeaders.TryRead(delivered.Headers, out var header, out var error), error);
        Assert.Equal("seller-42", header.Tenant);
        Assert.Null(header.OriginSubject);
    }

    [Fact]
    public async Task Publish_counts_the_staging_mode()
    {
        await using var app = OutboxApp.Create();
        await using (var transaction = await app.Store.BeginTransactionAsync(Ct))
        {
            using var _ = app.Transactions.Use(transaction);
            await app.Dispatcher.PublishAsync(Shipped(), Ct);
            await transaction.CommitAsync(Ct);
        }

        await app.Dispatcher.PublishAsync(Shipped(), Ct);

        Assert.Equal(1, app.Measure.Sum("sinew.outbox.publish", "sinew.staging", "transaction"));
        Assert.Equal(1, app.Measure.Sum("sinew.outbox.publish", "sinew.staging", "own-transaction"));
    }

    [Fact]
    public async Task Publish_of_an_in_process_event_does_not_touch_the_outbox()
    {
        await using var app = OutboxApp.Create();

        await app.Dispatcher.PublishAsync(new LocalOnly(Guid.NewGuid()), Ct);

        Assert.Equal(0, (await app.Relay.RunOnceAsync(Ct)).Sent);
        Assert.Equal(0, app.Measure.Sum("sinew.outbox.publish"));
    }

    [Fact]
    public async Task Transactions_current_is_empty_until_a_transaction_is_used_and_restored_after_nesting()
    {
        await using var app = OutboxApp.Create();
        await using var outer = await app.Store.BeginTransactionAsync(Ct);
        await using var inner = await app.Store.BeginTransactionAsync(Ct);
        Assert.Null(app.Transactions.Current);

        var outerUse = app.Transactions.Use(outer);
        var innerUse = app.Transactions.Use(inner);
        Assert.Same(inner, app.Transactions.Current);
        innerUse.Dispose();
        Assert.Same(outer, app.Transactions.Current);
        outerUse.Dispose();

        Assert.Null(app.Transactions.Current);
    }

    [Fact]
    public async Task Transactions_are_per_scope_so_one_request_never_stages_into_another_requests_transaction()
    {
        await using var app = OutboxApp.Create();
        await using var transaction = await app.Store.BeginTransactionAsync(Ct);
        using var _ = app.Transactions.Use(transaction);

        await using var other = app.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();

        Assert.Null(other.ServiceProvider.GetRequiredService<StoreTransactionAccessor>().Current);
    }
}
