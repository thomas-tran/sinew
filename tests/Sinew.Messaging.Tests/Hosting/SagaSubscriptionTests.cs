using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Messaging.Tests.Hosting;

[Message("parcels.parcel-sent", Version = 1)]
public sealed record ParcelSent(string ParcelId);

[Message("parcels.parcel-arrived", Version = 1)]
public sealed record ParcelArrived(string ParcelId);

[Message("parcels.invoice-raised", Version = 1)]
public sealed record InvoiceRaised(string InvoiceId);

public sealed class ParcelState : SagaState
{
    public string? Stage { get; set; }
}

[JsonSerializable(typeof(ParcelSent))]
[JsonSerializable(typeof(ParcelArrived))]
[JsonSerializable(typeof(InvoiceRaised))]
[JsonSerializable(typeof(ParcelState))]
internal sealed partial class ParcelJsonContext : JsonSerializerContext
{
}

/// <summary>What the sagas of one test did, in order.</summary>
public sealed class SagaJournal
{
    private readonly ConcurrentQueue<string> _entries = new();

    public string[] Entries => _entries.ToArray();

    public void Add(string entry) => _entries.Enqueue(entry);
}

public sealed class ParcelSaga(SagaJournal journal) : Saga<ParcelState>
{
    public static SagaDefinition<ParcelSaga, ParcelState> Definition(SagaJournal journal, TimeSpan? timeout = null) =>
        new SagaDefinition<ParcelSaga, ParcelState>("parcel", () => new ParcelSaga(journal), ParcelJsonContext.Default.ParcelState) { Timeout = timeout }
            .StartedBy<ParcelSent>(static m => m.ParcelId, static (saga, m) => saga.Record("sent"))
            .Handles<ParcelArrived>(static m => m.ParcelId, static (saga, m) => saga.Record("arrived"))
            .OnTimeout(static saga => saga.Record("late"));

    private void Record(string stage)
    {
        journal.Add($"parcel {State.Stage ?? "new"}->{stage}");
        State.Stage = stage;
    }
}

public sealed class InvoiceSaga(SagaJournal journal) : Saga<ParcelState>
{
    public static SagaDefinition<InvoiceSaga, ParcelState> Definition(SagaJournal journal, TimeSpan timeout) =>
        new SagaDefinition<InvoiceSaga, ParcelState>("invoice", () => new InvoiceSaga(journal), ParcelJsonContext.Default.ParcelState) { Timeout = timeout }
            .StartedBy<InvoiceRaised>(static m => m.InvoiceId, static (saga, m) => saga.Record("raised"))
            .OnTimeout(static saga => saga.Record("overdue"));

    private void Record(string stage) => journal.Add("invoice " + stage);
}

/// <summary>Sagas as subscriptions of the consumer host: started, supervised and stopped like any other subscription.</summary>
public class SagaSubscriptionTests
{
    private static readonly TimeSpan OneHour = TimeSpan.FromHours(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HostedApp App(
        SharedInfrastructure shared,
        Action<SagaSubscriptionBuilder> sagas,
        Action<SubscriptionOptions>? options = null,
        string? timeouts = "parcels",
        Action<IServiceCollection>? services = null) =>
        HostedApp.Create(
            shared,
            messaging =>
            {
                messaging.AddContract(ParcelJsonContext.Default.ParcelSent, destination: "parcels");
                messaging.AddContract(ParcelJsonContext.Default.ParcelArrived, destination: "parcels");
                messaging.AddContract(ParcelJsonContext.Default.InvoiceRaised, destination: "parcels");
                if (timeouts is not null)
                {
                    messaging.AddSagaTimeouts(timeouts);
                }

                messaging.SubscribeSagas("parcels", "parcel-sagas", sagas, options);
            },
            services: services,
            subscribe: false);

    private static async Task StageAsync<T>(HostedApp app, T message)
        where T : notnull
    {
        await using var transaction = await app.Store.BeginTransactionAsync(Ct);
        await app.Services.GetRequiredService<MessageStager>().StageAsync(transaction, message, null, Ct);
        await transaction.CommitAsync(Ct);
    }

    [Fact]
    public async Task Messages_of_the_destination_drive_the_saga_and_its_state_is_kept_between_them()
    {
        await using var shared = new SharedInfrastructure();
        var journal = new SagaJournal();
        await using var app = App(shared, sagas => sagas.Add(ParcelSaga.Definition(journal)));
        await app.StartAsync(Ct);

        await StageAsync(app, new ParcelSent("p-1"));
        await shared.WithClockAsync(() => journal.Entries.Length == 1);
        await StageAsync(app, new ParcelArrived("p-1"));
        await shared.WithClockAsync(() => journal.Entries.Length == 2);
        await app.StopAsync(Ct);

        Assert.Equal(["parcel new->sent", "parcel sent->arrived"], journal.Entries);
    }

    [Fact]
    public async Task Sagas_that_share_a_subscription_each_get_their_own_timeout()
    {
        await using var shared = new SharedInfrastructure();
        var journal = new SagaJournal();
        await using var app = App(shared, sagas => sagas
            .Add(ParcelSaga.Definition(journal, OneHour))
            .Add(InvoiceSaga.Definition(journal, OneHour)));
        await app.StartAsync(Ct);

        await StageAsync(app, new ParcelSent("p-1"));
        await StageAsync(app, new InvoiceRaised("i-1"));
        await shared.WithClockAsync(() => journal.Entries.Length == 2);
        shared.Time.Advance(OneHour);
        await shared.WithClockAsync(() => journal.Entries.Length == 4);
        await app.StopAsync(Ct);

        Assert.Equal(["invoice overdue", "parcel sent->late"], journal.Entries.Skip(2).Order(StringComparer.Ordinal));
        Assert.Empty(shared.Broker.Rejected);
    }

    [Fact]
    public async Task A_definition_can_be_built_from_the_services_of_the_host()
    {
        await using var shared = new SharedInfrastructure();
        var journal = new SagaJournal();
        await using var app = App(
            shared,
            sagas => sagas.Add(static services => ParcelSaga.Definition(services.GetRequiredService<SagaJournal>())),
            services: s => s.AddSingleton(journal));
        await app.StartAsync(Ct);

        await StageAsync(app, new ParcelSent("p-1"));
        await shared.WithClockAsync(() => journal.Entries.Length == 1);
        await app.StopAsync(Ct);

        Assert.Equal(["parcel new->sent"], journal.Entries);
    }

    [Fact]
    public async Task The_receiver_of_a_saga_subscription_is_supervised_and_reported()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = App(shared, sagas => sagas.Add(ParcelSaga.Definition(new SagaJournal())));

        await app.StartAsync(Ct);
        var status = Assert.Single(app.Services.GetRequiredService<ReceiverMonitor>().Snapshot());
        await app.StopAsync(Ct);

        Assert.Equal("parcel-sagas", status.Consumer);
        Assert.Equal(ReceiverState.Running, status.State);
    }

    [Fact]
    public async Task A_quarantined_saga_message_is_replayed_into_the_saga()
    {
        await using var shared = new SharedInfrastructure();
        var journal = new SagaJournal();
        await using var app = App(
            shared,
            sagas => sagas.Configure(o => o.NotFoundRetryWindow = TimeSpan.Zero).Add(ParcelSaga.Definition(journal)),
            o => o.QuarantineRejected = true);
        await app.StartAsync(Ct);
        await StageAsync(app, new ParcelArrived("p-1"));
        await shared.WithClockAsync(() => shared.Broker.Rejected.Count == 1);
        await StageAsync(app, new ParcelSent("p-1"));
        await shared.WithClockAsync(() => shared.Broker.Settlements.Any(s => s.Kind == SettlementKind.Complete));

        var quarantine = app.Services.GetRequiredService<QuarantineService>();
        var parked = Assert.Single(await quarantine.ListAsync(ct: Ct));
        await quarantine.ReplayAsync(parked.Entry.QuarantineId, "tester", Ct);
        await app.StopAsync(Ct);

        Assert.Equal(["parcel new->sent", "parcel sent->arrived"], journal.Entries);
    }

    [Fact]
    public async Task A_saga_timeout_sent_to_another_destination_fails_the_host_start()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = App(shared, sagas => sagas.Add(ParcelSaga.Definition(new SagaJournal(), OneHour)), timeouts: "shipping");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => app.StartAsync(Ct));

        Assert.Contains("parcel-sagas", failure.Message);
        Assert.Contains("'shipping'", failure.Message);
        Assert.Contains("'parcels'", failure.Message);
    }

    [Fact]
    public async Task A_saga_without_a_timeout_does_not_care_where_timeouts_go()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = App(shared, sagas => sagas.Add(ParcelSaga.Definition(new SagaJournal())), timeouts: "shipping");

        await app.StartAsync(Ct);
        await app.StopAsync(Ct);
    }

    [Fact]
    public async Task A_saga_subscription_without_a_message_store_is_refused()
    {
        await using var shared = new SharedInfrastructure();

        var failure = Assert.Throws<InvalidOperationException>(() =>
            App(shared, sagas => sagas.Add(ParcelSaga.Definition(new SagaJournal())), o => o.UseMessageStore = false));

        Assert.Contains("parcel-sagas", failure.Message);
        Assert.Contains("UseMessageStore", failure.Message);
    }

    [Fact]
    public async Task A_saga_subscription_with_no_saga_is_refused()
    {
        await using var shared = new SharedInfrastructure();

        var failure = Assert.Throws<InvalidOperationException>(() => App(shared, static _ => { }));

        Assert.Contains("parcel-sagas", failure.Message);
    }

    [Fact]
    public async Task Saga_options_out_of_range_are_refused_when_messaging_is_added()
    {
        await using var shared = new SharedInfrastructure();

        Assert.Throws<ArgumentOutOfRangeException>(() => App(
            shared,
            sagas => sagas.Configure(o => o.RecentMessageIds = 0).Add(ParcelSaga.Definition(new SagaJournal()))));
    }
}
