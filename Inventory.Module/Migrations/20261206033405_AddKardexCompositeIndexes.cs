using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Inventory.Module.Migrations
{
    /// <inheritdoc />
    public partial class AddKardexCompositeIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_Archive_ProductId_MovementDate",
                table: "StockMovements_Archive",
                columns: new[] { "ProductId", "MovementDate" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_ProductId_MovementDate",
                table: "StockMovements",
                columns: new[] { "ProductId", "MovementDate" },
                descending: new[] { false, true });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StockMovements_Archive_ProductId_MovementDate",
                table: "StockMovements_Archive");

            migrationBuilder.DropIndex(
                name: "IX_StockMovements_ProductId_MovementDate",
                table: "StockMovements");
        }
    }
}
