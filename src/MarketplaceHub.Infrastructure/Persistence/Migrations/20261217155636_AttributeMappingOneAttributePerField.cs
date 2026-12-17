using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AttributeMappingOneAttributePerField : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // One panel attribute per marketplace field of a category (owner, 17 Dec 2026). Nothing is deleted or chosen here: two
            // attributes on one field stop the migration with the field named, and the owner decides which mapping stays (live had
            // none on 17 Dec 2026, read-only check).
            migrationBuilder.Sql("""
                DO $$
                DECLARE taken text;
                BEGIN
                    SELECT string_agg(format('%s / %s / %s', "ConnectionId", "ScopeExternalId", "ExternalId"), '; ' ORDER BY "ConnectionId", "ScopeExternalId", "ExternalId") INTO taken
                    FROM (SELECT "ConnectionId", "ScopeExternalId", "ExternalId" FROM catalog.attribute_mappings
                          GROUP BY "TenantId", "ConnectionId", "ScopeExternalId", "ExternalId" HAVING count(*) > 1) AS duplicates;
                    IF taken IS NOT NULL THEN
                        RAISE EXCEPTION 'UX_attribute_mappings_field: several panel attributes map one marketplace field (connection / category / field): %', taken;
                    END IF;
                END $$;
                """);

            // migration-lock-ok: catalog.attribute_mappings holds 686 rows (384 kB) on live (17 Dec 2026, read-only check); the plain unique
            // index builds in milliseconds under a SHARE lock (mapping writes wait, reads do not; lock_timeout 15 s, retried), in the same
            // transaction as the duplicate check, so a duplicate written between the two rolls the whole migration back.
            migrationBuilder.CreateIndex(
                name: "UX_attribute_mappings_field",
                schema: "catalog",
                table: "attribute_mappings",
                columns: new[] { "TenantId", "ConnectionId", "ScopeExternalId", "ExternalId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_attribute_mappings_field",
                schema: "catalog",
                table: "attribute_mappings");
        }
    }
}
