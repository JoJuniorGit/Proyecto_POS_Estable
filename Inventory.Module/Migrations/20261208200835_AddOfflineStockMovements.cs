using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Inventory.Module.Migrations
{
    /// <inheritdoc />
    public partial class AddOfflineStockMovements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "SaleSyncId",
                table: "StockMovements",
                type: "uuid",
                nullable: true);

            // Handoff 03: misma estrategia de backfill del handoff 01. La columna se agrega
            // nullable, cada fila histórica recibe un UUID único y luego se vuelve NOT NULL;
            // sembrar Guid.Empty en todas las filas rompería el índice único del SyncId.
            migrationBuilder.AddColumn<Guid>(
                name: "SyncId",
                table: "StockMovements",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql(
                "UPDATE \"StockMovements\" SET \"SyncId\" = gen_random_uuid() WHERE \"SyncId\" IS NULL;");

            migrationBuilder.AlterColumn<Guid>(
                name: "SyncId",
                table: "StockMovements",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_SaleSyncId",
                table: "StockMovements",
                column: "SaleSyncId");

            migrationBuilder.CreateIndex(
                name: "IX_StockMovements_SyncId",
                table: "StockMovements",
                column: "SyncId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StockMovements_SaleSyncId",
                table: "StockMovements");

            migrationBuilder.DropIndex(
                name: "IX_StockMovements_SyncId",
                table: "StockMovements");

            migrationBuilder.DropColumn(
                name: "SaleSyncId",
                table: "StockMovements");

            migrationBuilder.DropColumn(
                name: "SyncId",
                table: "StockMovements");
        }
    }
}
