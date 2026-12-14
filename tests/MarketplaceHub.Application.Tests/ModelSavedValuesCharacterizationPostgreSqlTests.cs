using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Characterization (15 Dec 2026, before the model links file is split into real classes): what the editor's write-through
// and read of the model record do today. WriteFieldsAsync stamps the record (FieldsSavedAt, UpdatedAt, Version) and takes
// an emptied warranty only when every card of the model is a draft; SavedFieldsAsync gives the record only once it was
// saved after every card's last change; WriteAttributesAsync gives the model the opened card's card-level set less its
// colour attributes and stamps AttributesSavedAt; SavedAttributesAsync gives the record's set only when the opened card
// still holds it. Each test runs in its own tenant inside a transaction it rolls back.
[Collection("postgres-integration")]
public sealed class ModelSavedValuesCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private sealed record Seed(Tenant Tenant, Guid Brand, DateTimeOffset Now);

    private static Seed AddSeed(AppDbContext db)
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"saved-values-{Guid.NewGuid():N}", DisplayName = "saved values", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var seed = new Seed(tenant, Guid.CreateVersion7(), now);
        db.Tenants.Add(tenant);
        db.Brands.Add(new Brand { Id = seed.Brand, TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        return seed;
    }

    private static Product AddCard(AppDbContext db, Seed seed, string modelCode, string colour, ProductStatus status, int minute)
    {
        var card = new Product
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            Title = $"Kadın {colour} Bluz",
            Description = "Model açıklaması",
            BrandId = seed.Brand,
            VatRate = 10m,
            VatInclusion = "INCLUDED",
            WarrantyMonths = 24,
            DeliveryDays = 1,
            Status = status,
            CreatedAt = seed.Now.AddMinutes(minute),
            UpdatedAt = seed.Now,
            Version = 1,
        };
        db.Products.Add(card);
        var sku = $"{modelCode}-{colour}-M-{Guid.NewGuid():N}"[..40];
        db.ProductVariants.Add(new ProductVariant
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            ProductId = card.Id,
            Sku = sku,
            SkuNormalized = sku.ToUpperInvariant(),
            ModelCode = modelCode,
            OptionSignature = $"Renk: {colour} | Beden: M",
            Desi = 1m,
            Status = status,
            SortOrder = 0,
            CreatedAt = seed.Now,
            UpdatedAt = seed.Now,
            Version = 1,
        });
        return card;
    }

    private static Task<ProductModel> ModelAsync(AppDbContext db, Seed seed, string key) =>
        db.ProductModels.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.ModelCodeKey == key);

    private static Task<List<CatalogCard>> CardsAsync(AppDbContext db, Seed seed) =>
        EffectiveCatalog.Products(db).Where(x => x.TenantId == seed.Tenant.Id).OrderBy(x => x.Id).ToListAsync();

    [PostgreSqlFact]
    public async Task WriteFields_StampsTheRecord_AndTakesAnEmptiedWarrantyOnlyWhenEveryCardIsADraft()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var seed = AddSeed(db);
        var siyah = AddCard(db, seed, "CHR-W1", "Siyah", ProductStatus.Active, 0);
        var mavi = AddCard(db, seed, "CHR-W1", "Mavi", ProductStatus.Draft, 1);
        await db.SaveChangesAsync();
        var before = await ModelAsync(db, seed, "CHR-W1");
        Assert.Equal((24, (DateTimeOffset?)null), (before.WarrantyMonths, before.FieldsSavedAt));
        Assert.Null(await ProductModelSavedValues.SavedFieldsAsync(db, seed.Tenant.Id, before.Id, await CardsAsync(db, seed), "Siyah", CancellationToken.None));

        // One card is active: an emptied warranty is not the model's; the record is stamped as the editor's.
        var saved = seed.Now.AddHours(1);
        await ProductModelSavedValues.WriteFieldsAsync(db, seed.Tenant.Id, mavi.Id, warrantyEmptied: true, saved, CancellationToken.None);
        var stamped = await ModelAsync(db, seed, "CHR-W1");
        Assert.Equal((before.Id, (int?)24, (DateTimeOffset?)saved, saved, before.Version + 1),
            (stamped.Id, stamped.WarrantyMonths, stamped.FieldsSavedAt?.ToUniversalTime(), stamped.UpdatedAt.ToUniversalTime(), stamped.Version));
        var fields = await ProductModelSavedValues.SavedFieldsAsync(db, seed.Tenant.Id, stamped.Id, await CardsAsync(db, seed), "Siyah", CancellationToken.None);
        Assert.NotNull(fields);
        Assert.Equal((stamped.Description, seed.Brand, (int?)24, (int?)1, (decimal?)10m), (fields.Description, fields.BrandId!.Value, fields.WarrantyMonths, fields.DeliveryDays, fields.VatRate));
        Assert.True(ProductModelSavedValues.HoldsSavedFields(stamped, [seed.Now, saved]));
        Assert.False(ProductModelSavedValues.HoldsSavedFields(stamped, [saved.AddTicks(10)]));

        // Every card a draft: the emptied warranty becomes the model's.
        await db.Products.Where(x => x.Id == siyah.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, ProductStatus.Draft));
        await ProductModelSavedValues.WriteFieldsAsync(db, seed.Tenant.Id, mavi.Id, warrantyEmptied: true, saved.AddMinutes(1), CancellationToken.None);
        var emptied = await ModelAsync(db, seed, "CHR-W1");
        Assert.Equal(((int?)null, (DateTimeOffset?)saved.AddMinutes(1), before.Version + 2), (emptied.WarrantyMonths, emptied.FieldsSavedAt?.ToUniversalTime(), emptied.Version));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task SavedAttributes_AreTheRecordsSet_OnlyWhenWrittenAfterEveryCardAndTheOpenedCardHoldsIt()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var seed = AddSeed(db);
        var siyah = AddCard(db, seed, "CHR-A1", "Siyah", ProductStatus.Active, 0);
        var mavi = AddCard(db, seed, "CHR-A1", "Mavi", ProductStatus.Active, 1);
        var renk = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, Code = $"renk-{Guid.NewGuid():N}", Name = "Renk", DataType = AttributeDataType.SingleSelect, CreatedAt = seed.Now, UpdatedAt = seed.Now };
        var kumas = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, Code = $"kumas-{Guid.NewGuid():N}", Name = "Kumaş", DataType = AttributeDataType.SingleSelect, CreatedAt = seed.Now, UpdatedAt = seed.Now };
        db.AttributeDefinitions.AddRange(renk, kumas);
        AttributeValue Value(AttributeDefinition attribute, string text)
        {
            var value = new AttributeValue { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, AttributeId = attribute.Id, Value = text, NormalizedValue = text.ToLowerInvariant() };
            db.AttributeValues.Add(value);
            return value;
        }
        var pamuk = Value(kumas, "Pamuk");
        var keten = Value(kumas, "Keten");
        var siyahRenk = Value(renk, "Siyah");
        void Assign(Product card, AttributeDefinition attribute, AttributeValue value) =>
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ProductId = card.Id, AttributeId = attribute.Id, ValueId = value.Id, Version = 1 });
        Assign(siyah, kumas, pamuk);
        Assign(siyah, renk, siyahRenk);
        Assign(mavi, kumas, pamuk);
        await db.SaveChangesAsync();
        var model = await ModelAsync(db, seed, "CHR-A1");
        (Guid, Guid?, string?, decimal?, bool?)[] opened = [(kumas.Id, pamuk.Id, null, null, null), (renk.Id, siyahRenk.Id, null, null, null)];
        Assert.Null(await ProductModelSavedValues.SavedAttributesAsync(db, seed.Tenant.Id, model.Id, await CardsAsync(db, seed), opened, CancellationToken.None));

        var saved = seed.Now.AddHours(1);
        await ProductModelSavedValues.WriteAttributesAsync(db, seed.Tenant.Id, siyah.Id, saved, CancellationToken.None);
        var stamped = await ModelAsync(db, seed, "CHR-A1");
        Assert.Equal(((DateTimeOffset?)saved, saved, model.Version + 1), (stamped.AttributesSavedAt?.ToUniversalTime(), stamped.UpdatedAt.ToUniversalTime(), stamped.Version));
        // The colour attribute stays the card's: the record holds Kumaş = Pamuk only, and the opened card's Renk is not compared.
        var rows = await ProductModelSavedValues.SavedAttributesAsync(db, seed.Tenant.Id, model.Id, await CardsAsync(db, seed), opened, CancellationToken.None);
        Assert.NotNull(rows);
        Assert.Equal((kumas.Id, (Guid?)pamuk.Id), (Assert.Single(rows).AttributeId, rows[0].ValueId));
        Assert.Null(await ProductModelSavedValues.SavedAttributesAsync(db, seed.Tenant.Id, model.Id, await CardsAsync(db, seed),
            [(kumas.Id, keten.Id, null, null, null)], CancellationToken.None));
        Assert.True(ProductModelSavedValues.HoldsSavedAttributes(saved, [seed.Now, saved]));
        Assert.False(ProductModelSavedValues.HoldsSavedAttributes(null, [seed.Now]));
        Assert.Equal($"{kumas.Id:N}|{pamuk.Id:N}|a|1.5|True", ProductModelSavedValues.AttributeKey(kumas.Id, pamuk.Id, " a ", 1.5000m, true));

        // A second write of the same set replaces nothing but stamps the record again.
        var first = await db.ProductModelAttributes.AsNoTracking().SingleAsync(x => x.ModelId == model.Id);
        await ProductModelSavedValues.WriteAttributesAsync(db, seed.Tenant.Id, siyah.Id, saved.AddMinutes(1), CancellationToken.None);
        Assert.Equal(first.Id, (await db.ProductModelAttributes.AsNoTracking().SingleAsync(x => x.ModelId == model.Id)).Id);
        Assert.Equal(model.Version + 2, (await ModelAsync(db, seed, "CHR-A1")).Version);
        await transaction.RollbackAsync();
    }
}
