using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The model record's saved values (Faz 2, KATALOG-14 phase B): its shared fields and its category attributes (which are the
// model's, not the colour's), the editor's write-through and its read, and the deploy-time recompute of the models the editor
// has not saved. The links themselves are ProductModelLinks'.
public static class ProductModelSavedValues
{
    // Faz 2: the model's category attributes. The colour attributes (Renk, Web Color) stay each card's.
    private static async Task<HashSet<Guid>> ColorAttributeIdsAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid> attributeIds, CancellationToken cancellationToken)
    {
        if (attributeIds.Count == 0) return [];
        var ids = attributeIds.ToArray();
        return (await db.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.Id)).Select(x => new { x.Id, x.Name }).ToListAsync(cancellationToken))
            .Where(x => VariantOptionSignature.IsColorName(x.Name) || VariantOptionSignature.IsWebColorName(x.Name)).Select(x => x.Id).ToHashSet();
    }

    // The key the editor compares attribute sets by (numbers as 0.####: the database gives numeric(19,4)).
    internal static string AttributeKey(Guid attributeId, Guid? valueId, string? text, decimal? number, bool? flag) =>
        $"{attributeId:N}|{valueId:N}|{text?.Trim()}|{number?.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}|{flag}";

    private sealed record AttributeRow(Guid ProductId, Guid AttributeId, Guid? ValueId, string? TextValue, decimal? NumberValue, bool? BooleanValue, int SortOrder);

    // Replaces the model's attribute rows with the given set when it differs; returns whether it wrote. The editor's
    // write (savedAt given) stamps AttributesSavedAt; the deploy-time recompute (savedAt null) writes only a model the
    // editor has still not saved.
    // VERITABANI-DAGITIM-12: both lock the model row first, in one transaction with the rows they replace and the stamp,
    // so a recompute and an editor save of the same model take turns: a recompute that waited for a save finds the model
    // saved and leaves it, and a save that waited for a recompute replaces the recomputed rows. Before, the recompute
    // replaced the rows on the list it read at the start and could overwrite a set the editor saved meanwhile.
    // KATALOG-14 phase B (ProductModelValues): the cards' majority set, unless the record holds the owner's saved set
    // (HoldsSavedAttributes, checked by the caller); the stamp is left as it is.
    internal sealed record ModelAttributeRow(Guid AttributeId, Guid? ValueId, string? TextValue, decimal? NumberValue, bool? BooleanValue, int SortOrder);

    internal static Task<bool> ReplaceModelAttributesAsync(AppDbContext db, Guid tenantId, Guid modelId, IReadOnlyList<ModelAttributeRow> rows, CancellationToken cancellationToken) =>
        ReplaceModelAttributesAsync(db, tenantId, modelId, [.. rows.Select(x => new AttributeRow(Guid.Empty, x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue, x.SortOrder))], null, cancellationToken, onlyUnsaved: false);

    private static async Task<bool> ReplaceModelAttributesAsync(AppDbContext db, Guid tenantId, Guid modelId, IReadOnlyList<AttributeRow> rows, DateTimeOffset? savedAt, CancellationToken cancellationToken, bool onlyUnsaved = true)
    {
        rows = [.. rows.DistinctBy(x => (x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue))];
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var locked = savedAt is null && onlyUnsaved
            ? await db.Database.SqlQuery<int>($"""
                SELECT 1 AS "Value" FROM catalog.product_models
                WHERE "TenantId" = {tenantId} AND "Id" = {modelId} AND "AttributesSavedAt" IS NULL
                FOR UPDATE
                """).ToListAsync(cancellationToken)
            : await db.Database.SqlQuery<int>($"""
                SELECT 1 AS "Value" FROM catalog.product_models
                WHERE "TenantId" = {tenantId} AND "Id" = {modelId}
                FOR UPDATE
                """).ToListAsync(cancellationToken);
        if (savedAt is null && locked.Count == 0)
        {
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            return false;
        }
        var current = await db.ProductModelAttributes.AsNoTracking().Where(x => x.TenantId == tenantId && x.ModelId == modelId).ToListAsync(cancellationToken);
        var same = current.Select(x => AttributeKey(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue)).Order(StringComparer.Ordinal)
            .SequenceEqual(rows.Select(x => AttributeKey(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue)).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        if (!same)
        {
            // Delete and insert in the one transaction: a failed insert leaves the model's set as it was.
            await db.ProductModelAttributes.Where(x => x.TenantId == tenantId && x.ModelId == modelId).ExecuteDeleteAsync(cancellationToken);
            foreach (var row in rows)
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO catalog.product_model_attributes ("Id", "TenantId", "ModelId", "AttributeId", "ValueId", "TextValue", "NumberValue", "BooleanValue", "SortOrder")
                    VALUES ({Guid.CreateVersion7()}, {tenantId}, {modelId}, {row.AttributeId}, {row.ValueId}, {row.TextValue}, {row.NumberValue}, {row.BooleanValue}, {row.SortOrder})
                    ON CONFLICT DO NOTHING
                    """, cancellationToken);
        }
        if (savedAt is { } at)
            await db.ProductModels.Where(x => x.TenantId == tenantId && x.Id == modelId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AttributesSavedAt, at).SetProperty(x => x.UpdatedAt, at).SetProperty(x => x.Version, x => x.Version + 1), cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return !same;
    }

    // The editor saved the model's attributes to every card: the model takes the opened card's card-level set, less its
    // colour attributes (write-through, AttributesSavedAt).
    public static async Task WriteAttributesAsync(AppDbContext db, Guid tenantId, Guid productId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var modelId = await db.Products.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == productId).Select(x => x.FamilyId).SingleOrDefaultAsync(cancellationToken);
        if (modelId is not { } model) return;
        var rows = await db.ProductAttributeAssignments.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == productId && x.VariantId == null)
            .Select(x => new AttributeRow(x.ProductId, x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue, x.SortOrder)).ToListAsync(cancellationToken);
        var colors = await ColorAttributeIdsAsync(db, tenantId, [.. rows.Select(x => x.AttributeId).Distinct()], cancellationToken);
        await ReplaceModelAttributesAsync(db, tenantId, model, [.. rows.Where(x => !colors.Contains(x.AttributeId))], now, cancellationToken);
    }

    // Faz 2: the attributes of every model the editor has not saved them for yet (AttributesSavedAt null) are the set most
    // of its cards hold, the oldest card's on a tie (the editor's ModelAttributeCard rule), less the colour attributes.
    // Runs after the migrations (DatabaseMigrator); a model whose rows already agree is not written. Returns the count.
    public static async Task<int> RecomputeUnsavedAttributesAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var models = await db.ProductModels.AcrossTenants("ProductModel@ProductModelSavedValues.RecomputeUnsavedAttributesAsync").AsNoTracking()
            .Where(x => x.AttributesSavedAt == null).Select(x => new { x.Id, x.TenantId }).ToListAsync(cancellationToken);
        if (models.Count == 0) return 0;
        var written = 0;
        foreach (var tenant in models.GroupBy(x => x.TenantId))
        {
            var tenantId = tenant.Key;
            var modelIds = tenant.Select(x => x.Id).ToArray();
            var cards = await db.Products.AsNoTracking().Where(x => x.TenantId == tenantId && x.FamilyId != null && modelIds.Contains(x.FamilyId.Value))
                .Select(x => new { x.Id, FamilyId = x.FamilyId!.Value, x.CreatedAt }).ToListAsync(cancellationToken);
            var cardIds = cards.Select(x => x.Id).ToArray();
            var rows = (await db.ProductAttributeAssignments.AsNoTracking().Where(x => x.TenantId == tenantId && cardIds.Contains(x.ProductId) && x.VariantId == null)
                    .Select(x => new AttributeRow(x.ProductId, x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue, x.SortOrder)).ToListAsync(cancellationToken))
                .ToLookup(x => x.ProductId);
            var colors = await ColorAttributeIdsAsync(db, tenantId, [.. rows.SelectMany(x => x).Select(x => x.AttributeId).Distinct()], cancellationToken);
            foreach (var model in cards.GroupBy(x => x.FamilyId))
            {
                var ordered = model.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Select(x => rows[x.Id].Where(row => !colors.Contains(row.AttributeId)).ToList()).ToList();
                var keys = ordered.Select(set => string.Join(";", set.Select(x => AttributeKey(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue)).Order(StringComparer.Ordinal))).ToList();
                var chosen = ordered[ProductFamilySharedFields.ModelAttributeCard(keys)];
                // One model at a time: a model a save is writing is left for the next deploy, the rest go on.
                try
                {
                    if (await ReplaceModelAttributesAsync(db, tenantId, model.Key, chosen, null, cancellationToken)) written++;
                }
                catch (System.Data.Common.DbException) when (db.Database.CurrentTransaction is null) { }
            }
        }
        return written;
    }

    // The record holds the owner's saved category attributes: saved (AttributesSavedAt) after the last change of every card.
    internal static bool HoldsSavedAttributes(DateTimeOffset? attributesSavedAt, IEnumerable<DateTimeOffset> cardsUpdatedAt) =>
        attributesSavedAt is { } savedAt && cardsUpdatedAt.All(updatedAt => updatedAt <= savedAt);

    // Faz 2 (editor read): the model record's category attributes (without colour), when the editor saved them after the
    // last change of every card and the opened card still holds exactly that set; null otherwise (the cards' majority).
    public static async Task<IReadOnlyList<ProductModelAttribute>?> SavedAttributesAsync(AppDbContext db, Guid tenantId, Guid? familyId,
        IReadOnlyCollection<CatalogCard> cards,
        IReadOnlyCollection<(Guid AttributeId, Guid? ValueId, string? TextValue, decimal? NumberValue, bool? BooleanValue)> openedCardAttributes,
        CancellationToken cancellationToken)
    {
        if (familyId is not { } modelId || cards.Count == 0 || cards.Any(x => x.FamilyId != modelId)) return null;
        var savedAt = await db.ProductModels.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == modelId).Select(x => x.AttributesSavedAt).SingleOrDefaultAsync(cancellationToken);
        if (!HoldsSavedAttributes(savedAt, cards.Select(x => x.UpdatedAt))) return null;
        var rows = await db.ProductModelAttributes.AsNoTracking().Where(x => x.TenantId == tenantId && x.ModelId == modelId).OrderBy(x => x.SortOrder).ThenBy(x => x.Id).ToListAsync(cancellationToken);
        var colors = await ColorAttributeIdsAsync(db, tenantId, [.. openedCardAttributes.Select(x => x.AttributeId).Distinct()], cancellationToken);
        var opened = openedCardAttributes.Where(x => !colors.Contains(x.AttributeId)).Select(x => AttributeKey(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var model = rows.Select(x => AttributeKey(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return opened.SequenceEqual(model, StringComparer.Ordinal) ? rows : null;
    }

    // Faz 2 computed the fields of models the editor had not saved from their cards at every deploy. KATALOG-14 phase D5b:
    // the model is the source of its fields; nothing recomputes them from the cards any more (DatabaseMigrator still calls
    // this, so a rollback build is one method away). Returns 0.
    public static Task<int> RecomputeUnsavedFieldsAsync(AppDbContext db, CancellationToken cancellationToken) => Task.FromResult(0);

    // Faz 2 (editor read): the model record's shared fields for the editor, when they are the cards' current values: the
    // editor saved them (FieldsSavedAt) after the last change of every card of the family, every card is linked to this
    // model and the model's category is one a card holds. Null otherwise: the editor goes by the cards' majority
    // (ProductFamilySharedFields.ModelValues) as before. The name is given with the opened card's colour.
    public static async Task<ProductFamilySharedFields.ModelFields?> SavedFieldsAsync(AppDbContext db, Guid tenantId, Guid? familyId, IReadOnlyCollection<CatalogCard> cards, string? openedColor, CancellationToken cancellationToken)
    {
        if (familyId is not { } modelId || cards.Count == 0 || cards.Any(x => x.FamilyId != modelId)) return null;
        var model = await db.ProductModels.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == modelId, cancellationToken);
        if (model is null || !HoldsSavedFields(model, cards.Select(x => x.UpdatedAt))) return null;
        return new ProductFamilySharedFields.ModelFields(
            ProductFamilySharedFields.TitleFor(model.Title, model.TitleColor, openedColor), model.Description, model.BrandId, model.CategoryId,
            model.VatRate, model.VatInclusion, model.WarrantyMonths, model.DeliveryDays);
    }

    // The record holds the owner's saved fields (the editor shows them): the editor saved them (FieldsSavedAt) after the
    // last change of every card. ProductModelValues leaves such fields as they are, so the editor and the nightly scan never
    // take turns overwriting each other. KATALOG-14 D5 step B2a: no card copy is consulted (the category every card reads
    // is the record's own, EffectiveCatalog), so a stale copy never makes a saved record look unsaved.
    internal static bool HoldsSavedFields(ProductModel model, IEnumerable<DateTimeOffset> cardsUpdatedAt) =>
        model.FieldsSavedAt is { } savedAt && cardsUpdatedAt.All(updatedAt => updatedAt <= savedAt);

    // A product created in the editor is the model's first save there: its row order is the one the person gave
    // (ProductEditorReadService.SavedVariantOrder). A card that joined a model with other cards leaves that model as it is.
    public static Task MarkCreatedInEditorAsync(AppDbContext db, Guid tenantId, Guid productId, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.ProductModels.Where(x => x.TenantId == tenantId && x.FieldsSavedAt == null
                && db.Products.Any(card => card.TenantId == tenantId && card.Id == productId && card.FamilyId == x.Id)
                && !db.Products.Any(card => card.TenantId == tenantId && card.Id != productId && card.FamilyId == x.Id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.FieldsSavedAt, now), cancellationToken);

    // The editor saved the model's fields: the model record is marked as saved by the editor (FieldsSavedAt, the editor's
    // read of the record). KATALOG-14 D5 step B2b (review 1): the fields themselves are not written here. The save's own
    // transaction gave the model every field it changed, under the model row lock (ModelMirror, from ProductModelLinkCapture
    // .Capture); a field this save did not change is the model's already, and writing it again from the card here, after
    // the commit and outside the lock, could put back a value another save wrote meanwhile. The one value ModelMirror does
    // not carry is an emptied warranty (a draft saved with it emptied): it becomes the model's when this save emptied it and
    // all the model's cards are drafts (review, 16 Nov 2026), written under the model row lock.
    public static async Task WriteFieldsAsync(AppDbContext db, Guid tenantId, Guid productId, bool warrantyEmptied, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        await ProductModelLinkCapture.LockModelsOfCardsAsync(db, tenantId, [productId], [], cancellationToken);
        var familyId = await db.Products.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == productId).Select(x => x.FamilyId).SingleOrDefaultAsync(cancellationToken);
        if (familyId is null) return;
        var emptyWarranty = warrantyEmptied
            && !await db.Products.AnyAsync(x => x.TenantId == tenantId && x.FamilyId == familyId && x.Status != ProductStatus.Draft, cancellationToken);
        await db.ProductModels.Where(x => x.TenantId == tenantId && x.Id == familyId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.WarrantyMonths, x => emptyWarranty ? null : x.WarrantyMonths)
                .SetProperty(x => x.FieldsSavedAt, now).SetProperty(x => x.UpdatedAt, now).SetProperty(x => x.Version, x => x.Version + 1), cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }
}
