using System;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sinew.Tests.Shop;
using Sinew.Tests.Support;

namespace Sinew.Tests;

/// <summary>Every refusal for access leaves one warning and one count, so an operator can see and alert on them.</summary>
public sealed class AccessDenialAuditTests
{
    private const int AccessDenied = 4;

    private static readonly Guid SomeCart = Guid.Parse("00000000-0000-0000-0000-00000000c001");

    [Fact]
    public async Task A_caller_of_the_wrong_kind_is_logged_with_the_route_the_kind_and_the_reason_but_not_who_it_was()
    {
        await using var harness = Harness.Create(TestCallers.Workload("workload-secret-name"));

        await harness.TrySend(new PlaceOrder(SomeCart, "Sydney"));

        var (level, message, _, _, _) = Assert.Single(harness.Logs.Entries, e => e.EventId == AccessDenied);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains("Sinew.Tests.Shop.PlaceOrder", message, StringComparison.Ordinal);
        Assert.Contains("Workload", message, StringComparison.Ordinal);
        Assert.Contains("caller-kind-not-allowed", message, StringComparison.Ordinal);
        Assert.DoesNotContain("workload-secret-name", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("policy-denied")]
    [InlineData("no-policy-evaluator")]
    [InlineData("resource-denied")]
    [InlineData("no-caller-context")]
    public async Task Every_other_reason_is_logged_and_counted_once(string reason)
    {
        using var meters = new Meters();
        await using var harness = Harness.Create(TestCallers.User(), configure: services =>
        {
            services.AddSingleton<IMeterFactory>(meters);
            if (reason == "policy-denied")
            {
                services.AddSingleton<IAccessPolicyEvaluator>(new FakePolicyEvaluator());
            }
        });

        switch (reason)
        {
            case "resource-denied":
                await harness.TrySend(new GetOrderStatus(OwnOrdersOnly.ForbiddenOrder));
                break;
            case "no-caller-context":
                await using (var scope = harness.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope())
                {
                    await Assert.ThrowsAsync<DispatchFailedException>(async () =>
                        await scope.ServiceProvider.GetRequiredService<IDispatcher>().PublishAsync(new RefundIssued(SomeCart), TestContext.Current.CancellationToken));
                }

                break;
            default:
                await harness.TrySend(new PlaceOrder(SomeCart, "Sydney"));
                break;
        }

        Assert.Contains(reason, Assert.Single(harness.Logs.Entries, e => e.EventId == AccessDenied).Message, StringComparison.Ordinal);
        Assert.Equal(reason, Assert.Single(meters.DeniedReasons));
    }

    [Fact]
    public async Task An_allowed_dispatch_logs_and_counts_nothing()
    {
        using var meters = new Meters();
        await using var harness = Harness.Create(configure: s => s.AddSingleton<IMeterFactory>(meters));

        await harness.Send(new GetProduct("SKU-1"));

        Assert.DoesNotContain(harness.Logs.Entries, e => e.EventId == AccessDenied);
        Assert.Empty(meters.DeniedReasons);
    }

    /// <summary>A meter factory of one test, with a listener on the denial counter.</summary>
    private sealed class Meters : IMeterFactory
    {
        private readonly ConcurrentBag<Meter> _meters = [];
        private readonly ConcurrentQueue<string?> _reasons = new();
        private readonly MeterListener _listener = new();

        public Meters()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, this) && instrument.Name == "sinew.access.denied")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, _, tags, _) => _reasons.Enqueue(tags.ToArray().Single(t => t.Key == "sinew.reason").Value as string));
            _listener.Start();
        }

        public string?[] DeniedReasons => [.. _reasons];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version, options.Tags, scope: this);
            _meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            _listener.Dispose();
            foreach (var meter in _meters)
            {
                meter.Dispose();
            }
        }
    }
}
