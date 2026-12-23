using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sinew.Infrastructure;
using Sinew.Tests.Shop;
using Sinew.Tests.Support;

namespace Sinew.Tests;

public class SystemScopeTests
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

    private sealed class CountingScopes(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        public int Created { get; private set; }

        public int Disposed { get; private set; }

        public IServiceScope CreateScope()
        {
            Created++;
            return new Scope(this, inner.CreateScope());
        }

        private sealed class Scope(CountingScopes owner, IServiceScope inner) : IServiceScope
        {
            public IServiceProvider ServiceProvider => inner.ServiceProvider;

            public void Dispose()
            {
                owner.Disposed++;
                inner.Dispose();
            }
        }
    }

    private static ICallerContextAccessor CallerOf(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>();

    [Fact]
    public async Task The_scope_has_the_named_system_caller()
    {
        await using var provider = new ServiceCollection().AddSinew().BuildServiceProvider(validateScopes: true);

        await using var fromFactory = provider.GetRequiredService<IServiceScopeFactory>().CreateSystemScope("nightly-audit");
        await using var fromProvider = provider.CreateSystemScope("seed-catalog");

        Assert.Equal(CallerKind.System, CallerOf(fromFactory).Current.Kind);
        Assert.Equal("system:nightly-audit", CallerOf(fromFactory).Current.ServiceId);
        Assert.Equal("system:seed-catalog", CallerOf(fromProvider).Current.ServiceId);
    }

    [Fact]
    public async Task An_integration_event_can_be_published_from_the_scope()
    {
        var publisher = new RecordingPublisher();
        await using var harness = Harness.Create(configure: services => services.AddScoped<IIntegrationEventPublisher>(_ => publisher));

        await using (var scope = harness.Services.CreateSystemScope("nightly-audit"))
        {
            await scope.ServiceProvider.GetRequiredService<IDispatcher>().PublishAsync(new OrderShipped(Guid.NewGuid()), TestContext.Current.CancellationToken);
        }

        Assert.Single(publisher.Published);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Without_a_reason_no_scope_is_created(string? reason)
    {
        await using var provider = new ServiceCollection().AddSinew().BuildServiceProvider(validateScopes: true);
        var scopes = new CountingScopes(provider.GetRequiredService<IServiceScopeFactory>());

        Assert.Throws<ArgumentException>(nameof(reason), () => scopes.CreateSystemScope(reason!));

        Assert.Equal(0, scopes.Created);
    }

    [Fact]
    public async Task Every_scope_is_written_to_the_audit_log_with_its_reason()
    {
        await using var harness = Harness.Create();

        await using var scope = harness.Services.CreateSystemScope("nightly-audit");

        var entry = Assert.Single(harness.Logs.Entries);
        Assert.Equal((LogLevel.Information, "Sinew.Audit", 3), (entry.Level, entry.Category, entry.EventId));
        Assert.Contains("nightly-audit", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_scope_of_the_caller_that_asked_keeps_its_own_caller()
    {
        await using var harness = Harness.Create(TestCallers.User("user-1"));

        await using var scope = harness.Services.CreateSystemScope("nightly-audit");

        Assert.Equal("user-1", harness.Services.GetRequiredService<ICallerContextAccessor>().Current.UserId);
        Assert.Equal(CallerKind.System, CallerOf(scope).Current.Kind);
    }

    [Fact]
    public async Task A_scope_that_cannot_get_its_caller_is_disposed()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var scopes = new CountingScopes(provider.GetRequiredService<IServiceScopeFactory>());

        Assert.Throws<InvalidOperationException>(() => scopes.CreateSystemScope("nightly-audit"));

        Assert.Equal((1, 1), (scopes.Created, scopes.Disposed));
    }
}
