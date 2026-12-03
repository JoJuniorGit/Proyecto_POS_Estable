using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Sales.Module.Data;

#nullable disable

namespace Sales.Module.Migrations
{
    /// <summary>
    /// Handoff 01: identidad global SyncId para las entidades sincronizables de este contexto.
    /// Backfill con gen_random_uuid() y unicidad por índice; las filas nuevas usan
    /// Guid.CreateVersion7(). No se tocan las PK int ni las FKs existentes.
    /// </summary>
    [DbContext(typeof(SalesDbContext))]
    [Migration("20261203183100_AddSyncIds")]
    public partial class AddSyncIds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            AddSyncIdColumn(migrationBuilder, "Sales", "IX_Sales_SyncId");
            AddSyncIdColumn(migrationBuilder, "Customers", "IX_Customers_SyncId");
            AddSyncIdColumn(migrationBuilder, "DailyClosures", "IX_DailyClosures_SyncId");
        }

        private static void AddSyncIdColumn(MigrationBuilder migrationBuilder, string table, string indexName)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "SyncId",
                table: table,
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql($"UPDATE \"{table}\" SET \"SyncId\" = gen_random_uuid() WHERE \"SyncId\" IS NULL;");

            migrationBuilder.AlterColumn<Guid>(
                name: "SyncId",
                table: table,
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: indexName,
                table: table,
                column: "SyncId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(name: "IX_DailyClosures_SyncId", table: "DailyClosures");
            migrationBuilder.DropIndex(name: "IX_Customers_SyncId", table: "Customers");
            migrationBuilder.DropIndex(name: "IX_Sales_SyncId", table: "Sales");

            migrationBuilder.DropColumn(name: "SyncId", table: "DailyClosures");
            migrationBuilder.DropColumn(name: "SyncId", table: "Customers");
            migrationBuilder.DropColumn(name: "SyncId", table: "Sales");
        }
    }
}
