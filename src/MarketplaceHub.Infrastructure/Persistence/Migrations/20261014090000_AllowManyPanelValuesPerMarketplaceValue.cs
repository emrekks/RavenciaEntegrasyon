using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MarketplaceHub.Infrastructure.Persistence.Migrations;

/// <summary>
/// A marketplace value can now be fed by several panel values, so the uniqueness moves from the marketplace value alone
/// to the (panel value, marketplace value) pair. Existing rows are untouched.
/// </summary>
[DbContext(typeof(AppDbContext))]
[Migration("20261014090000_AllowManyPanelValuesPerMarketplaceValue")]
public sealed class AllowManyPanelValuesPerMarketplaceValue : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "UX_attribute_value_mappings_remote_scope",
            schema: "catalog",
            table: "attribute_value_mappings");

        migrationBuilder.CreateIndex(
            name: "UX_attribute_value_mappings_local_remote_scope",
            schema: "catalog",
            table: "attribute_value_mappings",
            columns: new[] { "TenantId", "ConnectionId", "ScopeExternalId", "LocalId", "ExternalId" },
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Several panel values on one marketplace value are the owner's mappings: with any in the table the way back stops
        // instead of deleting all but one of them.
        migrationBuilder.Sql(
            """
            DO $$
            DECLARE shared bigint;
            BEGIN
                SELECT count(*) INTO shared FROM (
                    SELECT 1 FROM catalog.attribute_value_mappings
                    GROUP BY "TenantId", "ConnectionId", "ScopeExternalId", "ExternalId"
                    HAVING count(*) > 1) AS several;
                IF shared > 0 THEN
                    RAISE EXCEPTION 'catalog.attribute_value_mappings holds % marketplace value(s) mapped by several panel values; the narrower index cannot come back without deleting mappings.', shared
                        USING HINT = 'Do not go back: fix forward (docs/RUNBOOK-GERI-ALMA.md).';
                END IF;
            END $$;
            """);

        migrationBuilder.DropIndex(
            name: "UX_attribute_value_mappings_local_remote_scope",
            schema: "catalog",
            table: "attribute_value_mappings");

        migrationBuilder.CreateIndex(
            name: "UX_attribute_value_mappings_remote_scope",
            schema: "catalog",
            table: "attribute_value_mappings",
            columns: new[] { "TenantId", "ConnectionId", "ScopeExternalId", "ExternalId" },
            unique: true);
    }
}
