using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Ürün Hareketleri › Ürün Bilgisi: the rows a panel save writes for the information fields it changed, read from the
// tracked cards and variants before the save (no database is reached: nothing names a brand or category here).
public sealed class ProductFieldChangeRecorderTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 12, 15, 0, 0, TimeSpan.Zero);

    private static AppDbContext Context() => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=unused").Options);

    [Fact]
    public async Task Only_real_changes_of_the_kept_fields_become_rows_with_old_and_new_text()
    {
        using var db = Context();
        var tenant = Guid.CreateVersion7();
        var user = Guid.CreateVersion7();
        // KATALOG-14 D5 step C: the model fields (description, VAT, warranty, desi) are given to the model, not set on the
        // card; their rows read the model's old value from the database (ProductFieldActivityPostgreSqlTests covers them).
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant, Title = "Bluz" };
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant, ProductId = product.Id, Sku = "BLZ-1", SkuNormalized = "BLZ1", Barcode = "868000", ModelCode = "MZ01", OptionSignature = "Renk: Siyah", CostPrice = 100m };
        var untouched = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant, ProductId = product.Id, Sku = "BLZ-2", SkuNormalized = "BLZ2", OptionSignature = "Renk: Beyaz", CostPrice = 50m };
        var foreign = new Product { Id = Guid.CreateVersion7(), TenantId = Guid.CreateVersion7(), Title = "Başka" };
        db.AttachRange(product, variant, untouched, foreign);

        product.Title = "Bluz Yeni";
        variant.CostPrice = 120.5m;
        variant.Barcode = null;
        variant.DefaultSalePrice = 99m;                // a panel price has its own kind: not here
        foreign.Title = "Başka Yeni";                  // another tenant's card: never this tenant's row

        var written = await ProductFieldChangeRecorder.RecordAsync(db, tenant, ProductChangeSources.Editor, user, "corr", Now, CancellationToken.None);

        var rows = db.ChangeTracker.Entries<ProductChangeEntry>().Select(x => x.Entity).OrderBy(x => x.Field, StringComparer.Ordinal).ToList();
        Assert.Equal(written, rows.Count);
        Assert.Equal(
            [
                (ProductChangeFields.Barcode, (string?)"868000", (string?)null, (Guid?)variant.Id),
                (ProductChangeFields.Cost, "100,00 ₺", "120,50 ₺", variant.Id),
                (ProductChangeFields.Title, "Bluz", "Bluz Yeni", null)
            ],
            rows.Select(x => (x.Field!, x.PreviousValue, x.NewValue, x.VariantId)).ToArray());
        Assert.All(rows, row => Assert.Equal((ProductChangeKinds.Field, ProductChangeSources.Editor, (Guid?)user, product.Id, tenant), (row.Kind, row.Source, row.ActorUserId, row.ProductId, row.TenantId)));

        // A call for another tenant finds none of this tenant's changes.
        Assert.Equal(0, await ProductFieldChangeRecorder.RecordAsync(db, Guid.CreateVersion7(), ProductChangeSources.Editor, user, "corr", Now, CancellationToken.None));
    }

    [Fact]
    public void A_description_whose_shown_start_stays_names_the_change_further_on()
    {
        var start = new string('a', 130);
        var previous = ProductFieldChangeRecorder.Display(ProductChangeFields.Description, $"{start} sonu bir");
        var next = ProductFieldChangeRecorder.Display(ProductChangeFields.Description, $"{start} sonu iki");
        Assert.Equal(previous, next);
        Assert.Equal("Açıklamanın devamı değişti.", ProductFieldChangeRecorder.NoteFor(ProductChangeFields.Description, previous, next));
        Assert.Null(ProductFieldChangeRecorder.NoteFor(ProductChangeFields.Title, previous, next));
    }
}
