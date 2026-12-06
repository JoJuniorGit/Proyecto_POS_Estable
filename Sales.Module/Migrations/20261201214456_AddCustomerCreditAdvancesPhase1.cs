using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Sales.Module.Migrations
{
    /// <inheritdoc />
    public partial class AddCustomerCreditAdvancesPhase1 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_SalePayments_PaymentMethods_PaymentMethodId",
                table: "SalePayments");

            migrationBuilder.AlterColumn<int>(
                name: "PaymentMethodId",
                table: "SalePayments",
                type: "integer",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "integer");

            migrationBuilder.AddColumn<int>(
                name: "CustomerCreditMovementId",
                table: "SalePayments",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "BatchId",
                table: "ReceivablePayments",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CustomerCreditMovementId",
                table: "ReceivablePayments",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CustomerCreditLots",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ReceiptNumber = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    CustomerId = table.Column<int>(type: "integer", nullable: false),
                    Currency = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    OriginType = table.Column<int>(type: "integer", nullable: false),
                    OriginReferenceId = table.Column<int>(type: "integer", nullable: true),
                    PaymentMethodId = table.Column<int>(type: "integer", nullable: true),
                    PaymentReference = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ExchangeRateAtCreation = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    OriginalAmount = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    RemainingAmount = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedByUserId = table.Column<int>(type: "integer", nullable: false),
                    CashShiftId = table.Column<int>(type: "integer", nullable: true),
                    CashTransactionId = table.Column<int>(type: "integer", nullable: true),
                    Notes = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    IdempotencyKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    VoidedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    VoidedByUserId = table.Column<int>(type: "integer", nullable: true),
                    VoidAuthorizedByUserId = table.Column<int>(type: "integer", nullable: true),
                    VoidReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    VoidCashShiftId = table.Column<int>(type: "integer", nullable: true),
                    VoidCashTransactionId = table.Column<int>(type: "integer", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CustomerCreditLots", x => x.Id);
                    table.CheckConstraint("CK_CustomerCreditLots_OriginalPositive", "\"OriginalAmount\" > 0");
                    table.CheckConstraint("CK_CustomerCreditLots_RemainingNonNegative", "\"RemainingAmount\" >= 0");
                    table.ForeignKey(
                        name: "FK_CustomerCreditLots_CashDrawerSessions_CashShiftId",
                        column: x => x.CashShiftId,
                        principalTable: "CashDrawerSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CustomerCreditLots_CashDrawerSessions_VoidCashShiftId",
                        column: x => x.VoidCashShiftId,
                        principalTable: "CashDrawerSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CustomerCreditLots_CashTransactions_CashTransactionId",
                        column: x => x.CashTransactionId,
                        principalTable: "CashTransactions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CustomerCreditLots_CashTransactions_VoidCashTransactionId",
                        column: x => x.VoidCashTransactionId,
                        principalTable: "CashTransactions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CustomerCreditLots_Customers_CustomerId",
                        column: x => x.CustomerId,
                        principalTable: "Customers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CustomerCreditLots_PaymentMethods_PaymentMethodId",
                        column: x => x.PaymentMethodId,
                        principalTable: "PaymentMethods",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CustomerCreditLots_Users_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CustomerCreditLots_Users_VoidAuthorizedByUserId",
                        column: x => x.VoidAuthorizedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CustomerCreditLots_Users_VoidedByUserId",
                        column: x => x.VoidedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CustomerCreditMovements",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    CustomerId = table.Column<int>(type: "integer", nullable: false),
                    LotId = table.Column<int>(type: "integer", nullable: false),
                    Currency = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    MovementType = table.Column<int>(type: "integer", nullable: false),
                    AmountSigned = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    BalanceBefore = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    BalanceAfter = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    ExchangeRateApplied = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    RelatedSaleId = table.Column<int>(type: "integer", nullable: true),
                    RelatedReceivablePaymentId = table.Column<int>(type: "integer", nullable: true),
                    CashShiftId = table.Column<int>(type: "integer", nullable: true),
                    CashTransactionId = table.Column<int>(type: "integer", nullable: true),
                    UserId = table.Column<int>(type: "integer", nullable: false),
                    AuthorizedByAdminId = table.Column<int>(type: "integer", nullable: true),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ReversedMovementId = table.Column<int>(type: "integer", nullable: true),
                    IdempotencyKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CustomerCreditMovements", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CustomerCreditMovements_CashDrawerSessions_CashShiftId",
                        column: x => x.CashShiftId,
                        principalTable: "CashDrawerSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CustomerCreditMovements_CashTransactions_CashTransactionId",
                        column: x => x.CashTransactionId,
                        principalTable: "CashTransactions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CustomerCreditMovements_CustomerCreditLots_LotId",
                        column: x => x.LotId,
                        principalTable: "CustomerCreditLots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CustomerCreditMovements_CustomerCreditMovements_ReversedMov~",
                        column: x => x.ReversedMovementId,
                        principalTable: "CustomerCreditMovements",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CustomerCreditMovements_Customers_CustomerId",
                        column: x => x.CustomerId,
                        principalTable: "Customers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CustomerCreditMovements_ReceivablePayments_RelatedReceivabl~",
                        column: x => x.RelatedReceivablePaymentId,
                        principalTable: "ReceivablePayments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CustomerCreditMovements_Sales_RelatedSaleId",
                        column: x => x.RelatedSaleId,
                        principalTable: "Sales",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CustomerCreditMovements_Users_AuthorizedByAdminId",
                        column: x => x.AuthorizedByAdminId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CustomerCreditMovements_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SalePayments_CustomerCreditMovementId",
                table: "SalePayments",
                column: "CustomerCreditMovementId");

            migrationBuilder.CreateIndex(
                name: "IX_ReceivablePayments_BatchId",
                table: "ReceivablePayments",
                column: "BatchId");

            migrationBuilder.CreateIndex(
                name: "IX_ReceivablePayments_CustomerCreditMovementId",
                table: "ReceivablePayments",
                column: "CustomerCreditMovementId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditLots_CashShiftId",
                table: "CustomerCreditLots",
                column: "CashShiftId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditLots_CashTransactionId",
                table: "CustomerCreditLots",
                column: "CashTransactionId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditLots_CreatedAtUtc",
                table: "CustomerCreditLots",
                column: "CreatedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditLots_CreatedByUserId",
                table: "CustomerCreditLots",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditLots_Customer_Pocket_Fefo",
                table: "CustomerCreditLots",
                columns: new[] { "CustomerId", "Currency", "Status", "ExpiresAtUtc", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditLots_ExpiresAtUtc",
                table: "CustomerCreditLots",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditLots_IdempotencyKey",
                table: "CustomerCreditLots",
                column: "IdempotencyKey",
                unique: true,
                filter: "\"IdempotencyKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditLots_PaymentMethodId",
                table: "CustomerCreditLots",
                column: "PaymentMethodId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditLots_ReceiptNumber",
                table: "CustomerCreditLots",
                column: "ReceiptNumber",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditLots_VoidAuthorizedByUserId",
                table: "CustomerCreditLots",
                column: "VoidAuthorizedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditLots_VoidCashShiftId",
                table: "CustomerCreditLots",
                column: "VoidCashShiftId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditLots_VoidCashTransactionId",
                table: "CustomerCreditLots",
                column: "VoidCashTransactionId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditLots_VoidedByUserId",
                table: "CustomerCreditLots",
                column: "VoidedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditMovements_AuthorizedByAdminId",
                table: "CustomerCreditMovements",
                column: "AuthorizedByAdminId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditMovements_CashShiftId",
                table: "CustomerCreditMovements",
                column: "CashShiftId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditMovements_CashTransactionId",
                table: "CustomerCreditMovements",
                column: "CashTransactionId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditMovements_CreatedAtUtc",
                table: "CustomerCreditMovements",
                column: "CreatedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditMovements_CustomerId_CreatedAtUtc",
                table: "CustomerCreditMovements",
                columns: new[] { "CustomerId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditMovements_IdempotencyKey",
                table: "CustomerCreditMovements",
                column: "IdempotencyKey",
                unique: true,
                filter: "\"IdempotencyKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditMovements_LotId",
                table: "CustomerCreditMovements",
                column: "LotId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditMovements_RelatedReceivablePaymentId",
                table: "CustomerCreditMovements",
                column: "RelatedReceivablePaymentId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditMovements_RelatedSaleId",
                table: "CustomerCreditMovements",
                column: "RelatedSaleId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditMovements_ReversedMovementId",
                table: "CustomerCreditMovements",
                column: "ReversedMovementId");

            migrationBuilder.CreateIndex(
                name: "IX_CustomerCreditMovements_UserId",
                table: "CustomerCreditMovements",
                column: "UserId");

            migrationBuilder.AddForeignKey(
                name: "FK_ReceivablePayments_CustomerCreditMovements",
                table: "ReceivablePayments",
                column: "CustomerCreditMovementId",
                principalTable: "CustomerCreditMovements",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_SalePayments_CustomerCreditMovements",
                table: "SalePayments",
                column: "CustomerCreditMovementId",
                principalTable: "CustomerCreditMovements",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_SalePayments_PaymentMethods_PaymentMethodId",
                table: "SalePayments",
                column: "PaymentMethodId",
                principalTable: "PaymentMethods",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ReceivablePayments_CustomerCreditMovements",
                table: "ReceivablePayments");

            migrationBuilder.DropForeignKey(
                name: "FK_SalePayments_CustomerCreditMovements",
                table: "SalePayments");

            migrationBuilder.DropForeignKey(
                name: "FK_SalePayments_PaymentMethods_PaymentMethodId",
                table: "SalePayments");

            migrationBuilder.DropTable(
                name: "CustomerCreditMovements");

            migrationBuilder.DropTable(
                name: "CustomerCreditLots");

            migrationBuilder.DropIndex(
                name: "IX_SalePayments_CustomerCreditMovementId",
                table: "SalePayments");

            migrationBuilder.DropIndex(
                name: "IX_ReceivablePayments_BatchId",
                table: "ReceivablePayments");

            migrationBuilder.DropIndex(
                name: "IX_ReceivablePayments_CustomerCreditMovementId",
                table: "ReceivablePayments");

            migrationBuilder.DropColumn(
                name: "CustomerCreditMovementId",
                table: "SalePayments");

            migrationBuilder.DropColumn(
                name: "BatchId",
                table: "ReceivablePayments");

            migrationBuilder.DropColumn(
                name: "CustomerCreditMovementId",
                table: "ReceivablePayments");

            migrationBuilder.AlterColumn<int>(
                name: "PaymentMethodId",
                table: "SalePayments",
                type: "integer",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "integer",
                oldNullable: true);

            migrationBuilder.AddForeignKey(
                name: "FK_SalePayments_PaymentMethods_PaymentMethodId",
                table: "SalePayments",
                column: "PaymentMethodId",
                principalTable: "PaymentMethods",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
