using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// L52-R1: the panel variant a "Diğer" issue is about, read from its key, so Sorunlar can show the sizes of one product as one row
// for these older records too. The writers keep a record per size:
//   product-web-color-mapping / product-web-color-value / product-attribute-value:{product}:{variant}:…
//   product-mapping-unmatched:{connection}:{variant:N} (PttAVM), product-sync-model-code-conflict:{connection}:{variant:N}
//   price-inventory:{connection}:{code}:{reason}, whose code is the variant's barcode or stock code
// An issue whose key names none, or a code more than one variant holds, keeps its own row as before.
internal static class OtherIssueVariants
{
    // Code: what the record's sentence calls the variant (null: its stock code).
    public sealed record Named(Guid VariantId, string? Code);

    private static readonly string[] VariantAtThree =
        [WebColorIssues.MappingPrefix, WebColorIssues.ValuePrefix, "product-attribute-value:", OrphanedOperationalIssues.Unmatched, "product-sync-model-code-conflict:"];

    private const string PriceStock = "price-inventory:";

    public static async Task<Dictionary<Guid, Named>> ReadAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<OperationalIssue> issues, CancellationToken cancellationToken)
    {
        var found = new Dictionary<Guid, Named>();
        var coded = new List<(Guid IssueId, string Code)>();
        foreach (var issue in issues.Where(x => x.Kind is null))
        {
            var parts = issue.DedupeKey.Split(':');
            if (parts.Length < 3) continue;
            if (VariantAtThree.Any(prefix => issue.DedupeKey.StartsWith(prefix, StringComparison.Ordinal)))
            {
                if (Guid.TryParse(parts[2], out var variantId)) found[issue.Id] = new(variantId, null);
            }
            else if (parts.Length == 4 && issue.DedupeKey.StartsWith(PriceStock, StringComparison.Ordinal)) coded.Add((issue.Id, parts[2]));
        }
        if (coded.Count == 0) return found;
        var codes = coded.Select(x => x.Code).Distinct(StringComparer.Ordinal).ToArray();
        var holders = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && (x.Barcode != null && codes.Contains(x.Barcode) || codes.Contains(x.Sku)))
            .Select(x => new { x.Id, x.Barcode, x.Sku }).ToListAsync(cancellationToken);
        foreach (var (issueId, code) in coded)
            if (holders.Where(x => x.Barcode == code || x.Sku == code).ToList() is [var holder]) found[issueId] = new(holder.Id, code);
        return found;
    }
}
