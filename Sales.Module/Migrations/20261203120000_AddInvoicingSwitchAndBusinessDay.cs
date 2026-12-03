using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sales.Module.Migrations
{
    /// <inheritdoc />
    public partial class AddInvoicingSwitchAndBusinessDay : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Se agrega nullable, se rellena con la fecha local de cada fila y recién entonces
            // se vuelve NOT NULL. El backfill conserva el historial actual (opción conservadora):
            // no se reinterpretan cierres ni ventas pasadas.
            migrationBuilder.AddColumn<DateOnly>(
                name: "BusinessDay",
                table: "Sales",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "BusinessDay",
                table: "DailyClosures",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "UsedCutoff",
                table: "DailyClosures",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.Sql(
                "UPDATE \"Sales\" SET \"BusinessDay\" = (\"Date\" AT TIME ZONE 'America/Caracas')::date;");

            migrationBuilder.Sql(
                "UPDATE \"DailyClosures\" SET \"BusinessDay\" = (\"ClosureDate\" AT TIME ZONE 'America/Caracas')::date;");

            migrationBuilder.AlterColumn<DateOnly>(
                name: "BusinessDay",
                table: "Sales",
                type: "date",
                nullable: false,
                oldClrType: typeof(DateOnly),
                oldType: "date",
                oldNullable: true);

            migrationBuilder.AlterColumn<DateOnly>(
                name: "BusinessDay",
                table: "DailyClosures",
                type: "date",
                nullable: false,
                oldClrType: typeof(DateOnly),
                oldType: "date",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_DailyClosures_BusinessDay",
                table: "DailyClosures",
                column: "BusinessDay");

            migrationBuilder.CreateIndex(
                name: "IX_Sales_BusinessDay_Date",
                table: "Sales",
                columns: new[] { "BusinessDay", "Date" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Sales_BusinessDay_Date",
                table: "Sales");

            migrationBuilder.DropIndex(
                name: "IX_DailyClosures_BusinessDay",
                table: "DailyClosures");

            migrationBuilder.DropColumn(
                name: "BusinessDay",
                table: "Sales");

            migrationBuilder.DropColumn(
                name: "BusinessDay",
                table: "DailyClosures");

            migrationBuilder.DropColumn(
                name: "UsedCutoff",
                table: "DailyClosures");
        }
    }
}
