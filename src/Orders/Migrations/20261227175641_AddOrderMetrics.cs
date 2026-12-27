using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderSaga.Orders.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderMetrics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "status_changed_at",
                table: "orders",
                type: "timestamp with time zone",
                nullable: true);

            // Os pedidos que já existem: a data da última mudança está na linha do tempo.
            migrationBuilder.Sql("""
                UPDATE orders SET status_changed_at = COALESCE(
                    (SELECT max(occurred_at) FROM order_timeline WHERE order_timeline.order_id = orders.id), created_at);
                """);

            migrationBuilder.AlterColumn<DateTimeOffset>(
                name: "status_changed_at",
                table: "orders",
                type: "timestamp with time zone",
                nullable: false,
                oldClrType: typeof(DateTimeOffset),
                oldType: "timestamp with time zone",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_orders_status_status_changed_at",
                table: "orders",
                columns: new[] { "status", "status_changed_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_orders_status_status_changed_at",
                table: "orders");

            migrationBuilder.DropColumn(
                name: "status_changed_at",
                table: "orders");
        }
    }
}
