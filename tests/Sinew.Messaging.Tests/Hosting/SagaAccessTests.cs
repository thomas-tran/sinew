using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Messaging.Tests.Hosting;

[Access(Callers = CallerKinds.User)]
[Message("sagas.people-only", Version = 1)]
public sealed record PeopleOnlyStart(string Id);

[Access(Policy = "Sagas.Audit")]
[Message("sagas.policy-guarded", Version = 1)]
public sealed record PolicyGuardedStart(string Id);

[JsonSerializable(typeof(PeopleOnlyStart))]
[JsonSerializable(typeof(PolicyGuardedStart))]
[JsonSerializable(typeof(ParcelState))]
internal sealed partial class SagaAccessJsonContext : JsonSerializerContext
{
}

public sealed class GuardedSaga(SagaJournal journal) : Saga<ParcelState>
{
    public static SagaDefinition<GuardedSaga, ParcelState> Definition(SagaJournal journal) =>
        new SagaDefinition<GuardedSaga, ParcelState>("guarded", () => new GuardedSaga(journal), SagaAccessJsonContext.Default.ParcelState)
            .StartedBy<PeopleOnlyStart>(static m => m.Id, static (saga, _) => saga.Record("people-only"))
            .StartedBy<PolicyGuardedStart>(static m => m.Id, static (saga, _) => saga.Record("policy-guarded"));

    private void Record(string entry) => journal.Add(entry);
}

/// <summary>A saga subscription applies the contract's <c>[Access]</c> like the other kinds of subscription do.</summary>
public class SagaAccessTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public Task A_contract_that_does_not_allow_workload_callers_never_reaches_the_saga() =>
        AssertJournalAsync(new PeopleOnlyStart("1"), policies: null, expected: []);

    [Fact]
    public Task A_contract_with_a_policy_is_denied_when_no_evaluator_is_registered() =>
        AssertJournalAsync(new PolicyGuardedStart("1"), policies: null, expected: []);

    [Fact]
    public Task A_message_the_policy_denies_never_reaches_the_saga() =>
        AssertJournalAsync(new PolicyGuardedStart("1"), new OnePolicy(allow: false), expected: []);

    [Fact]
    public async Task A_message_the_policy_allows_reaches_the_saga_with_the_consumer_as_the_caller()
    {
        var policies = new OnePolicy(allow: true);

        await AssertJournalAsync(new PolicyGuardedStart("1"), policies, expected: ["policy-guarded"]);

        Assert.Equal(("Sagas.Audit", CallerKind.Workload, "consumer:guarded-sagas"), policies.Asked);
    }

    private static async Task AssertJournalAsync<T>(T message, OnePolicy? policies, string[] expected)
        where T : notnull
    {
        await using var shared = new SharedInfrastructure();
        var journal = new SagaJournal();
        await using var app = HostedApp.Create(
            shared,
            messaging =>
            {
                messaging.AddContract(SagaAccessJsonContext.Default.PeopleOnlyStart, destination: "guarded");
                messaging.AddContract(SagaAccessJsonContext.Default.PolicyGuardedStart, destination: "guarded");
                messaging.SubscribeSagas("guarded", "guarded-sagas", sagas => sagas.Add(GuardedSaga.Definition(journal)), o => o.MaxDeliveryAttempts = 1);
            },
            services: services =>
            {
                if (policies is not null)
                {
                    services.AddSingleton<IAccessPolicyEvaluator>(policies);
                }
            },
            subscribe: false);
        await app.StartAsync(Ct);
        await using (var transaction = await app.Store.BeginTransactionAsync(Ct))
        {
            await app.Services.GetRequiredService<MessageStager>().StageAsync(transaction, message, null, Ct);
            await transaction.CommitAsync(Ct);
        }

        await shared.WithClockAsync(() => journal.Entries.Length > 0 || shared.Broker.Rejected.Count == 1);
        await app.StopAsync(Ct);

        Assert.Equal(expected, journal.Entries);
    }

    private sealed class OnePolicy(bool allow) : IAccessPolicyEvaluator
    {
        public (string Policy, CallerKind Kind, string? Service) Asked { get; private set; }

        public ValueTask<AccessDecision> EvaluateAsync(string policy, ICallerContext caller, CancellationToken ct)
        {
            Asked = (policy, caller.Kind, caller.ServiceId);
            return new(allow ? AccessDecision.Allow : AccessDecision.Deny("test"));
        }
    }
}
