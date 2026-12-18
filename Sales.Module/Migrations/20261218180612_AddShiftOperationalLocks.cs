using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Sales.Module.Migrations
{
    /// <inheritdoc />
    public partial class AddShiftOperationalLocks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CashLockedAtUtc",
                table: "CashDrawerSessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CashLockedByUserId",
                table: "CashDrawerSessions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsCashOperationsLocked",
                table: "CashDrawerSessions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsSalesLocked",
                table: "CashDrawerSessions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "SalesLockedAtUtc",
                table: "CashDrawerSessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SalesLockedByUserId",
                table: "CashDrawerSessions",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ShiftOperationalLockAudits",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    UserId = table.Column<int>(type: "integer", nullable: false),
                    UserName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    TimestampUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SessionId = table.Column<int>(type: "integer", nullable: false),
                    LockType = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Action = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShiftOperationalLockAudits", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ShiftOperationalLockAudits_LockType_Action",
                table: "ShiftOperationalLockAudits",
                columns: new[] { "LockType", "Action" });

            migrationBuilder.CreateIndex(
                name: "IX_ShiftOperationalLockAudits_SessionId_TimestampUtc",
                table: "ShiftOperationalLockAudits",
                columns: new[] { "SessionId", "TimestampUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ShiftOperationalLockAudits_TimestampUtc",
                table: "ShiftOperationalLockAudits",
                column: "TimestampUtc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ShiftOperationalLockAudits");

            migrationBuilder.DropColumn(
                name: "CashLockedAtUtc",
                table: "CashDrawerSessions");

            migrationBuilder.DropColumn(
                name: "CashLockedByUserId",
                table: "CashDrawerSessions");

            migrationBuilder.DropColumn(
                name: "IsCashOperationsLocked",
                table: "CashDrawerSessions");

            migrationBuilder.DropColumn(
                name: "IsSalesLocked",
                table: "CashDrawerSessions");

            migrationBuilder.DropColumn(
                name: "SalesLockedAtUtc",
                table: "CashDrawerSessions");

            migrationBuilder.DropColumn(
                name: "SalesLockedByUserId",
                table: "CashDrawerSessions");
        }
    }
}
