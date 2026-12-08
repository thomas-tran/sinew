using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AspireShop.Common;
using Npgsql;
using NpgsqlTypes;
using Sinew.Messaging;
using Sinew.Store.PostgreSql;

namespace AspireShop.Notifications;

// #region notification-writer
// One call, and one INSERT, for the whole batch. The batch transaction holds the inbox record of every message and this write, so
// they commit together. If the statement fails the batch rolls back and each message is run again alone (IsolateFailures), so one bad
// row does not hold back the others.
public sealed class NotificationWriter : IBatchHandler<NotificationRequested>
{
    public async ValueTask HandleAsync(MessageBatch<NotificationRequested> batch, CancellationToken ct)
    {
        var transaction = (PostgreSqlStoreTransaction)batch.Transaction;
        await using var insert = new NpgsqlCommand(
            $"INSERT INTO {NotificationDatabase.Schema}.notifications (order_id, kind) SELECT * FROM unnest(@orders, @kinds)",
            transaction.Connection,
            transaction.Transaction);
        insert.Parameters.Add(new NpgsqlParameter("orders", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = batch.Select(item => item.Message.OrderId).ToArray() });
        insert.Parameters.Add(new NpgsqlParameter("kinds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(item => item.Message.Kind).ToArray() });
        await insert.ExecuteNonQueryAsync(ct);
    }
}
// #endregion notification-writer

public static class NotificationDatabase
{
    public const string Schema = "notifications";

    public const string CreateTables = $"""
        CREATE TABLE IF NOT EXISTS {Schema}.notifications (
            id bigserial PRIMARY KEY,
            order_id uuid NOT NULL,
            kind text NOT NULL,
            written_at timestamptz NOT NULL DEFAULT now());
        CREATE INDEX IF NOT EXISTS notifications_order_id ON {Schema}.notifications (order_id);
        """;
}
