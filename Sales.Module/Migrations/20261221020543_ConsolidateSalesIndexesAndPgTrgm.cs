using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sales.Module.Migrations
{
    /// <inheritdoc />
    public partial class ConsolidateSalesIndexesAndPgTrgm : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SalesReturns_CashShiftId",
                table: "SalesReturns");

            migrationBuilder.DropIndex(
                name: "IX_SaleItems_ProductId",
                table: "SaleItems");

            migrationBuilder.DropIndex(
                name: "IX_CashTransactions_SaleId",
                table: "CashTransactions");

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturns_CashShiftId_CreatedAtUtc",
                table: "SalesReturns",
                columns: new[] { "CashShiftId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturns_CustomerId_CreatedAtUtc",
                table: "SalesReturns",
                columns: new[] { "CustomerId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_Sales_CustomerId_Date",
                table: "Sales",
                columns: new[] { "CustomerId", "Date" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditMovements_Type_RelatedReceivablePaymentId",
                table: "CustomerCreditMovements",
                columns: new[] { "MovementType", "RelatedReceivablePaymentId" });

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditMovements_MovementType_RelatedSaleId",
                table: "CustomerCreditMovements",
                columns: new[] { "MovementType", "RelatedSaleId" });

            migrationBuilder.CreateIndex(
                name: "IX_CashTransactions_SaleId_Source_Type",
                table: "CashTransactions",
                columns: new[] { "SaleId", "Source", "Type" });

            migrationBuilder.CreateIndex(
                name: "IX_CashTransactions_SessionId_Source_TransactionTime",
                table: "CashTransactions",
                columns: new[] { "SessionId", "Source", "TransactionTime" });

            migrationBuilder.CreateIndex(
                name: "IX_CashDrawerSessions_Status_OpenedAt",
                table: "CashDrawerSessions",
                columns: new[] { "Status", "OpenedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AuthorizationRequests_ResolvedAt_ApprovedUnconsumed",
                table: "AuthorizationRequests",
                column: "ResolvedAt",
                filter: "\"Status\" = 1 AND \"ConsumedAt\" IS NULL");

            if (string.Equals(migrationBuilder.ActiveProvider, "Npgsql.EntityFrameworkCore.PostgreSQL", System.StringComparison.OrdinalIgnoreCase))
            {
                migrationBuilder.Sql("CREATE EXTENSION IF NOT EXISTS pg_trgm;");

                migrationBuilder.Sql(
                    """
                    CREATE INDEX IF NOT EXISTS "IX_Users_Cedula_Lower" ON "Users" (LOWER("Cedula"));
                    """);

                migrationBuilder.Sql(
                    """
                    DO $$
                    BEGIN
                        -- Re-asegurar indices GIN previos de Sales / Users / Customers en instalaciones limpias
                        IF to_regclass('"Sales"') IS NOT NULL THEN
                            IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'Sales' AND column_name = 'CustomerName') THEN
                                CREATE INDEX IF NOT EXISTS "IX_Sales_CustomerName_trgm" ON "Sales" USING gin ("CustomerName" gin_trgm_ops);
                            END IF;
                            IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'Sales' AND column_name = 'CustomerCedula') THEN
                                CREATE INDEX IF NOT EXISTS "IX_Sales_CustomerCedula_trgm" ON "Sales" USING gin ("CustomerCedula" gin_trgm_ops);
                            END IF;
                        END IF;

                        IF to_regclass('"Users"') IS NOT NULL THEN
                            IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'Users' AND column_name = 'Name') THEN
                                CREATE INDEX IF NOT EXISTS "IX_Users_Name_trgm" ON "Users" USING gin ("Name" gin_trgm_ops);
                            END IF;
                            IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'Users' AND column_name = 'FullName') THEN
                                CREATE INDEX IF NOT EXISTS "IX_Users_FullName_trgm" ON "Users" USING gin ("FullName" gin_trgm_ops);
                            END IF;
                            IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'Users' AND column_name = 'Cedula') THEN
                                CREATE INDEX IF NOT EXISTS "IX_Users_Cedula_trgm" ON "Users" USING gin ("Cedula" gin_trgm_ops);
                            END IF;
                        END IF;

                        IF to_regclass('"Customers"') IS NOT NULL THEN
                            IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'Customers' AND column_name = 'Name') THEN
                                CREATE INDEX IF NOT EXISTS "IX_Customers_Name_trgm" ON "Customers" USING gin ("Name" gin_trgm_ops);
                            END IF;
                            IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'Customers' AND column_name = 'CedulaOrRif') THEN
                                CREATE INDEX IF NOT EXISTS "IX_Customers_CedulaOrRif_trgm" ON "Customers" USING gin ("CedulaOrRif" gin_trgm_ops);
                            END IF;
                            IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'Customers' AND column_name = 'Phone') THEN
                                CREATE INDEX IF NOT EXISTS "IX_Customers_Phone_trgm" ON "Customers" USING gin ("Phone" gin_trgm_ops);
                            END IF;
                            -- Nuevo GIN
                            IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'Customers' AND column_name = 'Address') THEN
                                CREATE INDEX IF NOT EXISTS "IX_Customers_Address_trgm" ON "Customers" USING gin ("Address" gin_trgm_ops);
                            END IF;
                        END IF;

                        -- Nuevos indices GIN (Ola B)
                        IF to_regclass('"ReceivablePayments"') IS NOT NULL AND EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'ReceivablePayments' AND column_name = 'ReferenceNumber') THEN
                            CREATE INDEX IF NOT EXISTS "IX_ReceivablePayments_ReferenceNumber_trgm" ON "ReceivablePayments" USING gin ("ReferenceNumber" gin_trgm_ops);
                        END IF;

                        IF to_regclass('"PaymentMethods"') IS NOT NULL AND EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'PaymentMethods' AND column_name = 'Name') THEN
                            CREATE INDEX IF NOT EXISTS "IX_PaymentMethods_Name_trgm" ON "PaymentMethods" USING gin ("Name" gin_trgm_ops);
                        END IF;

                        IF to_regclass('"CustomerCreditLots"') IS NOT NULL AND EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'CustomerCreditLots' AND column_name = 'ReceiptNumber') THEN
                            CREATE INDEX IF NOT EXISTS "IX_CustomerCreditLots_ReceiptNumber_trgm" ON "CustomerCreditLots" USING gin ("ReceiptNumber" gin_trgm_ops);
                        END IF;

                        IF to_regclass('"CashTransactions"') IS NOT NULL AND EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'CashTransactions' AND column_name = 'Description') THEN
                            CREATE INDEX IF NOT EXISTS "IX_CashTransactions_Description_trgm" ON "CashTransactions" USING gin ("Description" gin_trgm_ops);
                        END IF;
                    END $$;
                    """);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (string.Equals(migrationBuilder.ActiveProvider, "Npgsql.EntityFrameworkCore.PostgreSQL", System.StringComparison.OrdinalIgnoreCase))
            {
                migrationBuilder.Sql(
                    """
                    DO $$
                    BEGIN
                        DROP INDEX IF EXISTS "IX_CashTransactions_Description_trgm";
                        DROP INDEX IF EXISTS "IX_CustomerCreditLots_ReceiptNumber_trgm";
                        DROP INDEX IF EXISTS "IX_PaymentMethods_Name_trgm";
                        DROP INDEX IF EXISTS "IX_ReceivablePayments_ReferenceNumber_trgm";
                        DROP INDEX IF EXISTS "IX_Customers_Address_trgm";
                        DROP INDEX IF EXISTS "IX_Users_Cedula_Lower";
                    END $$;
                    """);
            }

            migrationBuilder.DropIndex(
                name: "IX_SalesReturns_CashShiftId_CreatedAtUtc",
                table: "SalesReturns");

            migrationBuilder.DropIndex(
                name: "IX_SalesReturns_CustomerId_CreatedAtUtc",
                table: "SalesReturns");

            migrationBuilder.DropIndex(
                name: "IX_Sales_CustomerId_Date",
                table: "Sales");

            migrationBuilder.DropIndex(
                name: "IX_CustomerCreditMovements_Type_RelatedReceivablePaymentId",
                table: "CustomerCreditMovements");

            migrationBuilder.DropIndex(
                name: "IX_CustomerCreditMovements_MovementType_RelatedSaleId",
                table: "CustomerCreditMovements");

            migrationBuilder.DropIndex(
                name: "IX_CashTransactions_SaleId_Source_Type",
                table: "CashTransactions");

            migrationBuilder.DropIndex(
                name: "IX_CashTransactions_SessionId_Source_TransactionTime",
                table: "CashTransactions");

            migrationBuilder.DropIndex(
                name: "IX_CashDrawerSessions_Status_OpenedAt",
                table: "CashDrawerSessions");

            migrationBuilder.DropIndex(
                name: "IX_AuthorizationRequests_ResolvedAt_ApprovedUnconsumed",
                table: "AuthorizationRequests");

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturns_CashShiftId",
                table: "SalesReturns",
                column: "CashShiftId");

            migrationBuilder.CreateIndex(
                name: "IX_SaleItems_ProductId",
                table: "SaleItems",
                column: "ProductId");

            migrationBuilder.CreateIndex(
                name: "IX_CashTransactions_SaleId",
                table: "CashTransactions",
                column: "SaleId");
        }
    }
}
