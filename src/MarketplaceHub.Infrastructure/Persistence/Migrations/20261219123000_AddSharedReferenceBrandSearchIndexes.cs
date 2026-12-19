using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSharedReferenceBrandSearchIndexes : Migration
    {
        // ARC-010 / PRF-005, phase 3: the brand picker's two search indexes on the shared store, as reference_items has them
        // (AddBrandReferenceSearchIndexes): a name prefix in byte order within a list, and a name fragment through trigrams
        // (pg_trgm is already installed by that migration). Additive. Plain CREATE INDEX, not CONCURRENTLY: the table is empty on
        // live (integration.shared_reference_items 0 rows on 19 Dec 2026; the copy was off until this release, whose code turns it on
        // only after migrate), so the build takes milliseconds and the write lock waits for nothing. The rows, and the index
        // growth (~300 MB with the key, Trendyol's 825k brands), arrive with the first reference reads after the deploy.
        // Down drops the two indexes (nothing but the brand picker with Reads on uses them). Running Up again on a filled table
        // builds them in about a minute, and the copy into the table waits for the build meanwhile.
        // migration-lock-ok: integration.shared_reference_items holds 0 rows on live (19 Dec 2026, read-only check) and the previous release never writes it (copy off); the plain build takes milliseconds.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_shared_reference_items_name_prefix",
                schema: "integration",
                table: "shared_reference_items",
                columns: new[] { "ListId", "NormalizedName" })
                .Annotation("Relational:Collation", new[] { null, "C" });

            migrationBuilder.CreateIndex(
                name: "IX_shared_reference_items_name_trigram",
                schema: "integration",
                table: "shared_reference_items",
                column: "NormalizedName")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_shared_reference_items_name_prefix",
                schema: "integration",
                table: "shared_reference_items");

            migrationBuilder.DropIndex(
                name: "IX_shared_reference_items_name_trigram",
                schema: "integration",
                table: "shared_reference_items");
        }
    }
}
