using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MarketplaceHub.Infrastructure.Persistence;

// Ürün Hareketleri › Ürün Bilgisi: the information fields (ProductChangeFields) a panel save changed on the product
// cards and variants it holds, written as change rows into the same save. Called right before SaveChanges by each panel
// write path (the editor's save with its model family, Toplu Değer Ata, Toplu KDV Ata, the product file import), it
// compares each tracked card's and variant's loaded value with the one about to be written, so whatever the path set,
// only a real change (old ≠ new, as the page shows it) is recorded. New and deleted rows record nothing, and nothing
// a marketplace import writes comes through here.
public static class ProductFieldChangeRecorder
{
    private sealed record Pending(Guid ProductId, Guid? VariantId, string Field, object? Previous, object? Next);

    public static async Task<int> RecordAsync(AppDbContext db, Guid tenantId, string source, Guid? actorUserId, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var pending = new List<Pending>();
        foreach (var entry in db.ChangeTracker.Entries<Product>().Where(x => x.State == EntityState.Modified && x.Entity.TenantId == tenantId))
        {
            var product = entry.Entity;
            void Card<T>(string field, PropertyEntry<Product, T> property) => Add(pending, product.Id, null, field, property.OriginalValue, property.CurrentValue);
            Card(ProductChangeFields.Title, entry.Property(x => x.Title));
            Card(ProductChangeFields.Brand, entry.Property(x => x.BrandId));
        }
        // KATALOG-14 D5 step C: the model fields the save gives each card (AppDbContext.GiveModelFields; the card stores none),
        // recorded per card as before: the value the card showed (its model's, EffectiveCatalog) and the one given. A new card
        // or variant records nothing (as before).
        var added = db.ChangeTracker.Entries().Where(entry => entry.State == EntityState.Added && entry.Entity is Product or ProductVariant)
            .Select(entry => entry.Entity is Product card ? card.Id : ((ProductVariant)entry.Entity).Id).ToHashSet();
        var gifts = db.GivenModelFields.Where(x => x.Value.TenantId == tenantId && !added.Contains(x.Key)).ToList();
        var giftDesis = db.GivenModelDesis.Where(x => x.Value.TenantId == tenantId && !added.Contains(x.Key)).ToList();
        if (gifts.Count > 0)
        {
            var shown = await EffectiveCatalog.CardsAsync(db, tenantId, gifts.Select(x => x.Key), cancellationToken);
            foreach (var (productId, gift) in gifts)
            {
                if (!shown.TryGetValue(productId, out var before)) continue;
                var change = gift.Change;
                if (change.Description) Add(pending, productId, null, ProductChangeFields.Description, before.Description, change.DescriptionText);
                if (change.Category) Add(pending, productId, null, ProductChangeFields.Category, before.CategoryId, change.CategoryId);
                if (change.Vat)
                {
                    Add(pending, productId, null, ProductChangeFields.VatRate, before.VatRate, change.VatRate);
                    Add(pending, productId, null, ProductChangeFields.VatInclusion, before.VatInclusion, change.VatInclusion);
                }
                if (change.Warranty) Add(pending, productId, null, ProductChangeFields.Warranty, before.WarrantyMonths, change.WarrantyMonths);
                if (change.Delivery) Add(pending, productId, null, ProductChangeFields.DeliveryDays, before.DeliveryDays, change.DeliveryDays);
            }
        }
        if (giftDesis.Count > 0)
        {
            var shownDesi = await EffectiveCatalog.DesiOfAsync(db, tenantId, giftDesis.Select(x => x.Key), cancellationToken);
            foreach (var (variantId, gift) in giftDesis) Add(pending, gift.ProductId, variantId, ProductChangeFields.Desi, shownDesi.GetValueOrDefault(variantId), gift.Desi);
        }
        foreach (var entry in db.ChangeTracker.Entries<ProductVariant>().Where(x => x.State == EntityState.Modified && x.Entity.TenantId == tenantId))
        {
            var variant = entry.Entity;
            void Row<T>(string field, PropertyEntry<ProductVariant, T> property) => Add(pending, variant.ProductId, variant.Id, field, property.OriginalValue, property.CurrentValue);
            Row(ProductChangeFields.Cost, entry.Property(x => x.CostPrice));
            Row(ProductChangeFields.Sku, entry.Property(x => x.Sku));
            Row(ProductChangeFields.Barcode, entry.Property(x => x.Barcode));
            Row(ProductChangeFields.ModelCode, entry.Property(x => x.ModelCode));
        }
        if (pending.Count == 0) return 0;

        var brandIds = Ids(pending, ProductChangeFields.Brand);
        var brands = brandIds.Length == 0 ? [] : await db.Brands.AsNoTracking().Where(x => x.TenantId == tenantId && brandIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
        // A brand this same save opens (PanelBrandByName, a brand the products file names) is not in the database yet.
        foreach (var opened in db.ChangeTracker.Entries<Brand>().Where(x => x.State == EntityState.Added && x.Entity.TenantId == tenantId && brandIds.Contains(x.Entity.Id)))
            brands[opened.Entity.Id] = opened.Entity.Name;
        var categoryIds = Ids(pending, ProductChangeFields.Category);
        var categories = categoryIds.Length == 0 ? [] : await db.Categories.AsNoTracking().Where(x => x.TenantId == tenantId && categoryIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Path, cancellationToken);
        string? Name(IReadOnlyDictionary<Guid, string> names, object? id) => id is Guid key ? names.GetValueOrDefault(key) ?? "Silinmiş kayıt" : null;

        var written = 0;
        foreach (var change in pending)
        {
            var (previous, next) = change.Field switch
            {
                ProductChangeFields.Brand => (Name(brands, change.Previous), Name(brands, change.Next)),
                ProductChangeFields.Category => (Name(categories, change.Previous), Name(categories, change.Next)),
                _ => (Display(change.Field, change.Previous), Display(change.Field, change.Next))
            };
            // A description whose shown start stays the same changed further on: the row says so instead of vanishing.
            var note = NoteFor(change.Field, previous, next);
            if (ProductChangeLog.Field(tenantId, change.ProductId, change.VariantId, change.Field, previous, next, source, actorUserId, correlationId, now, note) is { } row)
            {
                db.ProductChangeEntries.Add(row);
                written++;
            }
        }
        return written;
    }

    // A description whose shown start stays the same changed further on: the row says so instead of vanishing.
    public static string? NoteFor(string field, string? previous, string? next) =>
        field == ProductChangeFields.Description && previous == next ? "Açıklamanın devamı değişti." : null;

    // A real change only: the same value (a description differing in surrounding spaces, 1.0 against 1.00) is none.
    private static void Add(List<Pending> pending, Guid productId, Guid? variantId, string field, object? previous, object? next)
    {
        if (Same(previous, next)) return;
        pending.Add(new(productId, variantId, field, previous, next));
    }

    private static bool Same(object? previous, object? next) => (previous, next) switch
    {
        (null, null) => true,
        (string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.Ordinal),
        (string a, null) => string.IsNullOrWhiteSpace(a),
        (null, string b) => string.IsNullOrWhiteSpace(b),
        _ => Equals(previous, next)
    };

    private static Guid[] Ids(IEnumerable<Pending> pending, string field) =>
        pending.Where(x => x.Field == field).SelectMany(x => new[] { x.Previous, x.Next }).OfType<Guid>().Distinct().ToArray();

    // The value as the page shows it (ProductChangeFields' formats).
    public static string? Display(string field, object? value) => field switch
    {
        ProductChangeFields.Cost => ProductChangeFields.Money(value as decimal?),
        ProductChangeFields.Desi => ProductChangeFields.Number(value as decimal?),
        ProductChangeFields.VatRate => ProductChangeFields.Percent(value as decimal?),
        ProductChangeFields.VatInclusion => ProductChangeFields.Inclusion(value as string),
        ProductChangeFields.Warranty => ProductChangeFields.Months(value as int?),
        ProductChangeFields.DeliveryDays => ProductChangeFields.Days(value as int?),
        ProductChangeFields.Description => ProductChangeFields.DescriptionExcerpt(value as string),
        _ => ProductChangeFields.Text(value?.ToString())
    };
}
