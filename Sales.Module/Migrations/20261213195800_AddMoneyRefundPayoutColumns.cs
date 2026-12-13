using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sales.Module.Migrations
{
    /// <inheritdoc />
    public partial class AddMoneyRefundPayoutColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "RefundCashTransactionId",
                table: "SalesReturns",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RefundCurrencyCode",
                table: "SalesReturns",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RefundIsPhysicalCash",
                table: "SalesReturns",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RefundPayoutMethodId",
                table: "SalesReturns",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RefundPayoutMethodName",
                table: "SalesReturns",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "RefundRate",
                table: "SalesReturns",
                type: "numeric(18,4)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RefundReferenceNumber",
                table: "SalesReturns",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "RefundedLocal",
                table: "SalesReturns",
                type: "numeric(18,2)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "RefundedUsd",
                table: "SalesReturns",
                type: "numeric(18,4)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<bool>(
                name: "AllowsRefundPayout",
                table: "PaymentMethods",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ReferenceNumber",
                table: "CashTransactions",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.UpdateData(
                table: "PaymentMethods",
                keyColumn: "Id",
                keyValue: 1,
                column: "AllowsRefundPayout",
                value: true);

            migrationBuilder.UpdateData(
                table: "PaymentMethods",
                keyColumn: "Id",
                keyValue: 2,
                column: "AllowsRefundPayout",
                value: false);

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturns_RefundCashTransactionId",
                table: "SalesReturns",
                column: "RefundCashTransactionId");

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturns_RefundPayoutMethodId",
                table: "SalesReturns",
                column: "RefundPayoutMethodId");

            migrationBuilder.AddForeignKey(
                name: "FK_SalesReturns_CashTransactions_RefundCashTransactionId",
                table: "SalesReturns",
                column: "RefundCashTransactionId",
                principalTable: "CashTransactions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_SalesReturns_PaymentMethods_RefundPayoutMethodId",
                table: "SalesReturns",
                column: "RefundPayoutMethodId",
                principalTable: "PaymentMethods",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            // Money Refund Wave 1 backfill (1A): physical cash and transfer / Pago Movil /
            // Zelle-style electronic methods may pay refunds; Card/Tarjeta never does.
            migrationBuilder.Sql(
                "UPDATE \"PaymentMethods\" SET \"AllowsRefundPayout\" = CASE "
                + "WHEN \"Name\" ILIKE '%tarjeta%' OR \"Name\" ILIKE '%card%' THEN false "
                + "WHEN \"IsCash\" = true OR \"Name\" ILIKE '%transfer%' OR \"Name\" ILIKE '%pago m_vil%' OR \"Name\" ILIKE '%pago movil%' OR \"Name\" ILIKE '%zelle%' THEN true "
                + "ELSE false END;");

            // Money Refund Wave 1 backfill (S7): link each existing resolution-3 return to its
            // drawer payout by the bracketed [ReturnNumber] token in Description. Legacy
            // CreditReturn rows are strictly excluded (they carry CashTransactionId but have
            // no SalesReturn header) so their movements are never re-attributed.
            migrationBuilder.Sql(
                "UPDATE \"SalesReturns\" AS sr SET "
                + "\"RefundCashTransactionId\" = ct.\"Id\", "
                + "\"RefundedUsd\" = ct.\"AmountUsd\", "
                + "\"RefundedLocal\" = ct.\"AmountLocal\", "
                + "\"RefundRate\" = ct.\"ExchangeRate\", "
                + "\"RefundIsPhysicalCash\" = ct.\"IsPhysicalCash\", "
                + "\"RefundPayoutMethodId\" = ct.\"PaymentMethodId\", "
                + "\"RefundCurrencyCode\" = ct.\"CurrencyCode\", "
                + "\"RefundReferenceNumber\" = ct.\"ReferenceNumber\", "
                + "\"CashShiftId\" = COALESCE(sr.\"CashShiftId\", ct.\"SessionId\") "
                + "FROM \"CashTransactions\" AS ct "
                + "WHERE sr.\"ResolutionType\" = 3 "
                + "AND ct.\"Source\" = 8 AND ct.\"Type\" = 1 "
                + "AND ct.\"SaleId\" = sr.\"OriginalOrderId\" "
                + "AND ct.\"Description\" LIKE '%[' || sr.\"ReturnNumber\" || ']%' "
                + "AND NOT EXISTS (SELECT 1 FROM \"CreditReturns\" AS cr WHERE cr.\"CashTransactionId\" = ct.\"Id\");");

            migrationBuilder.Sql(
                "UPDATE \"SalesReturns\" AS sr SET \"RefundPayoutMethodName\" = pm.\"Name\" "
                + "FROM \"PaymentMethods\" AS pm "
                + "WHERE sr.\"RefundPayoutMethodId\" = pm.\"Id\" AND sr.\"RefundPayoutMethodName\" IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_SalesReturns_CashTransactions_RefundCashTransactionId",
                table: "SalesReturns");

            migrationBuilder.DropForeignKey(
                name: "FK_SalesReturns_PaymentMethods_RefundPayoutMethodId",
                table: "SalesReturns");

            migrationBuilder.DropIndex(
                name: "IX_SalesReturns_RefundCashTransactionId",
                table: "SalesReturns");

            migrationBuilder.DropIndex(
                name: "IX_SalesReturns_RefundPayoutMethodId",
                table: "SalesReturns");

            migrationBuilder.DropColumn(
                name: "RefundCashTransactionId",
                table: "SalesReturns");

            migrationBuilder.DropColumn(
                name: "RefundCurrencyCode",
                table: "SalesReturns");

            migrationBuilder.DropColumn(
                name: "RefundIsPhysicalCash",
                table: "SalesReturns");

            migrationBuilder.DropColumn(
                name: "RefundPayoutMethodId",
                table: "SalesReturns");

            migrationBuilder.DropColumn(
                name: "RefundPayoutMethodName",
                table: "SalesReturns");

            migrationBuilder.DropColumn(
                name: "RefundRate",
                table: "SalesReturns");

            migrationBuilder.DropColumn(
                name: "RefundReferenceNumber",
                table: "SalesReturns");

            migrationBuilder.DropColumn(
                name: "RefundedLocal",
                table: "SalesReturns");

            migrationBuilder.DropColumn(
                name: "RefundedUsd",
                table: "SalesReturns");

            migrationBuilder.DropColumn(
                name: "AllowsRefundPayout",
                table: "PaymentMethods");

            migrationBuilder.DropColumn(
                name: "ReferenceNumber",
                table: "CashTransactions");
        }
    }
}
