using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace EfCoreShop;

/// <summary>
/// The business tables. Written by hand, without a designer file and a model snapshot, so that one migration serves both
/// providers of the sample. In your project, <c>dotnet ef migrations add</c> generates it.
/// </summary>
[DbContext(typeof(ShopDb))]
[Migration("20261223000000_CreateShopTables")]
public sealed class CreateShopTables : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(ShopDb.Schema);
        migrationBuilder.CreateTable(
            "orders",
            table => new { Id = table.Column<Guid>(), Sku = table.Column<string>(), Quantity = table.Column<int>() },
            ShopDb.Schema,
            table => table.PrimaryKey("PK_orders", order => order.Id));
        migrationBuilder.CreateTable(
            "reservations",
            table => new { OrderId = table.Column<Guid>(), Sku = table.Column<string>(), Quantity = table.Column<int>() },
            ShopDb.Schema,
            table => table.PrimaryKey("PK_reservations", reservation => reservation.OrderId));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("reservations", ShopDb.Schema);
        migrationBuilder.DropTable("orders", ShopDb.Schema);
    }
}
