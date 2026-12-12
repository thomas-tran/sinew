using System;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>Arguments the store refuses before it reaches the database, so no server is needed: the data source points at a closed port.</summary>
public sealed class PostgreSqlStoreArgumentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task PurgeSagas_rejects_a_batch_size_below_one(int maxRecords)
    {
        await using var dataSource = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Timeout=1;Command Timeout=1");
        var store = new PostgreSqlMessageStore(dataSource, TimeProvider.System);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await store.PurgeSagasAsync(maxRecords, Ct));
    }
}
