using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Inventory.Module.Migrations
{
    /// <inheritdoc />
    public partial class AddBackupExecutionLogs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BackupExecutionLogs",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    OperationType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    StartedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DurationMs = table.Column<long>(type: "bigint", nullable: true),
                    FileName = table.Column<string>(type: "character varying(260)", maxLength: 260, nullable: true),
                    FilePath = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    FileSizeBytes = table.Column<long>(type: "bigint", nullable: true),
                    Sha256Hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    BackupExecutionId = table.Column<int>(type: "integer", nullable: true),
                    VerifiedMigrationId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    VerifiedTableCountsJson = table.Column<string>(type: "text", nullable: true),
                    TriggerUserId = table.Column<int>(type: "integer", nullable: true),
                    ErrorSummary = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BackupExecutionLogs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BackupExecutionLogs_BackupExecutionLogs_BackupExecutionId",
                        column: x => x.BackupExecutionId,
                        principalTable: "BackupExecutionLogs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BackupExecutionLogs_BackupExecutionId",
                table: "BackupExecutionLogs",
                column: "BackupExecutionId");

            migrationBuilder.CreateIndex(
                name: "IX_BackupExecutionLogs_OperationType_Status_CompletedAtUtc",
                table: "BackupExecutionLogs",
                columns: new[] { "OperationType", "Status", "CompletedAtUtc" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "IX_BackupExecutionLogs_StartedAtUtc",
                table: "BackupExecutionLogs",
                column: "StartedAtUtc",
                descending: new bool[0]);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BackupExecutionLogs");
        }
    }
}
