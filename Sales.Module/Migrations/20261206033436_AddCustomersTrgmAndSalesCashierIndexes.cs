using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sales.Module.Migrations
{
    /// <inheritdoc />
    public partial class AddCustomersTrgmAndSalesCashierIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Sales_Status_CashierId_Date",
                table: "Sales",
                columns: new[] { "Status", "CashierId", "Date" });

            migrationBuilder.Sql(
                """
                DO $$
                DECLARE
                    has_trgm boolean;
                BEGIN
                    SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'pg_trgm') INTO has_trgm;

                    IF has_trgm AND to_regclass('"Customers"') IS NOT NULL THEN
                        IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name = 'Customers' AND column_name = 'Name') THEN
                            CREATE INDEX IF NOT EXISTS "IX_Customers_Name_trgm" ON "Customers" USING gin ("Name" gin_trgm_ops);
                        END IF;
                        IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name = 'Customers' AND column_name = 'CedulaOrRif') THEN
                            CREATE INDEX IF NOT EXISTS "IX_Customers_CedulaOrRif_trgm" ON "Customers" USING gin ("CedulaOrRif" gin_trgm_ops);
                        END IF;
                        IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name = 'Customers' AND column_name = 'Phone') THEN
                            CREATE INDEX IF NOT EXISTS "IX_Customers_Phone_trgm" ON "Customers" USING gin ("Phone" gin_trgm_ops);
                        END IF;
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
                    DROP INDEX IF EXISTS "IX_Customers_Phone_trgm";
                    DROP INDEX IF EXISTS "IX_Customers_CedulaOrRif_trgm";
                    DROP INDEX IF EXISTS "IX_Customers_Name_trgm";
                END $$;
                """);

            migrationBuilder.DropIndex(
                name: "IX_Sales_Status_CashierId_Date",
                table: "Sales");
        }
    }
}
