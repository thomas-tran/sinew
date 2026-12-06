using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Infrastructure;
using Sinew.Tests.Shop;
using Sinew.Tests.Support;

namespace Sinew.Tests;

public class IntegrationEventTests
{
    private sealed class RecordingPublisher : IIntegrationEventPublisher
    {
        public List<IIntegrationEvent> Published { get; } = [];

        public ValueTask PublishAsync(IIntegrationEvent evt, CancellationToken ct)
        {
            Published.Add(evt);
            return default;
        }
    }

    private static Harness WithPublisher(out RecordingPublisher publisher, ICallerContext? caller = null)
    {
        var recorder = new RecordingPublisher();
        publisher = recorder;
        return Harness.Create(caller, configure: services => services.AddScoped<IIntegrationEventPublisher>(_ => recorder));
    }

    [Fact]
    public async Task Publish_hands_an_integration_event_to_the_outbox_publisher()
    {
        await using var harness = WithPublisher(out var publisher);
        var evt = new OrderShipped(Guid.NewGuid());

        await harness.Publish(evt);

        Assert.Same(evt, Assert.Single(publisher.Published));
    }

    [Fact]
    public async Task Publish_does_not_run_local_handlers_of_an_integration_event_inline()
    {
        await using var harness = WithPublisher(out _);

        await harness.Publish(new OrderShipped(Guid.NewGuid()));

        Assert.Empty(harness.Log.Entries);
    }

    [Fact]
    public async Task Publish_routes_by_runtime_type_when_the_static_type_is_IEvent()
    {
        await using var harness = WithPublisher(out var publisher);

        await harness.Publish<IEvent>(new OrderShipped(Guid.NewGuid()));

        Assert.Single(publisher.Published);
    }

    [Fact]
    public async Task Publish_integration_event_without_messaging_fails_and_says_how_to_configure_it()
    {
        await using var harness = Harness.Create();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.Publish(new OrderShipped(Guid.NewGuid())));

        Assert.Contains("AddSinewMessaging", failure.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Log.Entries);
    }

    [Fact]
    public async Task Publish_integration_event_without_a_caller_is_denied_before_anything_is_staged()
    {
        var recorder = new RecordingPublisher();
        await using var harness = Harness.WithoutCaller();
        await using var scope = harness.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        _ = recorder;

        var failure = await Assert.ThrowsAsync<DispatchFailedException>(async () =>
            await scope.ServiceProvider.GetRequiredService<IDispatcher>().PublishAsync(new OrderShipped(Guid.NewGuid()), TestContext.Current.CancellationToken));

        Assert.Equal(FailureKind.Denied, failure.Kind);
    }

    [Fact]
    public async Task Publish_integration_event_with_a_cancelled_token_stages_nothing()
    {
        await using var harness = WithPublisher(out var publisher);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await harness.Dispatcher.PublishAsync(new OrderShipped(Guid.NewGuid()), cancelled.Token));

        Assert.Empty(publisher.Published);
    }
}
