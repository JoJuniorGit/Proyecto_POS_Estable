using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Sales.Module.Migrations
{
    /// <inheritdoc />
    public partial class AddManagementClaims : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ManagementClaimAudits",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ResourceType = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ResourceId = table.Column<int>(type: "integer", nullable: false),
                    EventType = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ActorUserId = table.Column<int>(type: "integer", nullable: false),
                    ActorUserName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    ActorTerminal = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    PreviousUserId = table.Column<int>(type: "integer", nullable: true),
                    PreviousUserName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    PreviousTerminal = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    Reason = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ManagementClaimAudits", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ManagementClaims",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ResourceType = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ResourceId = table.Column<int>(type: "integer", nullable: false),
                    ClaimToken = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    ClaimedByUserId = table.Column<int>(type: "integer", nullable: false),
                    ClaimedByUserName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    ClaimedByTerminal = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    ClaimAction = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ClaimedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastHeartbeatAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ManagementClaims", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ManagementClaimAudits_Resource_OccurredAt",
                table: "ManagementClaimAudits",
                columns: new[] { "ResourceType", "ResourceId", "OccurredAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ManagementClaims_ExpiresAtUtc",
                table: "ManagementClaims",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_ManagementClaims_ResourceType_ResourceId",
                table: "ManagementClaims",
                columns: new[] { "ResourceType", "ResourceId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ManagementClaims_UserId_SessionId",
                table: "ManagementClaims",
                columns: new[] { "ClaimedByUserId", "SessionId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ManagementClaimAudits");

            migrationBuilder.DropTable(
                name: "ManagementClaims");
        }
    }
}
