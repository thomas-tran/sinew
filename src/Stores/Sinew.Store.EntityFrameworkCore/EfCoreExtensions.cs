using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Sinew.Store.EntityFrameworkCore;

/// <summary>Adds the Sinew tables to an EF Core model.</summary>
public static class SinewModelBuilderExtensions
{
    /// <summary>
    /// Maps the outbox, inbox, quarantine, saga, receipt, recurring schedule and lease tables into the model, so the application's own <see cref="DbContext"/> can save
    /// staged messages in the same <c>SaveChanges</c> as its business changes. Call it from <c>OnModelCreating</c>.
    /// </summary>
    /// <remarks>
    /// The tables are excluded from EF Core migrations: the commit-order machinery (a trigger on PostgreSQL, a sequence on SQL Server)
    /// cannot be written in the model, so <see cref="EfCoreSchema"/> owns the DDL. Create the tables with
    /// <see cref="EfCoreSchema.EnsureAsync"/>, or put <see cref="EfCoreSchema.Script"/> in a migration with <c>migrationBuilder.Sql</c>.
    /// </remarks>
    /// <param name="modelBuilder">The model builder.</param>
    /// <param name="schema">The database schema that holds the tables. A plain identifier.</param>
    /// <returns>The same model builder.</returns>
    public static ModelBuilder AddSinewMessaging(this ModelBuilder modelBuilder, string schema = EfCoreSchema.DefaultSchema)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        StoreDialect.ValidateSchema(schema);

        modelBuilder.Entity<OutboxRow>(e =>
        {
            Table(e, "outbox", schema);
            e.HasKey(x => new { x.Tenant, x.MessageId });
            e.Property(x => x.Sequence).HasColumnName("sequence");
            e.Property(x => x.MessageId).HasColumnName("message_id");
            e.Property(x => x.Tenant).HasColumnName("tenant");
            ExactKey(e.Property(x => x.MessageId));
            ExactKey(e.Property(x => x.Tenant));
            e.Property(x => x.MessageType).HasColumnName("message_type");
            e.Property(x => x.ContractVersion).HasColumnName("contract_version");
            e.Property(x => x.Destination).HasColumnName("destination");
            e.Property(x => x.Topic).HasColumnName("topic");
            e.Property(x => x.OrderingKey).HasColumnName("ordering_key");
            e.Property(x => x.Shard).HasColumnName("shard");
            e.Property(x => x.Envelope).HasColumnName("envelope");
            e.Property(x => x.Payload).HasColumnName("payload");
            e.Property(x => x.PayloadHash).HasColumnName("payload_hash");
            e.Property(x => x.DueAt).HasColumnName("due_at");
            e.Property(x => x.Status).HasColumnName("status");
            e.Property(x => x.ClaimOwner).HasColumnName("claim_owner");
            e.Property(x => x.ClaimFence).HasColumnName("claim_fence");
            e.Property(x => x.ClaimUntil).HasColumnName("claim_until");
            e.Property(x => x.Attempts).HasColumnName("attempts");
            e.Property(x => x.LastError).HasColumnName("last_error");
            e.Property(x => x.SentAt).HasColumnName("sent_at");
            e.Property(x => x.StageOrdinal).HasColumnName("stage_ordinal");
        });

        modelBuilder.Entity<InboxRow>(e =>
        {
            Table(e, "inbox", schema);
            e.HasKey(x => new { x.Tenant, x.Consumer, x.MessageId });
            e.Property(x => x.Tenant).HasColumnName("tenant");
            e.Property(x => x.Consumer).HasColumnName("consumer");
            e.Property(x => x.MessageId).HasColumnName("message_id");
            e.Property(x => x.PayloadHash).HasColumnName("payload_hash");
            e.Property(x => x.HandledAt).HasColumnName("handled_at");
        });

        modelBuilder.Entity<QuarantineRow>(e =>
        {
            Table(e, "quarantine", schema);
            e.HasKey(x => x.QuarantineId);
            e.Property(x => x.QuarantineId).HasColumnName("quarantine_id");
            ExactKey(e.Property(x => x.QuarantineId));
            e.Property(x => x.Tenant).HasColumnName("tenant");
            e.Property(x => x.Consumer).HasColumnName("consumer");
            e.Property(x => x.MessageId).HasColumnName("message_id");
            e.Property(x => x.Reason).HasColumnName("reason");
            e.Property(x => x.Description).HasColumnName("description");
            e.Property(x => x.DeliveryCount).HasColumnName("delivery_count");
            e.Property(x => x.Envelope).HasColumnName("envelope");
            e.Property(x => x.Payload).HasColumnName("payload");
            e.Property(x => x.QuarantinedAt).HasColumnName("quarantined_at");
            e.Property(x => x.Status).HasColumnName("status");
            e.Property(x => x.ResolvedAt).HasColumnName("resolved_at");
            e.Property(x => x.ResolvedBy).HasColumnName("resolved_by");
            e.Property(x => x.ResolutionNote).HasColumnName("resolution_note");
        });

        modelBuilder.Entity<SagaRow>(e =>
        {
            Table(e, "saga", schema);
            e.HasKey(x => new { x.Tenant, x.SagaType, x.CorrelationId });
            e.Property(x => x.Tenant).HasColumnName("tenant");
            e.Property(x => x.SagaType).HasColumnName("saga_type");
            e.Property(x => x.CorrelationId).HasColumnName("correlation_id");
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Version).HasColumnName("version");
            e.Property(x => x.Status).HasColumnName("status");
            e.Property(x => x.StateSchemaVersion).HasColumnName("state_schema_version");
            e.Property(x => x.State).HasColumnName("state");
            e.Property(x => x.RecentMessageIds).HasColumnName("recent_message_ids");
            e.Property(x => x.TimeoutId).HasColumnName("timeout_id");
            e.Property(x => x.TimeoutGeneration).HasColumnName("timeout_generation");
            e.Property(x => x.CompletedAt).HasColumnName("completed_at");
            e.Property(x => x.PurgeAfter).HasColumnName("purge_after");
        });

        modelBuilder.Entity<ReceiptRow>(e =>
        {
            Table(e, "receipt", schema);
            e.HasKey(x => new { x.Tenant, x.Scope, x.Key });
            e.Property(x => x.Tenant).HasColumnName("tenant");
            e.Property(x => x.Scope).HasColumnName("scope");
            e.Property(x => x.Key).HasColumnName("receipt_key");
            e.Property(x => x.RequestHash).HasColumnName("request_hash");
            e.Property(x => x.Result).HasColumnName("result");
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
        });

        modelBuilder.Entity<RecurringRow>(e =>
        {
            Table(e, "recurring", schema);
            e.HasKey(x => x.Name);
            e.Property(x => x.Name).HasColumnName("name");
            e.Property(x => x.Schedule).HasColumnName("schedule");
            e.Property(x => x.NextDue).HasColumnName("next_due");
            e.Property(x => x.LastFiredDue).HasColumnName("last_fired_due");
            e.Property(x => x.Version).HasColumnName("version");
        });

        modelBuilder.Entity<LeaseRow>(e =>
        {
            Table(e, "lease", schema);
            e.HasKey(x => x.Resource);
            e.Property(x => x.Resource).HasColumnName("resource");
            e.Property(x => x.Owner).HasColumnName("owner");
            e.Property(x => x.Fence).HasColumnName("fence");
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
        });

        return modelBuilder;
    }

    // The SQL Server provider compares string keys case-insensitively in the change tracker, because the default SQL Server collation is.
    // The tables use a binary collation, where 'Order-1' and 'order-1' are two messages, so a joined context that stages both would fail
    // with an identity conflict. An ordinal comparer makes the tracker agree with the database.
    private static void ExactKey(PropertyBuilder<string> property)
    {
        var comparer = new ValueComparer<string>((a, b) => string.Equals(a, b, StringComparison.Ordinal), v => StringComparer.Ordinal.GetHashCode(v), v => v);
        property.Metadata.SetValueComparer(comparer);
    }

    private static void Table<T>(EntityTypeBuilder<T> entity, string name, string schema)
        where T : class =>
        entity.ToTable(name, schema, table => table.ExcludeFromMigrations());
}

/// <summary>Configures a <see cref="DbContext"/> to take part in the Sinew outbox.</summary>
public static class SinewDbContextOptionsExtensions
{
    /// <summary>
    /// Lets the context's transactions give staged outbox rows their sequence numbers just before COMMIT. SQL Server needs it,
    /// because it has no deferred trigger (ADR M4); on PostgreSQL a trigger does the work and this call changes nothing. Call it
    /// for every provider so a service can change database without changing this line.
    /// </summary>
    /// <param name="builder">The options builder, for example the result of <c>UseSqlServer(...)</c>.</param>
    /// <returns>The same builder.</returns>
    public static DbContextOptionsBuilder UseSinewMessaging(this DbContextOptionsBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddInterceptors(CommitOrderInterceptor.Instance);
    }

    /// <inheritdoc cref="UseSinewMessaging(DbContextOptionsBuilder)"/>
    /// <typeparam name="TContext">The context type.</typeparam>
    /// <param name="builder">The options builder.</param>
    /// <returns>The same builder.</returns>
    public static DbContextOptionsBuilder<TContext> UseSinewMessaging<TContext>(this DbContextOptionsBuilder<TContext> builder)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);
        ((DbContextOptionsBuilder)builder).UseSinewMessaging();
        return builder;
    }
}
