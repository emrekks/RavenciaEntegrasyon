using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MarketplaceHub.Infrastructure.Persistence;

// The model-link work a save brings, read from the tracker before the write (Capture, Pending), and what the save does with
// it before and after its write: the model rows its cards belong to are locked in id order (LockPendingModelsAsync,
// LockModelsOfCardsAsync), each new card is given a model of its own before its insert (GiveNewCardsModels) and those
// fresh models are settled after the save or taken back when it fails (SettleFreshModelsAsync, ForgetFreshModels).
// ProductModelLinks.AfterSaveAsync runs the links themselves from the Pending this class returns.
public static class ProductModelLinkCapture
{
    public sealed class Pending
    {
        public Dictionary<Guid, HashSet<string>> Keys { get; } = [];
        public Dictionary<Guid, HashSet<Guid>> ProductIds { get; } = [];
        public Dictionary<Guid, HashSet<Guid>> ModelIds { get; } = [];
        // Cards whose pictures were added or moved by the save: their FamilyId is set from the card after it (Faz 2).
        public Dictionary<Guid, HashSet<Guid>> MediaProductIds { get; } = [];
        // KATALOG-14 phase B: cards whose shared values (a model-row field, a variant's desi, a card-level attribute, the
        // size chart) the save changed: their model takes the values after it (ProductModelValues).
        public Dictionary<Guid, HashSet<Guid>> ValueProductIds { get; } = [];
        // KATALOG-14 phase D5b: the model fields (VAT, category, warranty, delivery days) each changed card was given by the
        // save, per tenant and card (ModelMirror).
        public Dictionary<Guid, Dictionary<Guid, ModelMirror.FieldChange>> FieldChanges { get; } = [];
        // KATALOG-14 phase D5b: the model codes the save changed, per tenant and card (before, after): the model takes the
        // new code and every colour's copy follows (PropagateCodeChangesAsync).
        public Dictionary<Guid, Dictionary<Guid, (string? Before, string? After)>> CodeChanges { get; } = [];
        // KATALOG-14 D5 step B1 (expand): the own models ("#<card id>") given to the save's new cards before their insert
        // (GiveNewCardsModels): per tenant, read by the reconcile as no link at all (a fresh model is never re-keyed into a code),
        // and with their cards, to settle after the save or undo when it fails.
        public Dictionary<Guid, HashSet<Guid>> FreshModels { get; } = [];
        internal List<(ProductModel Model, Product Card)> FreshPairs { get; } = [];

        internal void AddCodeChange(Guid tenantId, Guid productId, string? before, string? after)
        {
            if (!CodeChanges.TryGetValue(tenantId, out var map)) CodeChanges[tenantId] = map = [];
            map.TryAdd(productId, (before, after));
        }
        public bool IsEmpty => Keys.Count == 0 && ProductIds.Count == 0 && ModelIds.Count == 0 && MediaProductIds.Count == 0 && ValueProductIds.Count == 0;
        public IEnumerable<Guid> Tenants => Keys.Keys.Concat(ProductIds.Keys).Concat(ModelIds.Keys).Concat(MediaProductIds.Keys).Concat(ValueProductIds.Keys).Distinct();

        internal void AddMedia(Guid tenantId, Guid productId) => Set(MediaProductIds, tenantId).Add(productId);

        internal void AddValues(Guid tenantId, Guid productId) => Set(ValueProductIds, tenantId).Add(productId);

        internal ModelMirror.FieldChange FieldChangeOf(Guid tenantId, Guid productId) =>
            FieldChanges.TryGetValue(tenantId, out var map) && map.TryGetValue(productId, out var change) ? change : ModelMirror.FieldChange.None;

        internal void AddFieldChange(Guid tenantId, Guid productId, ModelMirror.FieldChange change)
        {
            if (!FieldChanges.TryGetValue(tenantId, out var map)) FieldChanges[tenantId] = map = [];
            map[productId] = change;
            AddValues(tenantId, productId);
        }

        internal void AddKey(Guid tenantId, string? modelCode)
        {
            if (ProductFamilyKeyPolicy.ModelCodeKey(modelCode) is { } key) Set(Keys, tenantId).Add(key);
        }

        internal void AddProduct(Guid tenantId, Guid productId) => Set(ProductIds, tenantId).Add(productId);

        internal void AddModel(Guid tenantId, Guid? modelId)
        {
            if (modelId is { } id) Set(ModelIds, tenantId).Add(id);
        }

        internal static HashSet<T> SetOf<T>(Dictionary<Guid, HashSet<T>> map, Guid tenantId) => Set(map, tenantId);

        private static HashSet<T> Set<T>(Dictionary<Guid, HashSet<T>> map, Guid tenantId)
        {
            if (!map.TryGetValue(tenantId, out var set)) map[tenantId] = set = [];
            return set;
        }
    }

    // The cards and keys a save is about to change, read before the save (original values are gone after it).
    // KATALOG-14 D5 step C: the model fields a save gives come from AppDbContext.GiveModelFields / GiveModelDesi (an existing
    // card or variant) and from a new card's or variant's creation values (Product.OpeningOf, ProductVariant.DesiOf); no
    // card or variant column carries them any more.
    public static Pending? Capture(AppDbContext db)
    {
        var tracker = db.ChangeTracker;
        var pending = new Pending();
        foreach (var entry in tracker.Entries<ProductVariant>())
        {
            var variant = entry.Entity;
            switch (entry.State)
            {
                case EntityState.Added:
                    pending.AddKey(variant.TenantId, variant.ModelCode);
                    pending.AddProduct(variant.TenantId, variant.ProductId);
                    // KATALOG-14 phase D5b: a new size takes its model's desi (ModelMirror).
                    pending.AddFieldChange(variant.TenantId, variant.ProductId, pending.FieldChangeOf(variant.TenantId, variant.ProductId)
                        .WithDesi(variant.Id, db.GivenModelDesis.TryGetValue(variant.Id, out var givenDesi) ? givenDesi.Desi : ProductVariant.DesiOf(variant), added: true));
                    break;
                case EntityState.Deleted:
                    pending.AddKey(variant.TenantId, entry.Property(x => x.ModelCode).OriginalValue);
                    pending.AddProduct(variant.TenantId, entry.Property(x => x.ProductId).OriginalValue);
                    break;
                case EntityState.Modified:
                    var code = entry.Property(x => x.ModelCode);
                    var product = entry.Property(x => x.ProductId);
                    var sort = entry.Property(x => x.SortOrder);
                    if (Changed(entry.Property(x => x.OptionSignature))) pending.AddValues(variant.TenantId, variant.ProductId);
                    if (Changed(code)) pending.AddCodeChange(variant.TenantId, variant.ProductId, code.OriginalValue, code.CurrentValue);
                    if (!Changed(code) && !Changed(product) && !Changed(sort)) break;
                    pending.AddKey(variant.TenantId, code.OriginalValue);
                    pending.AddKey(variant.TenantId, code.CurrentValue);
                    pending.AddProduct(variant.TenantId, product.OriginalValue);
                    pending.AddProduct(variant.TenantId, product.CurrentValue);
                    break;
            }
        }
        foreach (var entry in tracker.Entries<Product>())
        {
            var product = entry.Entity;
            // KATALOG-14 phase D5b: a model field given to the card goes to its model and every colour (ModelMirror).
            // A new card brings its creation values (or what the save gave it) to its model; the name and the brand, which the
            // card stores, come from its columns.
            if (entry.State is EntityState.Modified or EntityState.Added)
            {
                var added = entry.State == EntityState.Added;
                var opening = Product.OpeningOf(product);
                var given = db.GivenModelFields.TryGetValue(product.Id, out var gift) ? gift.Change : ModelMirror.FieldChange.None;
                var change = pending.FieldChangeOf(product.TenantId, product.Id) with
                {
                    Vat = added || given.Vat,
                    VatRate = given.Vat ? given.VatRate : added ? opening.VatRate : null,
                    VatInclusion = given.Vat ? given.VatInclusion : added ? opening.VatInclusion : null,
                    Category = added || given.Category,
                    CategoryId = given.Category ? given.CategoryId : added ? opening.CategoryId : null,
                    Warranty = added || given.Warranty,
                    WarrantyMonths = given.Warranty ? given.WarrantyMonths : added ? opening.WarrantyMonths : null,
                    Delivery = added || given.Delivery,
                    DeliveryDays = given.Delivery ? given.DeliveryDays : added ? opening.DeliveryDays : null,
                    Title = added || Changed(entry.Property(x => x.Title)),
                    TitleText = product.Title,
                    Description = added || given.Description,
                    DescriptionText = given.Description ? given.DescriptionText : added ? opening.Description ?? "" : null,
                    Brand = added || Changed(entry.Property(x => x.BrandId)),
                    BrandId = product.BrandId,
                    Added = added,
                };
                if (change.Any) pending.AddFieldChange(product.TenantId, product.Id, change);
            }
            switch (entry.State)
            {
                case EntityState.Added:
                    pending.AddProduct(product.TenantId, product.Id);
                    break;
                case EntityState.Deleted:
                    pending.AddModel(product.TenantId, entry.Property(x => x.FamilyId).OriginalValue);
                    break;
                case EntityState.Modified when Changed(entry.Property(x => x.BrandId)):
                    pending.AddProduct(product.TenantId, product.Id);
                    pending.AddModel(product.TenantId, entry.Property(x => x.FamilyId).OriginalValue);
                    break;
                case EntityState.Modified when Changed(entry.Property(x => x.Title)):
                    pending.AddValues(product.TenantId, product.Id);
                    break;
            }
        }
        // The model fields given to cards the save does not add or change (a writer may give a field without touching the
        // card) and the desi given to existing variants.
        var tracked = tracker.Entries<Product>().Where(x => x.State is EntityState.Added or EntityState.Modified).Select(x => x.Entity.Id).ToHashSet();
        foreach (var (productId, gift) in db.GivenModelFields)
        {
            if (tracked.Contains(productId) || !gift.Change.Any) continue;
            var current = pending.FieldChangeOf(gift.TenantId, productId);
            pending.AddFieldChange(gift.TenantId, productId, current with
            {
                Vat = gift.Change.Vat,
                VatRate = gift.Change.VatRate,
                VatInclusion = gift.Change.VatInclusion,
                Category = gift.Change.Category,
                CategoryId = gift.Change.CategoryId,
                Warranty = gift.Change.Warranty,
                WarrantyMonths = gift.Change.WarrantyMonths,
                Delivery = gift.Change.Delivery,
                DeliveryDays = gift.Change.DeliveryDays,
                Description = gift.Change.Description,
                DescriptionText = gift.Change.DescriptionText,
            });
        }
        var addedVariants = tracker.Entries<ProductVariant>().Where(x => x.State == EntityState.Added).Select(x => x.Entity.Id).ToHashSet();
        foreach (var (variantId, gift) in db.GivenModelDesis)
        {
            if (addedVariants.Contains(variantId)) continue;
            // KATALOG-14 phase D5b: a desi given to one variant goes to the model and every variant (ModelMirror).
            pending.AddFieldChange(gift.TenantId, gift.ProductId, pending.FieldChangeOf(gift.TenantId, gift.ProductId).WithDesi(variantId, gift.Desi));
        }
        // A card-level attribute (VariantId null) or a card's size chart changed: the model's set follows.
        foreach (var entry in tracker.Entries<ProductAttributeAssignment>())
        {
            var cardLevel = entry.Entity.VariantId is null || entry.State == EntityState.Modified && entry.Property(x => x.VariantId).OriginalValue is null;
            if (cardLevel && entry.State is EntityState.Added or EntityState.Deleted or EntityState.Modified)
                pending.AddValues(entry.Entity.TenantId, entry.State == EntityState.Deleted ? entry.Property(x => x.ProductId).OriginalValue : entry.Entity.ProductId);
        }
        foreach (var entry in tracker.Entries<ProductSizeChart>())
        {
            if (entry.State is EntityState.Added or EntityState.Deleted || entry.State == EntityState.Modified && (Changed(entry.Property(x => x.MeasurementsJson)) || Changed(entry.Property(x => x.FileAssetId))))
                pending.AddValues(entry.Entity.TenantId, entry.State == EntityState.Deleted ? entry.Property(x => x.ProductId).OriginalValue : entry.Entity.ProductId);
        }
        foreach (var entry in tracker.Entries<ProductMedia>())
        {
            if (entry.State == EntityState.Added || entry.State == EntityState.Modified && (Changed(entry.Property(x => x.ProductId)) || Changed(entry.Property(x => x.FamilyId))))
                pending.AddMedia(entry.Entity.TenantId, entry.Entity.ProductId);
        }
        return pending.IsEmpty ? null : pending;
    }

    // KATALOG-14 phase D5b review 3: a save that gives a model field (or a model code) to a card writes the model and then
    // its sibling colours (ModelMirror, PropagateCodeChangesAsync). Two such saves of sibling colours at once took the
    // locks in opposite orders (own card row, model, siblings) and one died of a deadlock. Before the save writes any card,
    // the rows of the models its cards belong to (and of the codes it touches) are locked in one statement, in id order,
    // so the second save waits for the first. In the save's transaction, a serializable caller's too since it writes its
    // model fields in it (B2a review M1); a row another session changed after its snapshot then fails it at once (40001).
    public static async Task LockPendingModelsAsync(AppDbContext db, Pending pending, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null) return;
        if (Microsoft.EntityFrameworkCore.Storage.DbContextTransactionExtensions.GetDbTransaction(db.Database.CurrentTransaction).IsolationLevel == System.Data.IsolationLevel.Serializable
            && pending.FieldChanges.Count == 0 && pending.CodeChanges.Count == 0) return;
        foreach (var tenantId in pending.FieldChanges.Keys.Concat(pending.CodeChanges.Keys).Distinct().Order())
        {
            using var part = db.ServeTenantIfNone(tenantId);
            var productIds = (pending.FieldChanges.GetValueOrDefault(tenantId)?.Keys ?? Enumerable.Empty<Guid>())
                .Concat(pending.CodeChanges.GetValueOrDefault(tenantId)?.Keys ?? Enumerable.Empty<Guid>())
                .Concat(pending.ProductIds.GetValueOrDefault(tenantId) ?? []).Distinct().ToArray();
            await LockModelsOfCardsAsync(db, tenantId, productIds, [.. pending.Keys.GetValueOrDefault(tenantId) ?? []], cancellationToken);
        }
    }

    // KATALOG-14 D5 step B1 (expand-contract phase 1): a card is never written without its model, so products.FamilyId can
    // become NOT NULL. Every card the save adds without a model gets, before its insert and in the save itself, a model of
    // its own ("#<card id>", the card's brand and values: what EnsureOwnModelsAsync gave it after the save until now); EF
    // inserts the model before the card. The reconcile after the save reads such a fresh model as no link at all (SaveScope
    // .FreshModels; it is never re-keyed into a code), so a coded card joins or opens its brand's model of the code exactly as
    // an unlinked card did (NewModelValues, the first card brought in) and the fresh model, left without a card, goes; a card
    // without a code keeps it as its own model.
    internal static void GiveNewCardsModels(AppDbContext db, Pending pending, DateTimeOffset now)
    {
        foreach (var entry in db.ChangeTracker.Entries<Product>().Where(x => x.State == EntityState.Added && x.Entity.FamilyId is null).ToList())
        {
            var card = entry.Entity;
            // KATALOG-14 D5 step C: the values the new card brings (Capture: its creation values or what the save gave it).
            var given = pending.FieldChangeOf(card.TenantId, card.Id);
            var model = new ProductModel
            {
                Id = Guid.CreateVersion7(),
                TenantId = card.TenantId,
                BrandId = card.BrandId,
                ModelCode = "",
                ModelCodeKey = $"{ProductModelLinks.OwnModelKeyPrefix}{card.Id:N}",
                Title = ProductModelLinks.Short(card.Title, 320),
                TitleColor = null,
                Description = given.DescriptionText ?? "",
                CategoryId = given.CategoryId,
                VatRate = given.VatRate,
                VatInclusion = given.VatInclusion,
                WarrantyMonths = given.WarrantyMonths,
                DeliveryDays = given.DeliveryDays,
                FieldsSavedAt = null,
                CreatedAt = now,
                UpdatedAt = now,
                Version = 1,
            };
            db.ProductModels.Add(model);
            card.FamilyId = model.Id;
            Pending.SetOf(pending.FreshModels, card.TenantId).Add(model.Id);
            pending.FreshPairs.Add((model, card));
        }
    }

    // After the save and its links: the fresh models leave the tracker (the reconcile wrote or deleted them by SQL) and each
    // new card's tracked FamilyId is the one the reconcile gave it.
    internal static async Task SettleFreshModelsAsync(AppDbContext db, Pending pending, CancellationToken cancellationToken)
    {
        if (pending.FreshPairs.Count == 0) return;
        foreach (var (model, _) in pending.FreshPairs) db.Entry(model).State = EntityState.Detached;
        foreach (var tenant in pending.FreshPairs.GroupBy(x => x.Card.TenantId))
        {
            using var part = db.ServeTenantIfNone(tenant.Key);
            var ids = tenant.Select(x => x.Card.Id).ToArray();
            var links = await db.Products.AsNoTracking().Where(x => x.TenantId == tenant.Key && ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.FamilyId, cancellationToken);
            foreach (var (_, card) in tenant)
            {
                var entry = db.Entry(card);
                if (entry.State == EntityState.Detached || !links.TryGetValue(card.Id, out var familyId)) continue;
                var property = entry.Property(x => x.FamilyId);
                property.CurrentValue = familyId;
                if (entry.State == EntityState.Added) continue;
                property.OriginalValue = familyId;
                property.IsModified = false;
            }
        }
        pending.FreshPairs.Clear();
    }

    // A save that failed: its new cards are as the caller made them (no model) and the fresh models leave the tracker, so a
    // retry of the same save gives them new ones.
    internal static void ForgetFreshModels(AppDbContext db, Pending pending)
    {
        foreach (var (model, card) in pending.FreshPairs)
        {
            if (db.Entry(model).State == EntityState.Added) db.Entry(model).State = EntityState.Detached;
            if (db.Entry(card).State == EntityState.Added && card.FamilyId == model.Id) card.FamilyId = null;
        }
        pending.FreshPairs.Clear();
    }

    // How long a save waits for the model rows another save holds (review, 17 Nov 2026): a lock left by a session that
    // never ends (a stuck request) fails the save with 55P03 instead of holding it, and its request, forever; the import
    // retries the model, Excel and Toplu Değer Ata answer with a conflict (SerializableWriteRetry.IsLockConflict).
    public const string ModelLockTimeout = "30s";

    // The rows of the models the given cards are linked to and of the given keys, locked in one statement in id order (the
    // one order every model write takes them in), in the caller's transaction, waiting at most ModelLockTimeout; the
    // caller's own lock_timeout is put back after it.
    internal static async Task LockModelsOfCardsAsync(AppDbContext db, Guid tenantId, Guid[] productIds, string[] keys, CancellationToken cancellationToken)
    {
        var previous = (await db.Database.SqlQuery<string>($"""SELECT current_setting('lock_timeout') AS "Value" """).ToListAsync(cancellationToken)).Single();
        await db.Database.SqlQuery<string>($"""SELECT set_config('lock_timeout', {db.ModelLockTimeout}, true) AS "Value" """).ToListAsync(cancellationToken);
        await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM catalog.product_models
            WHERE "TenantId" = {tenantId}
              AND ("Id" IN (SELECT p."FamilyId" FROM catalog.products p WHERE p."TenantId" = {tenantId} AND p."Id" = ANY({productIds}) AND p."FamilyId" IS NOT NULL)
                   OR "ModelCodeKey" = ANY({keys}))
            ORDER BY "Id" FOR UPDATE
            """).ToListAsync(cancellationToken);
        await db.Database.SqlQuery<string>($"""SELECT set_config('lock_timeout', {previous}, true) AS "Value" """).ToListAsync(cancellationToken);
    }

    private static bool Changed<TEntity, T>(PropertyEntry<TEntity, T> property) where TEntity : class =>
        property.IsModified && !EqualityComparer<T>.Default.Equals(property.OriginalValue, property.CurrentValue);
}
