using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderSaga.Orders.Migrations
{
    /// <inheritdoc />
    public partial class AddCompensation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "last_reminder",
                table: "order_sagas",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "payment_cancellation_pending",
                table: "order_sagas",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "stock_release_pending",
                table: "order_sagas",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "last_reminder",
                table: "order_sagas");

            migrationBuilder.DropColumn(
                name: "payment_cancellation_pending",
                table: "order_sagas");

            migrationBuilder.DropColumn(
                name: "stock_release_pending",
                table: "order_sagas");
        }
    }
}
