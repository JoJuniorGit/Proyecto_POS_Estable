using Microsoft.EntityFrameworkCore.Migrations;
using System;

#nullable disable

namespace Sales.Module.Migrations
{
    /// <summary>
    /// Lote 11 (S2): el consumo del token es single-use e irreversible. El trigger BEFORE UPDATE
    /// solo permite transicionar "ConsumedAt" de NULL a un timestamp; cualquier intento de
    /// limpiarlo o modificarlo una vez consumido aborta la transaccion. La guarda por proveedor
    /// evita emitir PL/pgSQL en SQLite/tests (esos carriles crean el esquema con EnsureCreated).
    /// </summary>
    public partial class AddAuthorizationConsumedAtGuardLote11 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            if (!string.Equals(migrationBuilder.ActiveProvider, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION fn_authorization_requests_consumed_at_immutable()
                RETURNS trigger AS $$
                BEGIN
                    IF OLD."ConsumedAt" IS NOT NULL
                       AND NEW."ConsumedAt" IS DISTINCT FROM OLD."ConsumedAt" THEN
                        RAISE EXCEPTION 'AuthorizationRequests.ConsumedAt es inmutable una vez consumido (token single-use).';
                    END IF;
                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;
                """);

            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_authorization_requests_consumed_at_immutable ON \"AuthorizationRequests\";");
            migrationBuilder.Sql(
                """
                CREATE TRIGGER trg_authorization_requests_consumed_at_immutable
                BEFORE UPDATE ON "AuthorizationRequests"
                FOR EACH ROW
                EXECUTE FUNCTION fn_authorization_requests_consumed_at_immutable();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (!string.Equals(migrationBuilder.ActiveProvider, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_authorization_requests_consumed_at_immutable ON \"AuthorizationRequests\";");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS fn_authorization_requests_consumed_at_immutable();");
        }
    }
}
