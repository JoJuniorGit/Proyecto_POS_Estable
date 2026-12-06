using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Inventory.Module.Migrations
{
    /// <inheritdoc />
    public partial class AddStockMovementSalesReturnIdPhase2 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "SalesReturnId",
                table: "StockMovements_Archive",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SalesReturnId",
                table: "StockMovements",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_Archive_SalesReturnId",
                table: "StockMovements_Archive",
                column: "SalesReturnId");

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_SalesReturnId",
                table: "StockMovements",
                column: "SalesReturnId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StockMovements_Archive_SalesReturnId",
                table: "StockMovements_Archive");

            migrationBuilder.DropIndex(
                name: "IX_StockMovements_SalesReturnId",
                table: "StockMovements");

            migrationBuilder.DropColumn(
                name: "SalesReturnId",
                table: "StockMovements_Archive");

            migrationBuilder.DropColumn(
                name: "SalesReturnId",
                table: "StockMovements");
        }
    }
}
