using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddProductTags : Migration
    {
        // Ürün etiketleri (15 Dec 2026): two NEW, empty tables and their keys only (ProductTagConfiguration). No existing table,
        // column, index or row is changed and no row is written. The foreign keys to iam.tenants and catalog.product_models take
        // a short SHARE ROW EXCLUSIVE lock on those tables while the new table is created (no scan: the new table is empty).
        // Down drops the two tables (the links first); the tags the owner made are lost with them.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "product_tags",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    NameKey = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_product_tags", x => x.Id);
                    table.UniqueConstraint("AK_product_tags_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.ForeignKey(
                        name: "FK_product_tags_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "iam",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "product_model_tags",
                schema: "catalog",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ModelId = table.Column<Guid>(type: "uuid", nullable: false),
                    TagId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_product_model_tags", x => new { x.TenantId, x.ModelId, x.TagId });
                    table.ForeignKey(
                        name: "FK_product_model_tags_product_models_TenantId_ModelId",
                        columns: x => new { x.TenantId, x.ModelId },
                        principalSchema: "catalog",
                        principalTable: "product_models",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_product_model_tags_product_tags_TenantId_TagId",
                        columns: x => new { x.TenantId, x.TagId },
                        principalSchema: "catalog",
                        principalTable: "product_tags",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_product_model_tags_TenantId_TagId_ModelId",
                schema: "catalog",
                table: "product_model_tags",
                columns: new[] { "TenantId", "TagId", "ModelId" });

            migrationBuilder.CreateIndex(
                name: "IX_product_tags_TenantId_NameKey",
                schema: "catalog",
                table: "product_tags",
                columns: new[] { "TenantId", "NameKey" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "product_model_tags",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "product_tags",
                schema: "catalog");
        }
    }
}
