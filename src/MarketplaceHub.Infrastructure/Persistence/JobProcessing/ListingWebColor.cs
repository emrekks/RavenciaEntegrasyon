using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

using CategoryAttributeContext = MarketplaceHub.Infrastructure.Persistence.CatalogAttributeService.CategoryAttributeContext;
using LocalCategoryAttribute = MarketplaceHub.Infrastructure.Persistence.CatalogAttributeService.LocalCategoryAttribute;

namespace MarketplaceHub.Infrastructure.Persistence;

// The Web Color a listing states of itself (Trendyol's own field beside Renk). A colour name says nothing certain about it (two cards of
// one "Violet" can carry two Web Colors), so where the panel has no match for the colour, the card's own Web Color (the editor's manual
// choice, TrendyolWebColorValueId) takes what its listing says and no match of the colour is made. Only an empty field is filled, and only
// with a value the publication can send: a panel value with a verified match to that Web Color. Anything unclear leaves the warning.
internal sealed class ListingWebColor(AppDbContext db, TimeProvider timeProvider, CatalogAttributeService attributes, WebColorIssues issues)
{
    // An unchanged listing is not written again, so a card pulled before with a warning takes its Web Color here; a card without one costs
    // no query. The fill is not a panel edit: a link that had taken the card as it was still has.
    public async Task FillWarnedAsync(Guid tenantId, Guid connectionId, Product product, RemoteCatalogProduct listing, CategoryAttributeContext? context, CancellationToken cancellationToken)
    {
        if (context is null || product.TrendyolWebColorValueId is not null || !await issues.IsWarnedAsync(db, tenantId, product.Id, cancellationToken)) return;
        if (!await FillAsync(tenantId, connectionId, product, listing, context, listingIsWritten: false, cancellationToken)) return;
        var (version, now) = (product.Version, timeProvider.GetUtcNow());
        product.UpdatedAt = now;
        product.BumpVersion();
        foreach (var link in await db.MarketplaceProductLinks.Where(x => x.TenantId == tenantId && x.ProductId == product.Id && x.LastImportedProductVersion == version).ToListAsync(cancellationToken))
        {
            link.LastImportedProductVersion = product.Version;
            link.BumpVersion();
        }
        foreach (var variantId in await db.ProductVariants.Where(x => x.TenantId == tenantId && x.ProductId == product.Id).Select(x => x.Id).ToListAsync(cancellationToken))
            await issues.ResolveOfVariantAsync(db, tenantId, product.Id, variantId, now, cancellationToken);
    }

    // Whether the card took the Web Color its listing states. listingIsWritten: the listing's own variants take their colour from it now.
    public async Task<bool> FillAsync(Guid tenantId, Guid connectionId, Product product, RemoteCatalogProduct listing, CategoryAttributeContext? context, bool listingIsWritten, CancellationToken cancellationToken)
    {
        if (context is null || product.TrendyolWebColorValueId is not null) return false;
        if (SharedValue(listing, CatalogAttributeService.IsRealColorOptionKey) is not { } colour || SharedValue(listing, CatalogAttributeService.IsWebColorOptionKey) is not { } stated) return false;
        var webColor = context.Attributes.Values.FirstOrDefault(item => CatalogAttributeService.IsWebColorOptionKey(item.Remote.Name));
        if (webColor?.Values.FirstOrDefault(value => Same(value.Name, stated)) is not { } statedValue || !CatalogAttributeService.TryGetMappedAttribute(context.Attributes, "Renk", out var colourField)) return false;
        var panelColour = await attributes.ResolveMappedAttributeValue(tenantId, connectionId, context, colourField, colourField.Values.FirstOrDefault(value => Same(value.Name, colour)), colour, cancellationToken);
        if (panelColour is null || await attributes.ResolveWebColorExternalIdAsync(tenantId, connectionId, context, webColor, panelColour, cancellationToken) is not null) return false;
        if (await MatchedOnAnotherStoreAsync(tenantId, connectionId, context, webColor, panelColour.Id, cancellationToken)
            || !await IsOfOneColourAsync(tenantId, connectionId, product.Id, listing, colour, listingIsWritten, cancellationToken)) return false;
        if (await SendableValueAsync(tenantId, connectionId, context, webColor, statedValue, cancellationToken) is not { } value) return false;
        product.TrendyolWebColorValueId = value.Id;
        return true;
    }

    private static bool Same(string? left, string? right) => CatalogKeyNormalizer.SameKey(left, right, 320);

    // The one value every size of the listing gives for the field; a size without it, or with another one, leaves it unknown.
    private static string? SharedValue(RemoteCatalogProduct listing, Func<string, bool> isField)
    {
        var values = listing.Variants.Select(variant => variant.Options.FirstOrDefault(pair => isField(pair.Key)).Value).ToList();
        return values.Count > 0 && values.All(value => Same(value, values[0])) ? values[0].Trim() : null;
    }

    // The owner matched the colour on another store of the same category: the card's own Web Color would be sent there instead of it.
    private async Task<bool> MatchedOnAnotherStoreAsync(Guid tenantId, Guid connectionId, CategoryAttributeContext context, LocalCategoryAttribute webColor, Guid colourId, CancellationToken cancellationToken)
    {
        var scope = $"{context.ExternalCategoryId}/{webColor.Remote.ExternalId}";
        var stores = await db.AttributeValueMappings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId != connectionId && x.LocalId == colourId && x.ScopeExternalId == scope && x.Status == "VERIFIED")
            .Select(x => x.ConnectionId).Distinct().ToListAsync(cancellationToken);
        return stores.Count > 0 && await db.PlatformConnections.AnyAsync(store => store.TenantId == tenantId && stores.Contains(store.Id) && store.Status != ConnectionStatus.Deleted, cancellationToken);
    }

    // The card's Web Color goes to all its variants, so every other variant on the card must be of the listing's colour.
    private async Task<bool> IsOfOneColourAsync(Guid tenantId, Guid connectionId, Guid productId, RemoteCatalogProduct listing, string colour, bool listingIsWritten, CancellationToken cancellationToken)
    {
        var written = listingIsWritten ? listing.Variants.Select(variant => CatalogAttributeService.Short(variant.ExternalVariantId, 256)).ToArray() : [];
        var signatures = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProductId == productId
                && !db.MarketplaceVariantLinks.Any(link => link.TenantId == tenantId && link.ConnectionId == connectionId && link.VariantId == x.Id && written.Contains(link.ExternalId)))
            .Select(x => x.OptionSignature).ToListAsync(cancellationToken);
        return signatures.All(signature => Same(VariantOptionSignature.Parse(signature).FirstOrDefault(option => CatalogAttributeService.IsRealColorOptionKey(option.Key)).Value, colour));
    }

    // The panel value the publication sends as the stated Web Color (ProductPublicationComposer.AddManualWebColorAsync): of the attribute
    // the Web Color field is matched to, with a verified match to it in the current list. A name the panel lacks is opened with its exact
    // match; a value the owner removed comes back only with a pull that reopens, and a match the owner gave it is not changed.
    private async Task<AttributeValue?> SendableValueAsync(Guid tenantId, Guid connectionId, CategoryAttributeContext context, LocalCategoryAttribute webColor, ReferenceItem stated, CancellationToken cancellationToken)
    {
        var attributeId = webColor.Definition.Id;
        if (!db.AttributeMappings.Local.Any(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.LocalId == attributeId && x.ScopeExternalId == context.ExternalCategoryId
            && x.ExternalId == webColor.Remote.ExternalId && x.Status == "VERIFIED")) return null;
        var (key, keys) = (CatalogKeyNormalizer.Key(stated.Name, 320), CatalogKeyNormalizer.LookupKeys(stated.Name, 320));
        var value = db.AttributeValues.Local.FirstOrDefault(x => x.TenantId == tenantId && x.AttributeId == attributeId && Same(x.NormalizedValue, key))
            ?? await db.AttributeValues.Where(x => x.TenantId == tenantId && x.AttributeId == attributeId && keys.Contains(x.NormalizedValue))
                .OrderBy(x => x.NormalizedValue == key ? 0 : 1).ThenBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
        if (value is { IsActive: false } && !context.ReopensClosed) return null;
        if (value is null)
            db.AttributeValues.Add(value = new AttributeValue { Id = Guid.CreateVersion7(), TenantId = tenantId, AttributeId = attributeId, Value = CatalogAttributeService.Short(stated.Name, 320), NormalizedValue = key, Version = 1 });
        value.IsActive = true;
        await attributes.EnsureExactWebColorValueMappings(tenantId, connectionId, context, cancellationToken);
        var match = await attributes.NewestWebColorMappingAsync(tenantId, connectionId, context, webColor, value.Id, cancellationToken);
        return match is not null && match.SnapshotId == stated.SnapshotId && webColor.Values.Any(x => x.ExternalId == match.ExternalId && Same(x.Name, stated.Name)) ? value : null;
    }
}
