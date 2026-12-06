using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Inventory.Module.Migrations
{
    /// <inheritdoc />
    public partial class AddLote12ExchangeRateManualAndArchiveUnique : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StockMovements_Archive_OriginalMovementId",
                table: "StockMovements_Archive");

            migrationBuilder.AddColumn<bool>(
                name: "IsManualOverride",
                table: "ExchangeRateHistory",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // Lote 12 (S9): deduplicar archivos previos antes de crear el índice único.
            if (string.Equals(migrationBuilder.ActiveProvider, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.OrdinalIgnoreCase))
            {
                migrationBuilder.Sql(
                    "DELETE FROM \"StockMovements_Archive\" a USING \"StockMovements_Archive\" b " +
                    "WHERE a.\"OriginalMovementId\" = b.\"OriginalMovementId\" AND a.\"Id\" > b.\"Id\";");
            }

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_Archive_OriginalMovementId",
                table: "StockMovements_Archive",
                column: "OriginalMovementId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StockMovements_Archive_OriginalMovementId",
                table: "StockMovements_Archive");

            migrationBuilder.DropColumn(
                name: "IsManualOverride",
                table: "ExchangeRateHistory");

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_Archive_OriginalMovementId",
                table: "StockMovements_Archive",
                column: "OriginalMovementId");
        }
    }
}
