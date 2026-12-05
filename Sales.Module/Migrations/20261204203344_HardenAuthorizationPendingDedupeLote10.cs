using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sales.Module.Migrations
{
    /// <inheritdoc />
    public partial class HardenAuthorizationPendingDedupeLote10 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Lote 10 (S11): NULLS NOT DISTINCT (PostgreSQL 15+) cierra la carrera del dedupe
            // para acciones sin venta (SaleId NULL). xmin de Users es pseudo-columna: solo se
            // registra en el snapshot, no requiere DDL.
            migrationBuilder.Sql("DROP INDEX IF EXISTS \"IX_AuthorizationRequests_PendingDedupe\";");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX \"IX_AuthorizationRequests_PendingDedupe\" " +
                "ON \"AuthorizationRequests\" (\"RequestedByUserId\", \"SaleId\", \"ActionType\") " +
                "NULLS NOT DISTINCT WHERE \"Status\" = 0;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX IF EXISTS \"IX_AuthorizationRequests_PendingDedupe\";");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX \"IX_AuthorizationRequests_PendingDedupe\" " +
                "ON \"AuthorizationRequests\" (\"RequestedByUserId\", \"SaleId\", \"ActionType\") " +
                "WHERE \"Status\" = 0;");
        }
    }
}
