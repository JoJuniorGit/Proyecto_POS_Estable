using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Inventory.Module.Migrations
{
    /// <inheritdoc />
    public partial class NormalizeProductSkuCaseInsensitive : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The old case-sensitive unique index must go first: normalizing two rows to the
            // same value while it exists would fail. Replaced by the functional unique index
            // created at the end of this migration.
            migrationBuilder.DropIndex(
                name: "IX_Products_SKU",
                table: "Products");

            // Normalize every stored SKU and resolve previous case-insensitive collisions.
            // The lowest Id of each group keeps the canonical SKU; the rest are suffixed with
            // -DUP-{Id} so production data never blocks the migration.
            migrationBuilder.Sql(
                """
                UPDATE "Products" SET "SKU" = upper(btrim("SKU"));

                DO $$
                DECLARE
                    dup RECORD;
                    suffix text;
                    candidate text;
                BEGIN
                    LOOP
                        SELECT "Id", "SKU"
                        INTO dup
                        FROM (
                            SELECT "Id", "SKU",
                                   row_number() OVER (PARTITION BY "SKU" ORDER BY "IsDeleted", "Id") AS rn
                            FROM "Products"
                        ) ranked
                        WHERE rn > 1
                        ORDER BY "Id"
                        LIMIT 1;

                        EXIT WHEN NOT FOUND;

                        suffix := '-DUP-' || dup."Id";
                        candidate := left(dup."SKU", 50 - length(suffix)) || suffix;

                        WHILE EXISTS (SELECT 1 FROM "Products" WHERE "SKU" = candidate AND "Id" <> dup."Id") LOOP
                            suffix := suffix || '-X';
                            candidate := left(dup."SKU", 50 - length(suffix)) || suffix;
                        END LOOP;

                        UPDATE "Products" SET "SKU" = candidate WHERE "Id" = dup."Id";
                    END LOOP;
                END $$;
                """);

            // Plain lookup index (the model declares this one). Equality reads keep using it.
            migrationBuilder.CreateIndex(
                name: "IX_Products_SKU",
                table: "Products",
                column: "SKU");

            // Case-insensitive uniqueness. EF/Npgsql cannot model expression indexes, so this
            // is raw SQL and intentionally absent from the model snapshot.
            migrationBuilder.Sql(
                """
                CREATE UNIQUE INDEX "IX_Products_SKU_Normalized"
                ON "Products" (upper(btrim("SKU")))
                WHERE "IsDeleted" = false;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX IF EXISTS \"IX_Products_SKU_Normalized\";");

            migrationBuilder.DropIndex(
                name: "IX_Products_SKU",
                table: "Products");

            migrationBuilder.CreateIndex(
                name: "IX_Products_SKU",
                table: "Products",
                column: "SKU",
                unique: true,
                filter: "\"IsDeleted\" = false");
        }
    }
}
