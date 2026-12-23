using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The product code of a PTT AVM family the panel opened itself whose product link was made without one (live 21 Dec 2026: five
// links, 137 variants, whose stock and price changes were never sent). A listing read fills it only when three records agree:
// PTT AVM lists the link's own product id under a barcode, and a create request of this card that succeeded named that same
// barcode with variants. A link that has a code is never touched, and nothing is sent: the next price and stock pass finds the
// product by its code. A product without variants goes by its variant's own barcode and needs no code.
internal static class PttAvmCreatedProductCodes
{
    public static async Task<int> FillAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyList<RemoteCatalogProduct> page, CancellationToken cancellationToken)
    {
        var listed = page.Where(product => !string.IsNullOrWhiteSpace(product.ExternalProductId) && !string.IsNullOrWhiteSpace(product.ProductMainId))
            .GroupBy(product => product.ExternalProductId, StringComparer.Ordinal)
            .Where(group => group.Select(product => product.ProductMainId!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
            .ToDictionary(group => group.Key, group => group.First().ProductMainId!.Trim(), StringComparer.Ordinal);
        if (listed.Count == 0) return 0;
        var ids = listed.Keys.ToArray();
        var links = await db.MarketplaceProductLinks
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && (x.ExternalCode == null || x.ExternalCode == "") && ids.Contains(x.ExternalId))
            .ToListAsync(cancellationToken);
        var filled = 0;
        foreach (var link in links)
        {
            var product = link.ProductId.ToString("D");
            var payloads = await db.IntegrationJobs.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductCreate
                    && x.Status == JobStatus.Succeeded && x.PayloadJson.Contains(product))
                .OrderByDescending(x => x.CreatedAt).Select(x => x.PayloadJson).Take(20).ToListAsync(cancellationToken);
            if (payloads.Select(json => SentFamilyCode(json, link.ProductId)).FirstOrDefault(code => code is not null) is not { } sent
                || !string.Equals(sent, listed[link.ExternalId], StringComparison.OrdinalIgnoreCase)) continue;
            link.ExternalCode = sent;
            link.BumpVersion();
            filled++;
        }
        if (filled > 0) await db.SaveChangesAsync(cancellationToken);
        return filled;
    }

    // The parent barcode a create request of this card named, when it sent a product with variants.
    private static string? SentFamilyCode(string jobPayload, Guid productId)
    {
        try
        {
            return JsonSerializer.Deserialize<ProductPublicationJobPayload>(jobPayload, JsonOptions) is { } payload && payload.ProductId == productId
                && !string.IsNullOrWhiteSpace(payload.PayloadJson)
                && PttAvmProductPayloadRules.Read(payload.PayloadJson, out _) is { Variants.Count: > 0 } family && !string.IsNullOrWhiteSpace(family.Barcode)
                ? family.Barcode.Trim() : null;
        }
        catch (JsonException) { return null; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
}
