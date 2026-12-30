using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration(MigrationId)]
public sealed class PaceEveryPackageRead : Migration
{
    internal const string MigrationId = "20261230190000_PaceEveryPackageRead";

    // How often each package's workspaces are read, for every scheduled read (owner, 30 Dec 2026). He approved the whole table, so a value
    // saved before gives way, whatever the package's version. A read that keeps the application's default has no row: the order pass over the
    // last day (hourly on Trendyol and n11), Shopify's history scan, 90-day pass and invoice check, and in the third package Trendyol's return
    // pass over the last day and Hepsiburada's invoice check. The version goes up, so a window opened before this cannot save the old pace over
    // it. The installation's own workspace has no package and is not touched.
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        WITH package AS (
            UPDATE iam.packages SET "Version" = "Version" + 1, "UpdatedAt" = now()
            WHERE "Id" IN ('019b6500-0000-7000-8000-000000000001', '019b6500-0000-7000-8000-000000000002', '019b6500-0000-7000-8000-000000000003')
            RETURNING "Id")
        INSERT INTO iam.package_cadences ("PackageId", "PlatformCode", "ResourceType", "IntervalSeconds")
        SELECT package."Id", platform.code, pace.read, tier.seconds
        FROM (VALUES
            ('ORDERS', 480, 300, 180, ARRAY['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY']),
            ('ORDER_LIFECYCLE', 900, 600, 300, ARRAY['HEPSIBURADA', 'PAZARAMA']),
            ('ORDER_LIFECYCLE', 1800, 1200, 1200, ARRAY['PTTAVM']),
            ('ORDER_LIFECYCLE', 3600, 3600, 3600, ARRAY['TRENDYOL', 'SHOPIFY']),
            ('ORDER_RECOVERY', 3600, 3600, 3600, ARRAY['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM']),
            ('ORDER_CARGO_INFO', 3600, 3600, 3600, ARRAY['TRENDYOL']),
            ('ORDER_RECONCILE_SHORT', 3600, 3600, 3600, ARRAY['SHOPIFY']),
            ('ORDER_RECONCILE_DAILY', 259200, 172800, 172800, ARRAY['TRENDYOL', 'N11']),
            ('RETURNS', 1500, 1200, 900, ARRAY['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY']),
            ('RETURN_LIFECYCLE', 7200, 5400, 3600, ARRAY['TRENDYOL', 'HEPSIBURADA']),
            ('RETURN_RECONCILE_SHORT', 7200, 5400, NULL, ARRAY['TRENDYOL']),
            ('RETURN_RECONCILE_DAILY', 259200, 172800, 172800, ARRAY['TRENDYOL']),
            ('QUESTIONS', 900, 600, 300, ARRAY['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA']),
            ('ORDER_INVOICE_RECONCILIATION', 3600, 2700, 1800, ARRAY['TRENDYOL']),
            ('ORDER_INVOICE_RECONCILIATION', 3600, 2700, NULL, ARRAY['HEPSIBURADA']),
            ('FINANCE', 43200, 43200, 28800, ARRAY['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA']),
            ('REFERENCE_DATA', 259200, 259200, 259200, ARRAY['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM'])
        ) AS pace (read, small, medium, large, platforms)
        CROSS JOIN LATERAL (VALUES
            ('019b6500-0000-7000-8000-000000000001'::uuid, pace.small),
            ('019b6500-0000-7000-8000-000000000002'::uuid, pace.medium),
            ('019b6500-0000-7000-8000-000000000003'::uuid, pace.large)
        ) AS tier (package_id, seconds)
        CROSS JOIN LATERAL unnest(pace.platforms) AS platform (code)
        JOIN package ON package."Id" = tier.package_id
        WHERE tier.seconds IS NOT NULL
        ON CONFLICT ("PackageId", "PlatformCode", "ResourceType") DO UPDATE SET "IntervalSeconds" = EXCLUDED."IntervalSeconds";
        """);

    // The rows stay: the packages' paces are the owner's, and the version before this one reads them as well.
    protected override void Down(MigrationBuilder migrationBuilder) { }
}
