using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    // KATALOG-14 D5 step C, first release (owner, 29 Nov 2026: "Yeniden yaz, sil"): the cards' copies of the model fields
    // (Description, CategoryId, VatRate, VatInclusion, WarrantyMonths, DeliveryDays) are no longer mapped; every writer gives
    // the value to the model (AppDbContext.GiveModelFields) and every reader reads the model (EffectiveCatalog). The model
    // snapshot no longer holds the columns, but they stay in the database for this release: the previous release may still
    // serve while this one migrates (docs/CI-CD-DEPLOY.md, "Migration kuralları"), and the drop is step C's second release.
    // Here only what the new code needs:
    // - "Description" (NOT NULL, no default) takes '' on an insert that names no value (this release's inserts name none);
    //   it stays NOT NULL, so the previous release still reads every row;
    // - the key products -> categories (and its index) goes: a card no longer holds a category, so a category delete must
    //   not be refused for an old copy (the previous release's resets still clear the column before deleting categories).
    // Down puts both back; the columns were never dropped, so nothing else is lost.
    /// <inheritdoc />
    public partial class ModelFieldCopiesUnmapped : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""ALTER TABLE catalog.products ALTER COLUMN "Description" SET DEFAULT ''""");

            migrationBuilder.DropForeignKey(
                name: "FK_products_categories_TenantId_CategoryId",
                schema: "catalog",
                table: "products");

            migrationBuilder.DropIndex(
                name: "IX_products_TenantId_CategoryId",
                schema: "catalog",
                table: "products");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // A card copy of a category deleted while the key was gone would refuse the key: such a copy is emptied first.
            migrationBuilder.Sql("""
                UPDATE catalog.products p SET "CategoryId" = NULL
                WHERE p."CategoryId" IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM catalog.categories c WHERE c."TenantId" = p."TenantId" AND c."Id" = p."CategoryId")
                """);

            migrationBuilder.CreateIndex(
                name: "IX_products_TenantId_CategoryId",
                schema: "catalog",
                table: "products",
                columns: new[] { "TenantId", "CategoryId" });

            migrationBuilder.AddForeignKey(
                name: "FK_products_categories_TenantId_CategoryId",
                schema: "catalog",
                table: "products",
                columns: new[] { "TenantId", "CategoryId" },
                principalSchema: "catalog",
                principalTable: "categories",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.Sql("""ALTER TABLE catalog.products ALTER COLUMN "Description" DROP DEFAULT""");
        }
    }
}
