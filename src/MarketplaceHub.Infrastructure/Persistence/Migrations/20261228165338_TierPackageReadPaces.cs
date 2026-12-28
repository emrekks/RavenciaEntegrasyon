using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TierPackageReadPaces : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The pace the packages start with, by package (owner, 28 Dec 2026): the smaller the package, the less its marketplaces are read. A read
            // without a row here keeps the application's default. A package he has already changed in Admin Paneli (its version is no longer the
            // first one) keeps what he saved. The version goes up, so a window opened before this cannot save the old pace over it.
            migrationBuilder.Sql("""
                WITH package AS (
                    UPDATE iam.packages SET "Version" = "Version" + 1
                    WHERE "Version" = 1 AND "Id" IN ('019b6500-0000-7000-8000-000000000001', '019b6500-0000-7000-8000-000000000002', '019b6500-0000-7000-8000-000000000003')
                    RETURNING "Id")
                INSERT INTO iam.package_cadences ("PackageId", "PlatformCode", "ResourceType", "IntervalSeconds")
                SELECT package."Id", platform.code, pace.read, pace.seconds
                FROM (VALUES
                    ('019b6500-0000-7000-8000-000000000001'::uuid, 'ORDERS', 480, ARRAY['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY']),
                    ('019b6500-0000-7000-8000-000000000001'::uuid, 'ORDER_LIFECYCLE', 900, ARRAY['HEPSIBURADA', 'PAZARAMA']),
                    ('019b6500-0000-7000-8000-000000000001'::uuid, 'ORDER_LIFECYCLE', 1800, ARRAY['PTTAVM']),
                    ('019b6500-0000-7000-8000-000000000001'::uuid, 'RETURNS', 1800, ARRAY['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY']),
                    ('019b6500-0000-7000-8000-000000000001'::uuid, 'QUESTIONS', 480, ARRAY['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA']),
                    ('019b6500-0000-7000-8000-000000000002'::uuid, 'ORDERS', 300, ARRAY['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY']),
                    ('019b6500-0000-7000-8000-000000000002'::uuid, 'ORDER_LIFECYCLE', 600, ARRAY['HEPSIBURADA', 'PAZARAMA']),
                    ('019b6500-0000-7000-8000-000000000002'::uuid, 'RETURNS', 1200, ARRAY['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY']),
                    ('019b6500-0000-7000-8000-000000000002'::uuid, 'QUESTIONS', 300, ARRAY['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA']),
                    ('019b6500-0000-7000-8000-000000000003'::uuid, 'ORDER_LIFECYCLE', 300, ARRAY['HEPSIBURADA', 'PAZARAMA'])
                ) AS pace (package_id, read, seconds, platforms)
                CROSS JOIN LATERAL unnest(pace.platforms) AS platform (code)
                JOIN package ON package."Id" = pace.package_id
                ON CONFLICT DO NOTHING;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The rows stay: the packages' paces are the owner's from now on, and the version before reads them as well.
        }
    }
}
