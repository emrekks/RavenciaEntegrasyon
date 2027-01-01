using System.Data;
using System.Data.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The product editor's Hepsiburada and Shopify codes: the list of each variant's codes and the save of typed ones.
// DI builds one a scope (AddCatalogClasses) over the scope's DbContext and clock; the facade hands it the ICatalogService marketplace code members.
internal sealed class ProductMarketplaceCodesService(AppDbContext db, TimeProvider timeProvider)
{
    // Hepsiburada and Shopify address a variant by their own code (hbSku, variant id); the product editor shows
    // them for every variant of the colour family it edits.
    private static readonly string[] MarketplaceCodePlatforms = [PlatformCodes.Hepsiburada, PlatformCodes.Shopify];

    // Shopify's variant id as a number, from the id itself, its gid or an admin link ending in /variants/{id}.
    private static readonly System.Text.RegularExpressions.Regex ShopifyVariantId = new(@"^(?:gid://shopify/ProductVariant/|.*/variants/)?(\d{1,20})(?:[/?#].*)?$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));

    public async Task<ServiceResult<ProductMarketplaceCodesView>> GetProductMarketplaceCodesAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var product = await CatalogQueries.VisibleProducts(db, tenantId).SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (product is null) return CatalogResults.NotFound<ProductMarketplaceCodesView>();
        var modelCode = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == id && x.ModelCode != null && x.ModelCode != "")
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id).Select(x => x.ModelCode).FirstOrDefaultAsync(cancellationToken);
        var familyProductIds = await CatalogQueries.VisibleFamilyProductIdsAsync(db, tenantId, product.BrandId, modelCode?.Trim(), cancellationToken, product.FamilyId);
        if (!familyProductIds.Contains(id)) familyProductIds.Add(id);
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && familyProductIds.Contains(x.ProductId))
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id).Select(x => new { x.Id, x.Sku, x.Barcode }).ToListAsync(cancellationToken);
        var connections = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && MarketplaceCodePlatforms.Contains(x.PlatformCode) && (x.Status == "ACTIVE" || x.Status == "VERIFIED"))
            .OrderBy(x => x.PlatformCode).ThenBy(x => x.DisplayName)
            .Select(x => new MarketplaceCodeConnectionView(x.Id, x.PlatformCode, x.DisplayName)).ToListAsync(cancellationToken);
        var variantIds = variants.Select(x => x.Id).ToArray();
        var connectionIds = connections.Select(x => x.ConnectionId).ToArray();
        var links = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId) && connectionIds.Contains(x.ConnectionId))
            .Select(x => new { x.VariantId, Code = new VariantMarketplaceCodeView(x.ConnectionId, x.ExternalId, x.ExternalBarcode, x.ExternalSku, x.LastSeenAt, x.HealthStatus, x.HealthReason) })
            .ToListAsync(cancellationToken);
        var codesByVariant = links.GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => (IReadOnlyList<VariantMarketplaceCodeView>)group.Select(x => x.Code).ToList());
        return ServiceResult<ProductMarketplaceCodesView>.Ok(new(connections,
            variants.Select(x => new VariantMarketplaceCodesView(x.Id, x.Sku, x.Barcode, codesByVariant.GetValueOrDefault(x.Id) ?? [])).ToList()));
    }

    private const int MaxMarketplaceCodeChanges = 1000;

    // Codes typed in the product editor. A code links the variant on that Hepsiburada (hbSku) or Shopify (variant id)
    // connection, an empty one removes the link. The marketplace's barcode and stock code described the previous code,
    // so a changed link starts without them and the next product import reads them; until then price and stock skip it.
    public async Task<ServiceResult<ProductMarketplaceCodesView>> UpdateProductMarketplaceCodesAsync(Guid tenantId, Guid id, UpdateMarketplaceCodesCommand command, CancellationToken cancellationToken)
    {
        var current = await GetProductMarketplaceCodesAsync(tenantId, id, cancellationToken);
        if (!current.Succeeded) return current;
        var changes = command.Codes ?? [];
        if (changes.Count == 0) return CatalogResults.Invalid<ProductMarketplaceCodesView>("codes", "Kaydedilecek kod yok.");
        if (changes.Count > MaxMarketplaceCodeChanges) return CatalogResults.Invalid<ProductMarketplaceCodesView>("codes", $"Tek seferde en fazla {MaxMarketplaceCodeChanges} kod kaydedilebilir.");
        var variants = current.Value!.Variants.ToDictionary(x => x.VariantId);
        var connections = current.Value.Connections.ToDictionary(x => x.ConnectionId);
        var wanted = new Dictionary<(Guid VariantId, Guid ConnectionId), string?>();
        foreach (var change in changes)
        {
            var field = MarketplaceCodeField(change.VariantId, change.ConnectionId);
            if (!variants.ContainsKey(change.VariantId) || !connections.TryGetValue(change.ConnectionId, out var connection))
                return CatalogResults.Invalid<ProductMarketplaceCodesView>(field, "Varyant veya bağlantı bu ürüne ait değil; pencereyi yenileyin.");
            var code = MarketplaceCode(connection.PlatformCode, change.Code, out var error);
            if (error is not null) return CatalogResults.Invalid<ProductMarketplaceCodesView>(field, error);
            if (!wanted.TryAdd((change.VariantId, change.ConnectionId), code)) return CatalogResults.Invalid<ProductMarketplaceCodesView>(field, "Aynı varyantın kodu iki kez gönderildi.");
        }
        // One code links one variant on a connection.
        if (wanted.Where(x => x.Value is not null).GroupBy(x => (x.Key.ConnectionId, x.Value)).FirstOrDefault(group => group.Count() > 1) is { } repeated)
            return CatalogResults.Invalid<ProductMarketplaceCodesView>(MarketplaceCodeField(repeated.Last().Key.VariantId, repeated.Key.ConnectionId), $"'{repeated.Key.Value}' kodu birden fazla varyanta yazıldı.");

        var variantIds = wanted.Keys.Select(x => x.VariantId).Distinct().ToArray();
        var connectionIds = wanted.Keys.Select(x => x.ConnectionId).Distinct().ToArray();
        var codes = wanted.Values.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var links = await db.MarketplaceVariantLinks
            .Where(x => x.TenantId == tenantId && connectionIds.Contains(x.ConnectionId) && (variantIds.Contains(x.VariantId) || codes.Contains(x.ExternalId)))
            .ToListAsync(cancellationToken);
        // A code another variant holds and keeps is refused; one that variant gives up in this same save may move.
        foreach (var ((variantId, connectionId), code) in wanted)
        {
            if (code is null || links.FirstOrDefault(x => x.ConnectionId == connectionId && x.VariantId != variantId && string.Equals(x.ExternalId, code, StringComparison.Ordinal)) is not { } holder) continue;
            if (wanted.TryGetValue((holder.VariantId, connectionId), out var holderCode) && !string.Equals(holderCode, code, StringComparison.Ordinal)) continue;
            var holderSku = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == holder.VariantId).Select(x => x.Sku).FirstOrDefaultAsync(cancellationToken);
            var message = $"'{code}' kodu {(holderSku is null ? "başka bir varyanta" : $"{holderSku} stok kodlu varyanta")} bağlı.";
            return ServiceResult<ProductMarketplaceCodesView>.Fail("MARKETPLACE_CODE_IN_USE", message, 409, new Dictionary<string, string[]> { [MarketplaceCodeField(variantId, connectionId)] = [message] });
        }
        // Changed and removed links go first, so two variants swapping codes never meet the unique index half done.
        var added = new List<MarketplaceVariantLink>();
        var readdressed = new HashSet<(Guid TenantId, Guid ConnectionId, Guid VariantId)>();
        foreach (var ((variantId, connectionId), code) in wanted)
        {
            var existing = links.FirstOrDefault(x => x.ConnectionId == connectionId && x.VariantId == variantId);
            if (existing is not null && string.Equals(existing.ExternalId, code, StringComparison.Ordinal))
            {
                // The same code saved again over a link the owner removed (UNLINKED) links it again, unverified.
                if (existing.HealthStatus == MarketplaceVariantLinkHealth.Unlinked)
                {
                    existing.HealthStatus = MarketplaceVariantLinkHealth.Unverified;
                    existing.HealthReason = null;
                    existing.HealthChangedAt = timeProvider.GetUtcNow();
                    existing.BumpVersion();
                }
                continue;
            }
            // K-3: what was sent went to the old code (or, without a link, the fallback code); the new one gets it again.
            readdressed.Add((tenantId, connectionId, variantId));
            if (existing is not null) db.MarketplaceVariantLinks.Remove(existing);
            // A typed code is unverified until an import reads it; the change time keeps a scan or push that began
            // before it from judging the new code.
            if (code is not null) added.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, VariantId = variantId, ExternalId = code, HealthStatus = MarketplaceVariantLinkHealth.Unverified, HealthChangedAt = timeProvider.GetUtcNow(), Version = 1 });
        }
        if (readdressed.Count > 0)
        {
            foreach (var offer in await ChannelOfferSendMarks.Candidates(db, readdressed).ToListAsync(cancellationToken))
                if (readdressed.Contains((offer.TenantId, offer.ConnectionId, offer.VariantId))) ChannelOfferSendMarks.Reset(offer);
            // The last known marketplace values were the old listing's: the variant's new code knows none yet.
            var readdressedVariants = readdressed.Select(x => x.VariantId).Distinct().ToArray();
            var knownValues = await db.MarketplaceKnownListingValues.Where(x => x.TenantId == tenantId && readdressedVariants.Contains(x.VariantId)).ToListAsync(cancellationToken);
            db.MarketplaceKnownListingValues.RemoveRange(knownValues.Where(x => readdressed.Contains((x.TenantId, x.ConnectionId, x.VariantId))));
        }
        // ARC-002 F5a: the K-3 rule of the links removed above, right before the save that removes them (the save only checks it).
        await ChannelOfferSendMarks.SettleAsync(db, cancellationToken);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            db.MarketplaceVariantLinks.AddRange(added);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            return CatalogResults.Conflict<ProductMarketplaceCodesView>("MARKETPLACE_CODES_CHANGED", "Kodlar bu sırada başka bir işlemde (örneğin ürün çekimi) değişti; pencereyi yenileyip yeniden kaydedin.");
        }
        // A typed code ties its listing, so the listing leaves "Eşleşmeyen Ürün" now; what a failure here leaves, the daily pass closes.
        try { if (added.Count > 0) await UnmatchedListings.CloseTiedAsync(db, tenantId, timeProvider.GetUtcNow(), cancellationToken); }
        catch (DbException) { }
        return await GetProductMarketplaceCodesAsync(tenantId, id, cancellationToken);
    }

    internal static string MarketplaceCodeField(Guid variantId, Guid connectionId) => $"{variantId:D}:{connectionId:D}";

    // Hepsiburada's hbSku in capitals (no spaces); Shopify's variant id as a number. Empty means no link.
    internal static string? MarketplaceCode(string platformCode, string? value, out string? error)
    {
        error = null;
        var code = value?.Trim();
        if (string.IsNullOrEmpty(code)) return null;
        if (platformCode == PlatformCodes.Shopify)
        {
            if (ShopifyVariantId.Match(code) is { Success: true } match) return match.Groups[1].Value;
            error = "Shopify Variant ID yalnız rakamlardan oluşur (örneğin 44026663600212).";
            return null;
        }
        if (code.Length > 160 || code.Any(char.IsWhiteSpace))
        {
            error = "Kod boşluk içeremez ve en fazla 160 karakter olabilir.";
            return null;
        }
        // Hepsiburada writes its codes in capitals and every read compares them as written: "hbcv…" would never meet its listing.
        return code.ToUpperInvariant();
    }
}
