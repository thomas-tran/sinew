using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Sinew.Store.EntityFrameworkCore.Tests;

public sealed class Order
{
    public Guid Id { get; set; }

    public string Sku { get; set; } = string.Empty;

    public int Quantity { get; set; }
}

public sealed record TestSchema(string Name);

/// <summary>The application's context in the tests: one business table, and the Sinew tables in a schema of the test's own.</summary>
public sealed class TestDb(DbContextOptions<TestDb> options, TestSchema schema) : DbContext(options)
{
    public string Schema { get; } = schema.Name;

    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.AddSinewMessaging(Schema);
        modelBuilder.Entity<Order>(order =>
        {
            order.ToTable("orders", Schema);
            order.HasKey(o => o.Id);
            order.Property(o => o.Id).ValueGeneratedNever();
        });
    }
}

// The model depends on the schema, which differs per test, so EF Core must not share one cached model between tests.
internal sealed class SchemaModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime) => (context.GetType(), ((TestDb)context).Schema, designTime);
}

/// <summary>A schema, a store and a service provider for one test, on one of the databases.</summary>
public sealed class TestEnvironment : IAsyncDisposable
{
    private TestEnvironment(ServiceProvider services, EfCoreMessageStore<TestDb> store, string schema)
    {
        Services = services;
        Store = store;
        Schema = schema;
    }

    public ServiceProvider Services { get; }

    public EfCoreMessageStore<TestDb> Store { get; }

    public string Schema { get; }

    /// <summary>Creates the schema and tables in a schema no other test uses.</summary>
    public static async Task<TestEnvironment> CreateAsync(ITestDatabase database, TimeProvider time, Action<IServiceCollection>? configure = null)
    {
        if (database.Unavailable is { } reason)
        {
            Assert.Skip(reason);
        }

        var schema = "t_" + Guid.NewGuid().ToString("N")[..16];
        var services = new ServiceCollection();
        services.AddSingleton(time);
        services.AddSingleton(new TestSchema(schema));
        services.AddDbContext<TestDb>(options => database.Use(options)
            .UseSinewMessaging()
            .ReplaceService<IModelCacheKeyFactory, SchemaModelCacheKeyFactory>());
        services.AddSingleton(sp => new EfCoreMessageStore<TestDb>(sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<TimeProvider>()));
        configure?.Invoke(services);

        var provider = services.BuildServiceProvider(validateScopes: true);
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDb>();
            await EfCoreSchema.EnsureAsync(db, time);
            db.GetService<IRelationalDatabaseCreator>().CreateTables();
        }

        return new TestEnvironment(provider, provider.GetRequiredService<EfCoreMessageStore<TestDb>>(), schema);
    }

    public static Task<TestEnvironment> CreateAsync(ITestDatabase database) => CreateAsync(database, new FakeTimeProvider(DateTimeOffset.UtcNow));

    public async ValueTask DisposeAsync() => await Services.DisposeAsync();

    public static CancellationToken Ct => TestContext.Current.CancellationToken;
}
