using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.Messaging;
using Sinew.Store.EntityFrameworkCore;
using Sinew.Transport.InMemory;

namespace EfCoreShop;

public static class ShopServices
{
    // #region register-shop
    public static IServiceCollection AddShop(this IServiceCollection services, Func<DbContextOptionsBuilder, DbContextOptionsBuilder> useDatabase)
    {
        services.AddSingleton<InventoryProgress>();

        // UseSinewMessaging lets the context's transactions number staged messages just before COMMIT (SQL Server needs it; PostgreSQL ignores it).
        services.AddDbContext<ShopDb>(options => useDatabase(options).UseSinewMessaging());

        // AddEfCoreShopModule() is generated from the handlers in this project.
        services.AddSinew().AddEfCoreShopModule();

        services.AddSinewMessaging(messaging =>
        {
            messaging.ServiceName = "shop";
            messaging.UseEntityFrameworkCore<ShopDb>();
            messaging.UseInMemoryTransport();
            messaging.AddContract(ShopJson.Default.OrderPlaced, destination: "orders", orderingKey: order => order.OrderId.ToString());
        });
        return services;
    }
    // #endregion register-shop
}
