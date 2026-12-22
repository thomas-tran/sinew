using System;
using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging.Tests.Hosting;

namespace Sinew.Messaging.Tests.Batching;

[Access(Callers = CallerKinds.User)]
[Message("batching.people-only", Version = 1)]
public sealed record PeopleOnly(Guid Id) : IIntegrationEvent;

[Access(Policy = "Batching.Audit")]
[Message("batching.policy-guarded", Version = 1)]
public sealed record PolicyGuarded(Guid Id) : IIntegrationEvent;

[JsonSerializable(typeof(PeopleOnly))]
[JsonSerializable(typeof(PolicyGuarded))]
internal sealed partial class BatchAccessJsonContext : JsonSerializerContext
{
}

/// <summary>A batch subscription applies the contract's <c>[Access]</c> like a single delivery does, although no event route exists for a batch-only contract.</summary>
public class BatchAccessTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_batch_of_a_contract_that_does_not_allow_workload_callers_never_reaches_the_handler()
    {
        await using var shared = new SharedInfrastructure();
        var handler = new CountingHandler<PeopleOnly>();
        await using var app = App(shared, handler);
        await app.StartAsync(Ct);

        await StageAsync(app, new PeopleOnly(Guid.NewGuid()));
        await shared.WithClockAsync(() => shared.Broker.Rejected.Count == 1 || handler.Messages > 0);
        await app.StopAsync(Ct);

        Assert.Equal(0, handler.Messages);
    }

    [Fact]
    public async Task A_batch_of_a_contract_with_a_policy_is_denied_when_no_evaluator_is_registered()
    {
        await using var shared = new SharedInfrastructure();
        var handler = new CountingHandler<PolicyGuarded>();
        await using var app = App(shared, handler);
        await app.StartAsync(Ct);

        await StageAsync(app, new PolicyGuarded(Guid.NewGuid()));
        await shared.WithClockAsync(() => shared.Broker.Rejected.Count == 1 || handler.Messages > 0);
        await app.StopAsync(Ct);

        Assert.Equal(0, handler.Messages);
    }

    [Fact]
    public async Task A_batch_the_policy_denies_never_reaches_the_handler()
    {
        await using var shared = new SharedInfrastructure();
        var handler = new CountingHandler<PolicyGuarded>();
        await using var app = App(shared, handler, new RecordingPolicies(allow: false));
        await app.StartAsync(Ct);

        await StageAsync(app, new PolicyGuarded(Guid.NewGuid()));
        await shared.WithClockAsync(() => shared.Broker.Rejected.Count == 1 || handler.Messages > 0);
        await app.StopAsync(Ct);

        Assert.Equal(0, handler.Messages);
    }

    [Fact]
    public async Task The_policy_is_asked_once_for_a_whole_batch_with_the_consumer_as_the_caller()
    {
        await using var shared = new SharedInfrastructure();
        var handler = new CountingHandler<PolicyGuarded>();
        var policies = new RecordingPolicies(allow: true);
        await using var app = App(shared, handler, policies, maxSize: 2);
        await app.StartAsync(Ct);

        await StageAsync(app, new PolicyGuarded(Guid.NewGuid()));
        await StageAsync(app, new PolicyGuarded(Guid.NewGuid()));
        await shared.WithClockAsync(() => handler.Messages == 2);
        await app.StopAsync(Ct);

        Assert.Equal([("Batching.Audit", CallerKind.Workload, "consumer:guarded-batch")], policies.Asked);
    }

    private static HostedApp App<T>(SharedInfrastructure shared, CountingHandler<T> handler, IAccessPolicyEvaluator? policies = null, int maxSize = 1)
        where T : class, IIntegrationEvent =>
        HostedApp.Create(
            shared,
            messaging =>
            {
                messaging.AddContract(BatchAccessJsonContext.Default.PeopleOnly, destination: "guarded");
                messaging.AddContract(BatchAccessJsonContext.Default.PolicyGuarded, destination: "guarded");
                messaging.SubscribeBatch<T>(
                    "guarded",
                    "guarded-batch",
                    b =>
                    {
                        b.MaxSize = maxSize;
                        b.MaxWait = TimeSpan.FromHours(1);
                    },
                    o => o.MaxDeliveryAttempts = 1);
            },
            services: services =>
            {
                services.AddSingleton<IBatchHandler<T>>(handler);
                if (policies is not null)
                {
                    services.AddSingleton(policies);
                }
            },
            subscribe: false);

    private static async Task StageAsync<T>(HostedApp app, T message)
        where T : class, IIntegrationEvent
    {
        await using var transaction = await app.Store.BeginTransactionAsync(Ct);
        await app.Services.GetRequiredService<MessageStager>().StageAsync(transaction, message, null, Ct);
        await transaction.CommitAsync(Ct);
    }

    private sealed class CountingHandler<T> : IBatchHandler<T>
        where T : notnull
    {
        private int _messages;

        public int Messages => Volatile.Read(ref _messages);

        public ValueTask HandleAsync(MessageBatch<T> batch, CancellationToken ct)
        {
            Interlocked.Add(ref _messages, batch.Count);
            return default;
        }
    }

    private sealed class RecordingPolicies(bool allow) : IAccessPolicyEvaluator
    {
        public ConcurrentQueue<(string Policy, CallerKind Kind, string? Service)> Asked { get; } = new();

        public ValueTask<AccessDecision> EvaluateAsync(string policy, ICallerContext caller, CancellationToken ct)
        {
            Asked.Enqueue((policy, caller.Kind, caller.ServiceId));
            return new(allow ? AccessDecision.Allow : AccessDecision.Deny("test"));
        }
    }
}
