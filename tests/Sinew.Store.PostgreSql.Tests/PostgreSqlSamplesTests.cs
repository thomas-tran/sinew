using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

[Trait("Category", "Integration")]
public sealed class PostgreSqlSamplesTests(PostgresFixture postgres)
{
    [Fact]
    public async Task The_documented_open_and_join_samples_stage_a_row_that_a_relay_can_claim()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
        var (dataSource, store) = await PostgreSqlSamples.OpenStoreAsync(postgres.ConnectionString, time, ct);
        await using (dataSource)
        {
            var contracts = new ContractRegistryBuilder().Add("test.ping", 1, PingJson.Default.Ping, destination: "pings").Build();
            var stager = new MessageStager(new MessageSerializer(contracts, time));

            await PostgreSqlSamples.PlaceOrderAsync(dataSource, store, stager, new Ping("hello"), ct);

            var claimed = await store.ClaimOutboxAsync(new OutboxClaim(0, "relay", 1, 10, TimeSpan.FromMinutes(1)), ct);
            Assert.Single(claimed);
        }
    }
}
