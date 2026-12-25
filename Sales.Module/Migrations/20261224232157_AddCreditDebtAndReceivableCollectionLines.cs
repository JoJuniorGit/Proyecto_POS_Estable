using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sales.Module.Migrations
{
    /// <summary>
    /// 8.254 F1: deudas CxC creadas desde Cuentas por Cobrar (documento de venta oculto sin
    /// factura) y linea cobrable de deuda en el carrito. Aditiva e idempotente sobre bases
    /// pobladas con guards de informacion_schema/pg_constraint; los defaults conservan el
    /// comportamiento de las filas existentes (lineas de producto y deudas legacy con factura).
    /// </summary>
    public partial class AddCreditDebtAndReceivableCollectionLines : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DO $$
                BEGIN
                    IF to_regclass('"SaleItems"') IS NOT NULL THEN
                        ALTER TABLE "SaleItems" ADD COLUMN IF NOT EXISTS "Kind" integer NOT NULL DEFAULT 0;
                        ALTER TABLE "SaleItems" ADD COLUMN IF NOT EXISTS "ReceivableId" integer NULL;
                    END IF;

                    IF to_regclass('"Receivables"') IS NOT NULL THEN
                        ALTER TABLE "Receivables" ADD COLUMN IF NOT EXISTS "Origin" integer NOT NULL DEFAULT 0;
                        ALTER TABLE "Receivables" ADD COLUMN IF NOT EXISTS "Concept" character varying(200) NULL;
                    END IF;

                    IF to_regclass('"ReceivablePayments"') IS NOT NULL THEN
                        ALTER TABLE "ReceivablePayments" ADD COLUMN IF NOT EXISTS "SaleId" integer NULL;
                    END IF;
                END $$;
                """);

            migrationBuilder.Sql(
                """
                CREATE INDEX IF NOT EXISTS "IX_SaleItems_ReceivableId"
                    ON "SaleItems" ("ReceivableId");

                CREATE INDEX IF NOT EXISTS "IX_ReceivablePayments_SaleId"
                    ON "ReceivablePayments" ("SaleId");
                """);

            migrationBuilder.Sql(
                """
                DO $$
                BEGIN
                    IF to_regclass('"SaleItems"') IS NOT NULL
                       AND to_regclass('"Receivables"') IS NOT NULL
                       AND NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'FK_SaleItems_Receivables_ReceivableId') THEN
                        ALTER TABLE "SaleItems"
                            ADD CONSTRAINT "FK_SaleItems_Receivables_ReceivableId"
                            FOREIGN KEY ("ReceivableId") REFERENCES "Receivables" ("Id") ON DELETE RESTRICT;
                    END IF;

                    IF to_regclass('"ReceivablePayments"') IS NOT NULL
                       AND to_regclass('"Sales"') IS NOT NULL
                       AND NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'FK_ReceivablePayments_Sales_SaleId') THEN
                        ALTER TABLE "ReceivablePayments"
                            ADD CONSTRAINT "FK_ReceivablePayments_Sales_SaleId"
                            FOREIGN KEY ("SaleId") REFERENCES "Sales" ("Id") ON DELETE RESTRICT;
                    END IF;
                END $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DO $$
                BEGIN
                    IF to_regclass('"ReceivablePayments"') IS NOT NULL
                       AND EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'FK_ReceivablePayments_Sales_SaleId') THEN
                        ALTER TABLE "ReceivablePayments" DROP CONSTRAINT "FK_ReceivablePayments_Sales_SaleId";
                    END IF;

                    IF to_regclass('"SaleItems"') IS NOT NULL
                       AND EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'FK_SaleItems_Receivables_ReceivableId') THEN
                        ALTER TABLE "SaleItems" DROP CONSTRAINT "FK_SaleItems_Receivables_ReceivableId";
                    END IF;
                END $$;

                DROP INDEX IF EXISTS "IX_SaleItems_ReceivableId";
                DROP INDEX IF EXISTS "IX_ReceivablePayments_SaleId";

                ALTER TABLE IF EXISTS "SaleItems" DROP COLUMN IF EXISTS "ReceivableId";
                ALTER TABLE IF EXISTS "SaleItems" DROP COLUMN IF EXISTS "Kind";
                ALTER TABLE IF EXISTS "Receivables" DROP COLUMN IF EXISTS "Concept";
                ALTER TABLE IF EXISTS "Receivables" DROP COLUMN IF EXISTS "Origin";
                ALTER TABLE IF EXISTS "ReceivablePayments" DROP COLUMN IF EXISTS "SaleId";
                """);
        }
    }
}
