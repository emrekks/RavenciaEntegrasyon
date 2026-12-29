using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Ürünler › Toplu İşlemler › Toplu Değer Ata (owner, 12.11.2026): one field (BulkProductFields) set to one value on the
// selected models. A model is one product whichever colour row was selected (ProductFamilySharedFields): a model-row
// field goes to every colour card of the model, desi to every variant, güvenlik stoğu to every marketplace offer of
// every variant (where the editor keeps it). Only that field is written and nothing else of the card is checked, so a
// card missing its prices still takes a desi. Each model is saved on its own: a model changed meanwhile by another save
// (the version check) is named and left, the rest go through. Nothing is sent to a marketplace; the changed cards' links
// are marked as holding local changes, as the editor's save does. Toplu Satışa Aç / Kapat (BulkSetStatusAsync) moves the
// same rows as Toplu Değer Ata's Satış Durumu. DI builds one a scope (AddCatalogClasses) over the scope's DbContext and clock and
// hands it the ICatalogService bulk edit members.
internal sealed class CatalogBulkEditService(AppDbContext db, TimeProvider timeProvider)
{
    public const string BulkFieldAuditAction = "PRODUCT_BULK_FIELD_SET";
    private const string ReasonHead = "Toplu Değer Ata: ";
    private const string OverwriteReasonHead = "Toplu Değer Ata (üzerine yazıldı): ";
    private const string BulkFieldChangedMeanwhile = "İşlem sırasında başka bir kayıtla değişti; yazılmadı. Sayfayı yenileyip tekrar deneyin.";
    private const string BulkFieldDraftLeft = "Taslak ürün kartı; satış durumu yalnız ürün düzenleme ekranından değişir.";

    public async Task<ServiceResult<BulkProductFieldResult>> BulkSetFieldAsync(Guid tenantId, BulkProductFieldCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null)
    {
        var ids = (command.ProductIds ?? []).Distinct().ToArray();
        if (ids.Length is 0 or > 500) return ServiceResult<BulkProductFieldResult>.Fail("BULK_PRODUCT_LIMIT", "Toplu işlemde 1-500 ürün seçilebilir.", 422);
        var parsed = BulkProductFields.Parse(command.Field, command.Value);
        if (parsed.Value is not { } value)
            return ServiceResult<BulkProductFieldResult>.Fail("VALIDATION_FAILED", parsed.Error!, 400, new Dictionary<string, string[]> { [parsed.ErrorField!] = [parsed.Error!] });

        var display = value.Display;
        if (value.Field == BulkProductFields.Brand)
        {
            var brandName = await db.Brands.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == value.Id && x.IsActive).Select(x => x.Name).FirstOrDefaultAsync(cancellationToken);
            if (brandName is null) return ServiceResult<BulkProductFieldResult>.Fail("BRAND_ACTIVE_REQUIRED", "Seçilen marka etkin değildir.", 422, new Dictionary<string, string[]> { ["value"] = ["Etkin marka seçin."] });
            display = brandName;
        }
        if (value.Field == BulkProductFields.Category)
        {
            var categoryPath = await db.Categories.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == value.Id && x.IsActive && x.IsLeaf).Select(x => x.Path).FirstOrDefaultAsync(cancellationToken);
            if (categoryPath is null) return ServiceResult<BulkProductFieldResult>
                .Fail("CATEGORY_LEAF_REQUIRED", "Yalnız etkin yaprak kategori seçilebilir.", 422, new Dictionary<string,
                    string[]>
                { ["value"] = ["Kategori etkin bir yaprak olmalıdır."] });
            display = categoryPath;
        }

        var selected = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && ids.Contains(x.Id))
            .Select(x => new BulkModelFamilies.Card(x.Id, x.BrandId, x.Title)).ToListAsync(cancellationToken);
        if (selected.Count != ids.Length) return ServiceResult<BulkProductFieldResult>.Fail("BULK_PRODUCT_NOT_FOUND", "Seçilen ürünlerden biri bulunamadı veya bu çalışma alanına ait değil.", 404);
        // A selected card's model is its brand's cards of its code (a model is its brand and its code, owner 17 Nov 2026).
        var families = await BulkModelFamilies.ResolveAsync(db, tenantId, selected, cancellationToken);

        var correlation = string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString("N") : correlationId;
        var reason = $"{ReasonHead}{BulkProductFields.Label(value.Field)} = {display}";
        int updated = 0, unchanged = 0, variantCount = 0, leftFilled = 0, overwritten = 0;
        var failures = new List<BulkProductFieldFailure>();
        var skipped = new List<RequiredFieldsSkippedProduct>();
        foreach (var family in families)
        {
            try
            {
                await using var place = value.Field == BulkProductFields.Status ? await TenantQuotas.HoldAsync(db, tenantId, TenantQuotaKind.Products, cancellationToken) : null;
                var outcome = await ApplyBulkFieldAsync(tenantId, family.ProductIds, value, command.Overwrite, reason, actorUserId, correlation, cancellationToken);
                if (await TenantQuotas.ProductSaveRefusalAsync(db, tenantId, cancellationToken) is { } full) { failures.Add(new(family.Model, full)); continue; }
                await ProductFieldChangeRecorder.RecordAsync(db, tenantId, ProductChangeSources.BulkEdit, actorUserId, correlation, timeProvider.GetUtcNow(), cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                updated += outcome.Updated;
                unchanged += outcome.Unchanged;
                variantCount += outcome.Variants;
                if (outcome.LeftFilled) leftFilled++;
                if (outcome.Overwrote) overwritten++;
                if (outcome.Note is { } note) failures.Add(new(family.Model, note));
                skipped.AddRange(outcome.Skipped);
            }
            catch (DbUpdateConcurrencyException)
            {
                failures.Add(new(family.Model, BulkFieldChangedMeanwhile));
            }
            // KATALOG-14 phase D5b review 3: another save of the model met this one (40P01 / 40001); nothing of it was written.
            catch (Exception exception) when (SerializableWriteRetry.IsLockConflict(exception))
            {
                failures.Add(new(family.Model, BulkFieldChangedMeanwhile));
            }
            catch (ModelRuleException conflict)
            {
                failures.Add(new(family.Model, conflict.Message));
            }
            finally
            {
                db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            }
        }
        return ServiceResult<BulkProductFieldResult>.Ok(new(updated, unchanged, variantCount, failures, skipped, ModelMirror.ColoursReached(db.ModelMirrorReport), leftFilled, overwritten));
    }

    private sealed record BulkFieldOutcome(int Updated, int Unchanged, int Variants, string? Note, IReadOnlyList<RequiredFieldsSkippedProduct> Skipped, bool LeftFilled = false, bool Overwrote = false);

    private async Task<BulkFieldOutcome> ApplyBulkFieldAsync(Guid tenantId, IReadOnlyList<Guid> productIds, BulkProductFields.Value value, bool overwrite, string reason, Guid? actorUserId, string correlation, CancellationToken cancellationToken)
    {
        var ids = productIds.ToArray();
        var products = await db.Products.Where(x => x.TenantId == tenantId && ids.Contains(x.Id)).ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var changed = new HashSet<Guid>();
        var left = 0;
        string? note = null;
        IReadOnlyList<RequiredFieldsSkippedProduct> skipped = [];
        void Set<T>(Product product, T current, T next, Action<T> write)
        {
            if (EqualityComparer<T>.Default.Equals(current, next)) return;
            write(next);
            changed.Add(product.Id);
        }

        var variants = value.Field is BulkProductFields.Desi or BulkProductFields.SafetyStock
            ? await db.ProductVariants.Where(x => x.TenantId == tenantId && ids.Contains(x.ProductId)).ToListAsync(cancellationToken)
            : null;
        // KATALOG-14 D5 step C: "already holds it" is judged against what every reader sees (the model's values); a model
        // field is given to the card's model (the card stores none), the brand is the card's own column.
        var shown = await EffectiveCatalog.CardsAsync(db, tenantId, ids, cancellationToken);
        CatalogCard Shown(Product product) => shown.GetValueOrDefault(product.Id) ?? EffectiveCatalog.Of(product, null);
        var shownDesi = value.Field is BulkProductFields.Desi ? await EffectiveCatalog.DesiOfAsync(db, tenantId, variants!.Select(x => x.Id), cancellationToken) : [];
        var variantCount = variants?.Count ?? await db.ProductVariants.AsNoTracking().CountAsync(x => x.TenantId == tenantId && ids.Contains(x.ProductId), cancellationToken);

        // Fill-empty (owner, 17 Dec 2026): a field that can be empty is written only where it is empty unless the request
        // overwrites. A model field is the model's and the same on every colour card: a model holding another value is left
        // whole (a write to one colour reaches them all, ModelMirror), so it never half-changes. Desi is the model.s too (decided whole, below).
        var fillOnly = !overwrite && BulkProductFields.HasEmptyState(value.Field);
        var leftFilled = false;
        var overwrote = false;
        var heldIds = new HashSet<Guid>();
        var targets = products;
        // The desi is one value of the model too (GiveModelDesi, ModelMirror reaches every variant of it): a model whose variants
        // hold a desi other than the given one is decided whole, like the other model fields, so a fill-only run never writes an
        // empty variant and thereby moves the filled ones.
        var heldOther = value.Field == BulkProductFields.Desi
            ? BulkFieldFill.HoldsOtherDesi(variants!.Select(variant => shownDesi.GetValueOrDefault(variant.Id)), value)
            : BulkProductFields.HasEmptyState(value.Field) && BulkFieldFill.HoldsOther(products.Select(Shown), value.Field, value);
        if (heldOther)
        {
            if (fillOnly) { targets = []; leftFilled = true; heldIds.UnionWith(products.Select(product => product.Id)); }
            else overwrote = true;
        }

        switch (value.Field)
        {
            case BulkProductFields.VatRate:
                foreach (var product in targets)
                {
                    Set(product, Shown(product).VatRate, value.Number, _ => { });
                    // Given also when the model holds it: the owner confirms the rate, which settles the VAT warning (ModelMirror).
                    db.GiveModelVat(product, value.Number, Shown(product).VatInclusion);
                }
                break;
            case BulkProductFields.VatInclusion:
                foreach (var product in targets) Set(product, Shown(product).VatInclusion, value.Text, next => db.GiveModelVat(product, Shown(product).VatRate, next));
                break;
            case BulkProductFields.WarrantyMonths:
                // 0 = garanti yok, kept as 0 (an empty warranty is "not filled", which a bulk value never writes).
                foreach (var product in targets) Set(product, Shown(product).WarrantyMonths, value.Integer, next => db.GiveModelWarranty(product, next));
                break;
            case BulkProductFields.DeliveryDays:
                foreach (var product in targets) Set(product, Shown(product).DeliveryDays, value.Integer, next => db.GiveModelDeliveryDays(product, next));
                break;
            case BulkProductFields.Description:
                foreach (var product in targets) Set(product, Shown(product).Description, value.Text!, next => db.GiveModelDescription(product, next));
                break;
            case BulkProductFields.Brand:
                foreach (var product in targets) Set(product, product.BrandId, value.Id, next => product.BrandId = next);
                break;
            case BulkProductFields.Category:
                foreach (var product in targets) Set(product, Shown(product).CategoryId, value.Id, next => db.GiveModelCategory(product, next));
                break;
            case BulkProductFields.Desi:
                foreach (var variant in variants!.Where(variant => !(fillOnly && heldOther) && shownDesi.GetValueOrDefault(variant.Id) != value.Number))
                {
                    db.GiveModelDesi(variant, value.Number);
                    variant.UpdatedAt = now;
                    variant.BumpVersion();
                    changed.Add(variant.ProductId);
                }
                break;
            case BulkProductFields.SafetyStock:
                {
                    var variantIds = variants!.Select(variant => variant.Id).ToArray();
                    var offers = await db.ChannelOffers.Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)).ToListAsync(cancellationToken);
                    var productOfVariant = variants!.ToDictionary(variant => variant.Id, variant => variant.ProductId);
                    foreach (var offer in offers.Where(offer => offer.SafetyStock != value.Integer!.Value))
                    {
                        offer.SafetyStock = value.Integer!.Value;
                        // The quantity sent is the stock less the safety stock, so the new value is a stock change: the
                        // stock mark is cleared as the single edit does (InventoryService), and the next send of the
                        // connection (the stock reconcile pass, a manual send, a stock move) carries it. Nothing is sent
                        // at once (scan A-3, 13 Nov 2026: the marketplace kept the old quantity until the next stock move).
                        offer.LastStockProjectionVersion = null;
                        offer.BumpVersion();
                        changed.Add(productOfVariant[offer.VariantId]);
                    }
                    var withoutOffer = variants!.Count(variant => offers.All(offer => offer.VariantId != variant.Id));
                    if (withoutOffer > 0) note = $"{withoutOffer.ToString(System.Globalization.CultureInfo.InvariantCulture)} varyantın pazar yeri kaydı yok; güvenlik stoğu pazar yeri kaydında tutulduğu için bu varyantlara yazılmadı.";
                    break;
                }
            case BulkProductFields.Status:
                {
                    var status = value.Text == "ACTIVE" ? ProductStatus.Active : ProductStatus.Archived;
                    // Toplu Satışa Aç / Kapat's rule: a draft goes on sale only from its editor, with every rule met.
                    left = products.Count(product => ProductDraftPolicy.IsDraft(product.Status));
                    if (left > 0) note = BulkFieldDraftLeft;
                    var moving = products.Where(product => !ProductDraftPolicy.IsDraft(product.Status) && product.Status != status).ToList();
                    // A closed card missing a required field is not put on sale (ProductRequiredFields): it is left and
                    // returned in Skipped with what it misses, which the panel notifies (owner, 13 Nov 2026).
                    if (status == ProductStatus.Active && await CatalogQueries.IncompleteCardsAsync(db, tenantId, [.. moving.Select(product => product.Id)], cancellationToken) is { Count: > 0 } incomplete)
                    {
                        moving.RemoveAll(product => incomplete.Any(item => item.Product.Id == product.Id));
                        left += incomplete.Count;
                        skipped = [.. incomplete.Select(SkippedFor)];
                    }
                    await ApplyBulkStatusAsync(tenantId, moving, status, actorUserId, correlation, now, cancellationToken);
                    changed.UnionWith(moving.Select(product => product.Id));
                    break;
                }
        }

        var changedProducts = products.Where(product => changed.Contains(product.Id)).ToList();
        // A card whose held value was left is not "already this value": it is counted apart (LeftFilled).
        left += heldIds.Count(id => !changed.Contains(id));
        // The log row says when a held value was written over; the mark leads the text, so the 512-character cut never takes it.
        if (overwrote) reason = OverwriteReasonHead + reason[ReasonHead.Length..];
        foreach (var product in changedProducts)
        {
            // The status change bumps its cards itself; güvenlik stoğu is the offers' (each offer's version moved).
            if (value.Field is not (BulkProductFields.Status or BulkProductFields.SafetyStock))
            {
                product.UpdatedAt = now;
                product.BumpVersion();
            }
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = actorUserId,
                Action = BulkFieldAuditAction,
                TargetType = "Product",
                TargetId = product.Id.ToString("D"),
                Reason = CatalogText.Truncate(reason, 512),
                CorrelationId = correlation,
                CreatedAt = now
            });
        }
        if (value.Field is not (BulkProductFields.Status or BulkProductFields.SafetyStock) && changedProducts.Count > 0)
            await CatalogLocalEdits.MarkLinksDirtyAsync(db, tenantId, [.. changedProducts.Select(product => product.Id)], CatalogLocalEdits.ProductField, cancellationToken);
        return new(changedProducts.Count, products.Count - changedProducts.Count - left, variantCount, note, skipped, leftFilled, overwrote && changedProducts.Count > 0);
    }

    public async Task<ServiceResult<BulkProductStatusResult>> BulkSetStatusAsync(Guid tenantId, BulkProductStatusCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null)
    {
        var ids = command.ProductIds.Distinct().ToArray();
        if (ids.Length is 0 or > 500) return ServiceResult<BulkProductStatusResult>.Fail("BULK_PRODUCT_LIMIT", "Toplu işlemde 1-500 ürün seçilebilir.", 422);
        if (command.Status is null || !CatalogText.TryProductStatus(command.Status, out var status) || status == ProductStatus.Draft)
            return ServiceResult<BulkProductStatusResult>.Fail("BULK_PRODUCT_STATUS_INVALID", "Toplu işlem yalnız ACTIVE veya ARCHIVED durumuna izin verir.", 422);

        var products = await db.Products.Where(x => x.TenantId == tenantId && ids.Contains(x.Id)).ToListAsync(cancellationToken);
        if (products.Count != ids.Length) return ServiceResult<BulkProductStatusResult>.Fail("BULK_PRODUCT_NOT_FOUND", "Seçilen ürünlerden biri bulunamadı veya bu çalışma alanına ait değil.", 404);
        // A draft goes on sale only from its editor, with every rule met (ProductDraftPolicy): the bulk change leaves it as it is.
        products.RemoveAll(product => ProductDraftPolicy.IsDraft(product.Status));
        // A closed card goes on sale only with every required field (ProductRequiredFields). Owner, 13 Nov 2026: "Eksik
        // olanı atlasın, bildirsin": the complete cards are opened, each incomplete one is skipped and returned with what
        // it misses (the panel notifies it).
        List<RequiredFieldsSkippedProduct> skipped = [];
        if (status == ProductStatus.Active
            && await CatalogQueries.IncompleteCardsAsync(db, tenantId, [.. products.Where(product => product.Status != ProductStatus.Active).Select(product => product.Id)], cancellationToken) is { Count: > 0 } incomplete)
        {
            skipped = [.. incomplete.Select(SkippedFor)];
            var skippedIds = incomplete.Select(item => item.Product.Id).ToHashSet();
            products.RemoveAll(product => skippedIds.Contains(product.Id));
        }
        var correlation = string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString("N") : correlationId;
        await using var place = status == ProductStatus.Active ? await TenantQuotas.HoldAsync(db, tenantId, TenantQuotaKind.Products, cancellationToken) : null;
        await ApplyBulkStatusAsync(tenantId, products, status, actorUserId, correlation, timeProvider.GetUtcNow(), cancellationToken);
        if (await TenantQuotas.ProductSaveRefusalAsync(db, tenantId, cancellationToken) is { } full)
        {
            db.ChangeTracker.Clear();
            return ServiceResult<BulkProductStatusResult>.Fail(TenantQuotas.ReachedCode, full, 409);
        }
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<BulkProductStatusResult>.Ok(new(products.Count, skipped));
    }

    private static RequiredFieldsSkippedProduct SkippedFor(IncompleteCard card) =>
        new(card.Product.Id, card.Product.Title.Trim(), card.ModelCode, [.. card.Gaps.Select(gap => gap.Label)]);

    // D4 (K8): the bulk change moves the same rows as the editor's status change: the product, its sale rows and its
    // marketplace links (a local edit). Archive and activate are both status flips only, so an archived product comes
    // back with its variants and images on activation. Drafts are left out by the caller. Nothing is saved here.
    private async Task ApplyBulkStatusAsync(Guid tenantId, IReadOnlyList<Product> products, ProductStatus status, Guid? actorUserId, string correlation, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var changedProductIds = products.Where(product => product.Status != status).Select(product => product.Id).ToArray();
        var variants = changedProductIds.Length == 0
            ? []
            : await db.ProductVariants.Where(x => x.TenantId == tenantId && changedProductIds.Contains(x.ProductId) && x.Status != status).ToListAsync(cancellationToken);
        foreach (var product in products)
        {
            if (ProductChangeLog.Status(tenantId, product.Id, null, product.Status, status, ProductChangeSources.BulkEdit, actorUserId, null, correlation, now) is { } change)
                db.ProductChangeEntries.Add(change);
            product.Status = status;
            product.ArchivedAt = status == ProductStatus.Archived ? product.ArchivedAt ?? now : null;
            product.UpdatedAt = now;
            product.BumpVersion();
        }
        foreach (var variant in variants) { variant.Status = status; variant.UpdatedAt = now; variant.BumpVersion(); }
        await CatalogLocalEdits.MarkLinksDirtyAsync(db, tenantId, changedProductIds, CatalogLocalEdits.ProductField, cancellationToken);
    }
}
