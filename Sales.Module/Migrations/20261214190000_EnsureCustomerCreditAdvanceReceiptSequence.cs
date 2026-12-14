using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sales.Module.Migrations
{
    /// <inheritdoc />
    public partial class EnsureCustomerCreditAdvanceReceiptSequence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                CREATE SEQUENCE IF NOT EXISTS ""customer_credit_advance_receipt_seq"" START WITH 1 INCREMENT BY 1 NO MINVALUE NO MAXVALUE CACHE 1;
                SELECT setval('customer_credit_advance_receipt_seq', GREATEST(COALESCE((SELECT MAX(CAST(SUBSTRING(""ReceiptNumber"" FROM 5) AS BIGINT)) FROM ""CustomerCreditLots"" WHERE ""ReceiptNumber"" ~ '^ANT-[0-9]+$'), 0) + 1, 1), false);
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                DROP SEQUENCE IF EXISTS ""customer_credit_advance_receipt_seq"";
            ");
        }
    }
}
