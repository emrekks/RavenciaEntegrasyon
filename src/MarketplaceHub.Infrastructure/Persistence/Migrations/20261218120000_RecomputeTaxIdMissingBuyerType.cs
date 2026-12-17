using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations;

// 18 Dec 2026: the buyer-kind rule changed twice (TrendyolEFaturamCanonicalPayload.ResolveBuyerType). A Hepsiburada buyer
// with the 11111111111 identity, a valid 11-digit tax number (a sole proprietor's TCKN) and a tax office is corporate,
// no longer unclear (order 4404029900: Hepsiburada's seller panel showed "Kurumsal Müşteri"); and a tax number that was
// sent but cannot be used (Hepsiburada's unclear tax details, or check digits that fail) is CorporateTaxIdUnclear, no
// longer CorporateTaxIdMissing ("Vergi No Yok"). Every order whose kind can change was stored CorporateTaxIdMissing, so
// as OrderBuyerTypes asks for a rule change only those are cleared, and OrderBuyerTypes.BackfillAsync (the maintenance
// pass at worker startup and every hour) stores the new rule's answer. Only the BuyerType column (no version bump, no
// snapshot or invoice touched). Live 18 Dec 2026 (read-only): one order in all is CorporateTaxIdMissing (4404029900,
// Hepsiburada), which becomes Corporate; no invoice exists for it. Rerunning it only clears the same rows again, which
// the next backfill fills in the same way.
[DbContext(typeof(AppDbContext))]
[Migration("20261218120000_RecomputeTaxIdMissingBuyerType")]
public sealed class RecomputeTaxIdMissingBuyerType : Migration
{
    internal const string Clear = """
        UPDATE sales.orders AS o
        SET "BuyerType" = NULL
        WHERE o."BuyerType" = 'CorporateTaxIdMissing'
        """;

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Clear);

    // The cleared kinds are recomputed by the backfill either way; nothing to restore.
    protected override void Down(MigrationBuilder migrationBuilder)
    {
    }
}
