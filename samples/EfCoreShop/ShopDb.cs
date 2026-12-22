using System;
using System.Data.Common;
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
    // Run it in the deployment step, or at start in development. Safe on every start and from several instances at once.
    public static async Task EnsureAsync(ShopDb db, TimeProvider time, CancellationToken ct)
    {
        await CreateDatabaseAsync(db, ct);

        // The business tables. EF Core takes a lock, so instances that start together apply a migration once.
        await db.Database.MigrateAsync(ct);

        // The Sinew tables, and the record of their schema version. The library takes a lock of its own.
        await EfCoreSchema.EnsureAsync(db, time, ct);
    }

    private static async Task CreateDatabaseAsync(DbContext db, CancellationToken ct)
    {
        // MigrateAsync also creates a missing database, but before it takes its lock. On SQL Server one of two instances then fails.
        var creator = db.GetService<IRelationalDatabaseCreator>();
        for (var attempt = 1; !await creator.ExistsAsync(ct); attempt++)
        {
            try
            {
                await creator.CreateAsync(ct);
            }
            catch (DbException) when (attempt < 10)
            {
                // Usually another instance is creating it. The loop looks again, and the last attempt throws.
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            }
        }
    }
    // #endregion create-schema
}
