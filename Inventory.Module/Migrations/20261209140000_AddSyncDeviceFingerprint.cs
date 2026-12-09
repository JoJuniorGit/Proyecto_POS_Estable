using System;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Inventory.Module.Migrations
{
    /// <summary>
    /// Handoff 05 (vinculo remoto): el alta de SyncDevice registra una huella informativa del
    /// cliente. No participa de la autenticacion ni bloquea re-vinculos; las filas existentes
    /// quedan con cadena vacia.
    /// </summary>
    [DbContext(typeof(InventoryDbContext))]
    [Migration("20261209140000_AddSyncDeviceFingerprint")]
    public partial class AddSyncDeviceFingerprint : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Fingerprint",
                table: "SyncDevices",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Fingerprint",
                table: "SyncDevices");
        }
    }
}
