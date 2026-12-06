using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Sinew.Store.EntityFrameworkCore;

namespace EfCoreShop;

public sealed class Order
{
    public Guid Id { get; set; }

    public string Sku { get; set; } = string.Empty;

    public int Quantity { get; set; }
}

public sealed class Reservation
{
    public Guid OrderId { get; set; }

    public string Sku { get; set; } = string.Empty;

    public int Quantity { get; set; }
}

// #region shop-db
// The application's own context. AddSinewMessaging maps the Sinew tables next to the business tables, in the same schema here.
public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
{
    public const string Schema = "shop";

    public DbSet<Order> Orders => Set<Order>();

    public DbSet<Reservation> Reservations => Set<Reservation>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.AddSinewMessaging(Schema);
        modelBuilder.Entity<Order>(e => { e.ToTable("orders", Schema); e.HasKey(o => o.Id); e.Property(o => o.Id).ValueGeneratedNever(); });
        modelBuilder.Entity<Reservation>(e => { e.ToTable("reservations", Schema); e.HasKey(r => r.OrderId); e.Property(r => r.OrderId).ValueGeneratedNever(); });
    }
}
// #endregion shop-db

public static class ShopDatabase
{
    // #region create-schema
    public static async Task EnsureAsync(ShopDb db, TimeProvider time, CancellationToken ct)
    {
        // Creates the Sinew tables and records the schema version. Safe on every start and from several instances at once.
        await EfCoreSchema.EnsureAsync(db, time, ct);

        // The business tables are the application's own; a real service creates them with its EF Core migrations.
        await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(ct);
    }
    // #endregion create-schema
}
