using System;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Inventory.Module.Migrations
{
    /// <summary>
    /// Handoff 01 (núcleo de sync): journal global, dispositivos, cursores y alias, más la
    /// identidad global SyncId de las entidades de este contexto. El backfill usa
    /// gen_random_uuid() (PostgreSQL 13+); las filas nuevas reciben Guid.CreateVersion7() desde
    /// la inicialización de la entidad. La unicidad es lo que importa: el orden temporal de las
    /// filas históricas no participa del protocolo.
    /// </summary>
    [DbContext(typeof(InventoryDbContext))]
    [Migration("20261203183000_AddSyncCore")]
    public partial class AddSyncCore : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SyncDevices",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    Platform = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    UserId = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastSeenAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RevokedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RevokedByUserId = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SyncDevices", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SyncChanges",
                columns: table => new
                {
                    Sequence = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientChangeId = table.Column<Guid>(type: "uuid", nullable: false),
                    EntityType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    EntitySyncId = table.Column<Guid>(type: "uuid", nullable: false),
                    Operation = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    PayloadJson = table.Column<string>(type: "jsonb", nullable: false),
                    AppliedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AppliedByUserId = table.Column<int>(type: "integer", nullable: true),
                    ResultJson = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SyncChanges", x => x.Sequence);
                });

            migrationBuilder.CreateTable(
                name: "SyncCursors",
                columns: table => new
                {
                    DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    LastPulledSequence = table.Column<long>(type: "bigint", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SyncCursors", x => x.DeviceId);
                });

            migrationBuilder.CreateTable(
                name: "SyncEntityAliases",
                columns: table => new
                {
                    DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    EntityType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    LocalId = table.Column<int>(type: "integer", nullable: false),
                    GlobalSyncId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SyncEntityAliases", x => new { x.DeviceId, x.EntityType, x.LocalId });
                });

            migrationBuilder.CreateIndex(
                name: "IX_SyncChanges_DeviceId_ClientChangeId",
                table: "SyncChanges",
                columns: new[] { "DeviceId", "ClientChangeId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SyncDevices_UserId",
                table: "SyncDevices",
                column: "UserId");

            AddSyncIdColumn(migrationBuilder, "Products", "IX_Products_SyncId");
            AddSyncIdColumn(migrationBuilder, "Suppliers", "IX_Suppliers_SyncId");
            AddSyncIdColumn(migrationBuilder, "SupplierInvoices", "IX_SupplierInvoices_SyncId");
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
            migrationBuilder.DropIndex(name: "IX_SupplierInvoices_SyncId", table: "SupplierInvoices");
            migrationBuilder.DropIndex(name: "IX_Suppliers_SyncId", table: "Suppliers");
            migrationBuilder.DropIndex(name: "IX_Products_SyncId", table: "Products");

            migrationBuilder.DropColumn(name: "SyncId", table: "SupplierInvoices");
            migrationBuilder.DropColumn(name: "SyncId", table: "Suppliers");
            migrationBuilder.DropColumn(name: "SyncId", table: "Products");

            migrationBuilder.DropTable(name: "SyncEntityAliases");
            migrationBuilder.DropTable(name: "SyncCursors");
            migrationBuilder.DropTable(name: "SyncChanges");
            migrationBuilder.DropTable(name: "SyncDevices");
        }
    }
}
