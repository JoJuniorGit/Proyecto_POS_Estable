using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Sales.Module.Migrations
{
    /// <inheritdoc />
    public partial class AddSalesReturnsPhase2 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "SalesReturnId",
                table: "SalePayments",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ReturnedFromCustodyQuantity",
                table: "SaleItems",
                type: "numeric(18,3)",
                precision: 18,
                scale: 3,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.CreateTable(
                name: "SalesReturns",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ReturnNumber = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    OriginalOrderId = table.Column<int>(type: "integer", nullable: false),
                    CustomerId = table.Column<int>(type: "integer", nullable: true),
                    CustomerName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    CustomerCedula = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    ResolutionType = table.Column<int>(type: "integer", nullable: false),
                    ExchangeOrderId = table.Column<int>(type: "integer", nullable: true),
                    ReceivableId = table.Column<int>(type: "integer", nullable: true),
                    TotalReturnedBsS = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    TotalReturnedUsd = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    OriginalExchangeRate = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    CxcDebtReducedUsd = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    ExchangeAppliedBsS = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    CreditNoteGeneratedBsS = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    CreditLotId = table.Column<int>(type: "integer", nullable: true),
                    ReasonCategory = table.Column<int>(type: "integer", nullable: false),
                    Notes = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CreatedByUserId = table.Column<int>(type: "integer", nullable: true),
                    AuthorizedByUserId = table.Column<int>(type: "integer", nullable: true),
                    CashShiftId = table.Column<int>(type: "integer", nullable: true),
                    IdempotencyKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    PrimaryCurrencyCode = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    SecondaryCurrencyCode = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: true),
                    MonetaryMode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SalesReturns", x => x.Id);
                    table.CheckConstraint("CK_SalesReturns_CreditNoteNonNegative", "\"CreditNoteGeneratedBsS\" >= 0");
                    table.CheckConstraint("CK_SalesReturns_TotalReturnedNonNegative", "\"TotalReturnedBsS\" >= 0");
                    table.ForeignKey(
                        name: "FK_SalesReturns_CashDrawerSessions_CashShiftId",
                        column: x => x.CashShiftId,
                        principalTable: "CashDrawerSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SalesReturns_CustomerCreditLots_CreditLotId",
                        column: x => x.CreditLotId,
                        principalTable: "CustomerCreditLots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SalesReturns_Customers_CustomerId",
                        column: x => x.CustomerId,
                        principalTable: "Customers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SalesReturns_Receivables_ReceivableId",
                        column: x => x.ReceivableId,
                        principalTable: "Receivables",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SalesReturns_Sales_ExchangeOrderId",
                        column: x => x.ExchangeOrderId,
                        principalTable: "Sales",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SalesReturns_Sales_OriginalOrderId",
                        column: x => x.OriginalOrderId,
                        principalTable: "Sales",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SalesReturns_Users_AuthorizedByUserId",
                        column: x => x.AuthorizedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SalesReturns_Users_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SalesReturnItems",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SalesReturnId = table.Column<int>(type: "integer", nullable: false),
                    OriginalOrderItemId = table.Column<int>(type: "integer", nullable: false),
                    ProductId = table.Column<int>(type: "integer", nullable: false),
                    ProductName = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    GoodConditionQty = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    DamagedMermaQty = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    CustodyReleasedQty = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    OriginalUnitPriceBsS = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    OriginalUnitPriceUsd = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    UnitCostAtSale = table.Column<decimal>(type: "numeric(18,4)", nullable: true),
                    UnitCostLocalAtSale = table.Column<decimal>(type: "numeric(18,4)", nullable: true),
                    LineTotalBsS = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    LineTotalUsd = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    KardexReturnMovementId = table.Column<int>(type: "integer", nullable: true),
                    KardexMermaMovementId = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SalesReturnItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SalesReturnItems_SaleItems_OriginalOrderItemId",
                        column: x => x.OriginalOrderItemId,
                        principalTable: "SaleItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SalesReturnItems_SalesReturns_SalesReturnId",
                        column: x => x.SalesReturnId,
                        principalTable: "SalesReturns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SalePayments_SalesReturnId",
                table: "SalePayments",
                column: "SalesReturnId");

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturnItems_OriginalOrderItemId",
                table: "SalesReturnItems",
                column: "OriginalOrderItemId");

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturnItems_SalesReturnId",
                table: "SalesReturnItems",
                column: "SalesReturnId");

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturns_AuthorizedByUserId",
                table: "SalesReturns",
                column: "AuthorizedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturns_CashShiftId",
                table: "SalesReturns",
                column: "CashShiftId");

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturns_CreatedAtUtc",
                table: "SalesReturns",
                column: "CreatedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturns_CreatedByUserId",
                table: "SalesReturns",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturns_CreditLotId",
                table: "SalesReturns",
                column: "CreditLotId");

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturns_CustomerId",
                table: "SalesReturns",
                column: "CustomerId");

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturns_ExchangeOrderId",
                table: "SalesReturns",
                column: "ExchangeOrderId");

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturns_IdempotencyKey",
                table: "SalesReturns",
                column: "IdempotencyKey",
                unique: true,
                filter: "\"IdempotencyKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturns_OriginalOrderId",
                table: "SalesReturns",
                column: "OriginalOrderId");

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturns_ReceivableId",
                table: "SalesReturns",
                column: "ReceivableId");

            migrationBuilder.CreateIndex(
                name: "IX_SalesReturns_ReturnNumber",
                table: "SalesReturns",
                column: "ReturnNumber",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_SalePayments_SalesReturns",
                table: "SalePayments",
                column: "SalesReturnId",
                principalTable: "SalesReturns",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_SalePayments_SalesReturns",
                table: "SalePayments");

            migrationBuilder.DropTable(
                name: "SalesReturnItems");

            migrationBuilder.DropTable(
                name: "SalesReturns");

            migrationBuilder.DropIndex(
                name: "IX_SalePayments_SalesReturnId",
                table: "SalePayments");

            migrationBuilder.DropColumn(
                name: "SalesReturnId",
                table: "SalePayments");

            migrationBuilder.DropColumn(
                name: "ReturnedFromCustodyQuantity",
                table: "SaleItems");
        }
    }
}
