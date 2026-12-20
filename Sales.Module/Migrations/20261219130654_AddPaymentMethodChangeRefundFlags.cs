using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sales.Module.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentMethodChangeRefundFlags : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider == "Npgsql.EntityFrameworkCore.PostgreSQL")
            {
                // Idempotente: una base donde una versión previa de esta migración ya agregó
                // las columnas (mismo esquema, otro Id de migración) debe poder avanzar sin
                // el error 42701. También se corrige el default, que en ese caso quedó false.
                migrationBuilder.Sql(
                    "ALTER TABLE \"PaymentMethods\" ADD COLUMN IF NOT EXISTS \"AllowForChange\" boolean NOT NULL DEFAULT TRUE;");
                migrationBuilder.Sql(
                    "ALTER TABLE \"PaymentMethods\" ADD COLUMN IF NOT EXISTS \"AllowForRefund\" boolean NOT NULL DEFAULT TRUE;");
                migrationBuilder.Sql(
                    "ALTER TABLE \"PaymentMethods\" ALTER COLUMN \"AllowForChange\" SET DEFAULT TRUE;");
                migrationBuilder.Sql(
                    "ALTER TABLE \"PaymentMethods\" ALTER COLUMN \"AllowForRefund\" SET DEFAULT TRUE;");
            }
            else
            {
                migrationBuilder.AddColumn<bool>(
                    name: "AllowForChange",
                    table: "PaymentMethods",
                    type: "boolean",
                    nullable: false,
                    defaultValue: true);

                migrationBuilder.AddColumn<bool>(
                    name: "AllowForRefund",
                    table: "PaymentMethods",
                    type: "boolean",
                    nullable: false,
                    defaultValue: true);
            }

            migrationBuilder.UpdateData(
                table: "PaymentMethods",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "AllowForChange", "AllowForRefund" },
                values: new object[] { true, true });

            migrationBuilder.UpdateData(
                table: "PaymentMethods",
                keyColumn: "Id",
                keyValue: 2,
                columns: new[] { "AllowForChange", "AllowForRefund" },
                values: new object[] { false, false });

            // Normalización idempotente (repara bases donde las columnas ya existían con
            // valores/default false): todo habilitado salvo los métodos electrónicos tipo
            // tarjeta/POS. LOWER + LIKE es portable entre SQLite y PostgreSQL (ILIKE no
            // existe en SQLite).
            migrationBuilder.Sql(
                "UPDATE \"PaymentMethods\" SET \"AllowForChange\" = true, \"AllowForRefund\" = true;");
            migrationBuilder.Sql(
                "UPDATE \"PaymentMethods\" SET \"AllowForChange\" = false, \"AllowForRefund\" = false "
                + "WHERE \"IsCash\" = false AND ("
                + "LOWER(\"Name\") LIKE '%tarjeta%' OR LOWER(\"Name\") LIKE '%biopago%' "
                + "OR LOWER(\"Name\") LIKE '%punto%' OR LOWER(\"Name\") LIKE '%tdd%' "
                + "OR LOWER(\"Name\") LIKE '%tdc%' OR LOWER(\"Name\") LIKE '%pos%' "
                + "OR LOWER(\"Name\") LIKE '%card%');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AllowForChange",
                table: "PaymentMethods");

            migrationBuilder.DropColumn(
                name: "AllowForRefund",
                table: "PaymentMethods");
        }
    }
}
