using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sales.Module.Migrations
{
    /// <inheritdoc />
    public partial class AddUserClosePermissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "CanCloseCashDrawer",
                table: "Users",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "CanCloseDailySales",
                table: "Users",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // Model A (S3): every existing non-Admin user starts without close permissions;
            // only Admin rows (Role = 3, UserRole.Admin) are backfilled to true. The Role
            // column is an integer enum, so the backfill compares the numeric value.
            migrationBuilder.Sql(
                "UPDATE \"Users\" SET \"CanCloseCashDrawer\" = TRUE, \"CanCloseDailySales\" = TRUE WHERE \"Role\" = 3;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CanCloseCashDrawer",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "CanCloseDailySales",
                table: "Users");
        }
    }
}
