using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Inventory.Module.Migrations
{
    /// <summary>
    /// 8.250: C/U (cajas/unidades por paquete) a nivel producto para reutilizarlo en cualquier
    /// factura/proveedor. Null conserva el fallback al factor recordado por proveedor+producto.
    /// </summary>
    [DbContext(typeof(InventoryDbContext))]
    [Migration("20261223230000_AddProductUnitsPerPackage")]
    public partial class AddProductUnitsPerPackage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "UnitsPerPackage",
                table: "Products",
                type: "numeric(18,4)",
                precision: 18,
                scale: 4,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "UnitsPerPackage",
                table: "Products");
        }
    }
}
