using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A model is its brand and its code (owner, 17 Nov 2026: "farklı markalar aynı model kodunu kullanabiliyor"): the same code
// under another brand is that brand's own model, nothing warned about. The brand the products file writes moves the row's
// model with every colour to that brand; it is refused when that brand already has a model of the code (no merge).
[Collection("postgres-integration")]
public sealed class PostgreSqlProductTransferBrandTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string ModelCode = "KENE77";

    private sealed record Seed(Guid TenantId, Guid X, Guid Y, Product A1, Product A2, Product B);

    // A1 and A2: two colours of brand X under the code; B: the same code under brand Y.
    private static async Task<Seed> SeedAsync(AppDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"transfer-brand-{Guid.NewGuid():N}", DisplayName = "transfer brand", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var categoryId = Guid.CreateVersion7();
        var x = Guid.CreateVersion7();
        var y = Guid.CreateVersion7();
        db.Tenants.Add(tenant);
        db.Categories.Add(new Category { Id = categoryId, TenantId = tenant.Id, Name = "Etek", NormalizedName = "ETEK", Path = "Etek", IsLeaf = true, IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Brands.Add(new Brand { Id = x, TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Brands.Add(new Brand { Id = y, TenantId = tenant.Id, Name = "Lavian", NormalizedName = "LAVIAN", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        var a1 = AddCard(db, tenant.Id, categoryId, x, "Siyah", 0);
        var a2 = AddCard(db, tenant.Id, categoryId, x, "Mavi", 1);
        var b = AddCard(db, tenant.Id, categoryId, y, "Gri", 2, ModelCode + "-ESKI");
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE catalog.product_variants SET "ModelCode" = {ModelCode} WHERE "ProductId" = {b.Id}""");
        await ProductModelLinks.ReconcileTenantAsync(db, tenant.Id, DateTimeOffset.UtcNow, CancellationToken.None);
        db.ChangeTracker.Clear();
        return new Seed(tenant.Id, x, y, a1, a2, b);
    }

    private static Product AddCard(AppDbContext db, Guid tenantId, Guid categoryId, Guid brandId, string colour, int minute, string code = ModelCode)
    {
        var now = DateTimeOffset.UtcNow;
        var card = new Product { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = $"Kadın {colour} Etek", Description = "Açıklama", CategoryId = categoryId, BrandId = brandId, VatRate = 10m, VatInclusion = "INCLUDED", DeliveryDays = 1, DefaultListPrice = 900m, DefaultSalePrice = 600m, Status = ProductStatus.Active, CreatedAt = now.AddMinutes(minute), UpdatedAt = now, Version = 1 };
        db.Products.Add(card);
        var index = 0;
        foreach (var size in new[] { "M", "L" })
        {
            var sku = $"{code}-{colour}-{size}-{Guid.NewGuid():N}"[..36];
            var barcode = $"869{Random.Shared.NextInt64(1_000_000_000L, 9_999_999_999L)}";
            db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = card.Id, Sku = sku, SkuNormalized = sku.ToUpperInvariant(), Barcode = barcode, BarcodeNormalized = barcode, ModelCode = code, OptionSignature = $"Renk: {colour} | Beden: {size}", Desi = 1m, DefaultListPrice = 900m, DefaultSalePrice = 600m, Status = ProductStatus.Active, SortOrder = index++, CreatedAt = now, UpdatedAt = now, Version = 1 });
        }
        return card;
    }

    private async Task ApplyAsync(AppDbContext db, Seed seed, params ProductTransferProductChange[] changes)
    {
        var applied = await new ProductTransferService(db, fixture.TimeProvider).ApplyAsync(seed.TenantId, Guid.CreateVersion7(), new ApplyProductTransferCommand([], changes), $"transfer-brand-{Guid.NewGuid():N}", CancellationToken.None);
        Assert.True(applied.Succeeded, applied.Error?.Message);
        db.ChangeTracker.Clear();
    }

    private static Task<Dictionary<Guid, CatalogCard>> CardsAsync(AppDbContext db, Seed seed) =>
        EffectiveCatalog.Products(db).Where(x => x.TenantId == seed.TenantId).ToDictionaryAsync(x => x.Id);

    private static Task<Guid> BrandAsync(AppDbContext db, Seed seed, string normalizedName) =>
        db.Brands.AsNoTracking().Where(x => x.TenantId == seed.TenantId && x.NormalizedName == normalizedName).Select(x => x.Id).SingleAsync();

    private static Task<IssueStatus?> AmbiguityAsync(AppDbContext db, Seed seed) =>
        db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == seed.TenantId && x.Code == ProductModelLinks.AmbiguousCode).Select(x => (IssueStatus?)x.Status).SingleOrDefaultAsync();

    [PostgreSqlFact]
    public async Task ARowRebrandingACard_MovesItsOwnBrandsColours_AndNeverTheOtherBrandsCardOfTheCode()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        Assert.Null(await AmbiguityAsync(db, seed));
        var modelBefore = (await CardsAsync(db, seed))[seed.A1.Id].FamilyId;

        await ApplyAsync(db, seed, new ProductTransferProductChange(seed.A1.Id, 1, null, null, Brand: "Mavera"));

        var z = await BrandAsync(db, seed, "MAVERA");
        var cards = await CardsAsync(db, seed);
        Assert.Equal([z, z], [cards[seed.A1.Id].BrandId, cards[seed.A2.Id].BrandId]);
        Assert.Equal((seed.Y, 1L), (cards[seed.B.Id].BrandId, cards[seed.B.Id].Version));
        // A's model moved to Mavera with both colours, keeping its id; B keeps Lavian's own model of the code; no warning.
        Assert.Equal(modelBefore, cards[seed.A1.Id].FamilyId);
        Assert.NotNull(cards[seed.B.Id].FamilyId);
        Assert.Equal(cards[seed.A1.Id].FamilyId, cards[seed.A2.Id].FamilyId);
        Assert.NotEqual(cards[seed.A1.Id].FamilyId, cards[seed.B.Id].FamilyId);
        Assert.Equal(seed.Y, (await db.ProductModels.AsNoTracking().SingleAsync(x => x.Id == cards[seed.B.Id].FamilyId)).BrandId);
        Assert.Equal(z, (await db.ProductModels.AsNoTracking().SingleAsync(x => x.Id == cards[seed.A1.Id].FamilyId)).BrandId);
        Assert.Null(await AmbiguityAsync(db, seed));
    }

    // Rows giving both brands' models of the code one brand would merge them: refused, nothing written.
    [PostgreSqlFact]
    public async Task RowsGivingBothBrandsModelsOneBrand_AreRefused_NothingIsMerged()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);

        var applied = await new ProductTransferService(db, fixture.TimeProvider).ApplyAsync(seed.TenantId, Guid.CreateVersion7(), new ApplyProductTransferCommand([],
            [new ProductTransferProductChange(seed.A1.Id, 1, null, null, Brand: "Mavera"), new ProductTransferProductChange(seed.B.Id, 1, null, null, Brand: "Mavera")]), $"transfer-merge-{Guid.NewGuid():N}", CancellationToken.None);

        Assert.False(applied.Succeeded);
        Assert.Equal((ModelCodeUniquenessPolicy.BrandCodeTakenCode, 409), (applied.Error!.Code, applied.Error.Status));
        Assert.StartsWith("Bu Markada Aynı Model Kodu Zaten Var", applied.Error.Message);
        db.ChangeTracker.Clear();
        var cards = await CardsAsync(db, seed);
        Assert.Equal((seed.X, seed.X, seed.Y), (cards[seed.A1.Id].BrandId!.Value, cards[seed.A2.Id].BrandId!.Value, cards[seed.B.Id].BrandId!.Value));
        Assert.NotEqual(cards[seed.A1.Id].FamilyId, cards[seed.B.Id].FamilyId);
    }

    // Fails every card UPDATE with a deadlock (40P01) while set.
    private sealed class DeadlockOnCardUpdate : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private static void Check(System.Data.Common.DbCommand command)
        {
            if (command.CommandText.Contains("UPDATE catalog.products", StringComparison.Ordinal))
                throw new Npgsql.PostgresException("deadlock detected", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.DeadlockDetected);
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default) { Check(command); return ValueTask.FromResult(result); }
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default) { Check(command); return ValueTask.FromResult(result); }
    }

    // KATALOG-14 phase D5b review 3: a file whose save meets another save of the same models (40P01 / 40001) is answered
    // with a 409 the owner can act on, not a 500, and nothing of it is written.
    [PostgreSqlFact]
    public async Task AFileMeetingADeadlock_IsAnsweredWithAMeaningfulConflict_AndWritesNothing()
    {
        Seed seed;
        await using (var db = fixture.CreateContext()) seed = await SeedAsync(db);
        await using var plain = fixture.CreateContext();
        await using var failing = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(plain.Database.GetConnectionString()).AddInterceptors(new DeadlockOnCardUpdate()).Options);

        var applied = await new ProductTransferService(failing, fixture.TimeProvider).ApplyAsync(seed.TenantId, Guid.CreateVersion7(), new ApplyProductTransferCommand([],
            [new ProductTransferProductChange(seed.A1.Id, 1, null, 20m)]), $"transfer-deadlock-{Guid.NewGuid():N}", CancellationToken.None);

        Assert.False(applied.Succeeded);
        Assert.Equal((ProductTransferService.LockConflictCode, 409), (applied.Error!.Code, applied.Error.Status));
        var cards = await CardsAsync(plain, seed);
        Assert.All(cards.Values, card => Assert.Equal((1L, 10m), (card.Version, card.VatRate!.Value)));
    }

    // KATALOG-14 phase D5b review 7: a VAT and a desi the file gives one colour reach the model's other colours and sizes,
    // and Ürün Hareketleri records each of them too, marked as applied from the model.
    [PostgreSqlFact]
    public async Task AValueGivenToOneColour_IsRecordedInTheOtherColoursHistory_AsAppliedFromTheModel()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var variant = await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == seed.A1.Id).OrderBy(x => x.SortOrder).FirstAsync();
        var applied = await new ProductTransferService(db, fixture.TimeProvider).ApplyAsync(seed.TenantId, Guid.CreateVersion7(), new ApplyProductTransferCommand(
            [new ProductTransferChange(variant.Id, variant.Version, false, null, true, 3m)], [new ProductTransferProductChange(seed.A1.Id, 1, null, 20m)]), $"transfer-history-{Guid.NewGuid():N}", CancellationToken.None);
        Assert.True(applied.Succeeded, applied.Error?.Message);
        db.ChangeTracker.Clear();

        var otherSizes = await db.ProductVariants.AsNoTracking().Where(x => (x.ProductId == seed.A1.Id || x.ProductId == seed.A2.Id) && x.Id != variant.Id).Select(x => x.Id).ToListAsync();
        Assert.Equal(3, otherSizes.Count);
        var history = await db.ProductChangeEntries.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToListAsync();
        // The file's own colour and size: no note.
        Assert.Contains(history, x => x.ProductId == seed.A1.Id && x.VariantId == null && x.Field == ProductChangeFields.VatRate && x.Note == null);
        Assert.Contains(history, x => x.VariantId == variant.Id && x.Field == ProductChangeFields.Desi && x.Note == null);
        // The other colour's VAT and every other size's desi, applied from the model.
        Assert.Contains(history, x => x.ProductId == seed.A2.Id && x.VariantId == null && x.Field == ProductChangeFields.VatRate && x.Note == ProductTransferService.ModelAppliedNote);
        Assert.All(otherSizes, id => Assert.Contains(history, x => x.VariantId == id && x.Field == ProductChangeFields.Desi && x.NewValue == ThreeDesiShown && x.Note == ProductTransferService.ModelAppliedNote));
        Assert.All(await EffectiveCatalog.Variants(db).Where(x => x.ProductId == seed.A1.Id || x.ProductId == seed.A2.Id).ToListAsync(), x => Assert.Equal(3m, x.Desi));
    }

    private static readonly string? ThreeDesiShown = ProductFieldChangeRecorder.Display(ProductChangeFields.Desi, 3m);

    // KATALOG-3: the server refuses, as the preview does, a file whose rows give two cards of one model two names (the
    // colour word aside) or two VAT rates, and writes nothing.
    [PostgreSqlTheory]
    [InlineData("Kadın Siyah Midi Etek", "Kadın Mavi Kısa Etek", null, null)]
    [InlineData(null, null, "20", "18")]
    public async Task TwoCardsOfAModelAskingForTwoValues_AreRefused(string? firstTitle, string? secondTitle, string? firstVat, string? secondVat)
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        decimal? Vat(string? text) => text is null ? null : decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

        var applied = await new ProductTransferService(db, fixture.TimeProvider).ApplyAsync(seed.TenantId, Guid.CreateVersion7(), new ApplyProductTransferCommand([],
            [new ProductTransferProductChange(seed.A1.Id, 1, firstTitle, Vat(firstVat)), new ProductTransferProductChange(seed.A2.Id, 1, secondTitle, Vat(secondVat))]),
            $"transfer-mixed-{Guid.NewGuid():N}", CancellationToken.None);

        Assert.False(applied.Succeeded);
        Assert.Equal((ProductTransferService.ModelFieldMixedCode, 422), (applied.Error!.Code, applied.Error.Status));
        var label = firstTitle is null ? "KDV oranı" : "ürün adı";
        Assert.EndsWith($") satırlarında farklı {label} var; {label} modelin tüm renklerinde aynıdır, tüm satırlara aynı değeri yazın. "
            + "Hiçbir değişiklik kaydedilmedi; dosyayı düzeltip yeniden yükleyin.", applied.Error.Message, StringComparison.Ordinal);
        db.ChangeTracker.Clear();
        var cards = await CardsAsync(db, seed);
        Assert.All(cards.Values, card => Assert.Equal((1L, 10m), (card.Version, card.VatRate!.Value)));
    }

    [PostgreSqlFact]
    public async Task TwoCardsOfAModelNamingTheSameModelInTheirOwnColours_AreWritten()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);

        await ApplyAsync(db, seed,
            new ProductTransferProductChange(seed.A1.Id, 1, "Kadın Siyah Midi Etek", 20m),
            new ProductTransferProductChange(seed.A2.Id, 1, "Kadın Mavi Midi Etek", 20m));

        var cards = await CardsAsync(db, seed);
        Assert.Equal(("Kadın Siyah Midi Etek", "Kadın Mavi Midi Etek"), (cards[seed.A1.Id].Title, cards[seed.A2.Id].Title));
        Assert.Equal([20m, 20m], [cards[seed.A1.Id].VatRate, cards[seed.A2.Id].VatRate]);
    }

    // A row giving Lavian's model of the code Ravencia, which already has a model of the code: refused with a clear message,
    // nothing merged or written.
    [PostgreSqlFact]
    public async Task ARowGivingAModelABrandThatHoldsItsCode_IsRefused_NothingIsMerged()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);

        var applied = await new ProductTransferService(db, fixture.TimeProvider).ApplyAsync(seed.TenantId, Guid.CreateVersion7(), new ApplyProductTransferCommand([],
            [new ProductTransferProductChange(seed.B.Id, 1, null, null, Brand: "Ravencia")]), $"transfer-merge-{Guid.NewGuid():N}", CancellationToken.None);

        Assert.False(applied.Succeeded);
        Assert.Equal((ModelCodeUniquenessPolicy.BrandCodeTakenCode, "Bu Markada Aynı Model Kodu Zaten Var (Ravencia, KENE77); modelin markası değiştirilmedi, hiçbir şey birleştirilmedi."), (applied.Error!.Code, applied.Error.Message));
        db.ChangeTracker.Clear();
        var cards = await CardsAsync(db, seed);
        Assert.Equal((seed.Y, 1L), (cards[seed.B.Id].BrandId!.Value, cards[seed.B.Id].Version));
        Assert.Equal((seed.X, 1L, seed.X, 1L), (cards[seed.A1.Id].BrandId!.Value, cards[seed.A1.Id].Version, cards[seed.A2.Id].BrandId!.Value, cards[seed.A2.Id].Version));
    }
    // 21-4: a file that parts a model's colours (two new codes, or a draft colour's code removed) and gives one of them a new
    // VAT, name or description would write that value to the colour leaving too: refused in the preview and at the apply. The
    // codes alone go through, and the value sent afterwards stays with its own colour.
    [PostgreSqlTheory]
    [InlineData("N1", "N2")]
    [InlineData("", "sil")]
    public async Task AFilePartingAModelsColours_TakesNoModelFieldWithIt(string blackCode, string blueCode)
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        (await db.Products.SingleAsync(x => x.Id == seed.A2.Id)).Status = ProductStatus.Draft; // only a draft may lose its code
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var rows = await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == seed.A1.Id || x.ProductId == seed.A2.Id).OrderBy(x => x.SortOrder).ToListAsync();
        var service = new ProductTransferService(db, fixture.TimeProvider);
        async Task<ProductTransferImportPreview> PreviewAsync(bool codes, string blueFields)
        {
            var csv = "Stok Kodu;Model Kodu;Ürün Adı;Açıklama;KDV Oranı\r\n" + string.Concat(rows.Select(x => x.ProductId == seed.A1.Id
                ? $"{x.Sku};{(codes ? blackCode : "")};;;\r\n" : $"{x.Sku};{(codes ? blueCode : "")};{blueFields}\r\n"));
            var preview = await service.PreviewAsync(seed.TenantId, "urunler.csv", new MemoryStream(System.Text.Encoding.UTF8.GetBytes(csv)),
                [ProductTransferFields.ModelCode, ProductTransferFields.Title, ProductTransferFields.Description, ProductTransferFields.Vat], CancellationToken.None);
            Assert.True(preview.Succeeded, preview.Error?.Message);
            return preview.Value!;
        }
        Task<ServiceResult<ProductTransferApplyResult>> SendAsync(IReadOnlyList<ProductTransferChange> changes, IReadOnlyList<ProductTransferProductChange>? fields) =>
            service.ApplyAsync(seed.TenantId, Guid.CreateVersion7(), new ApplyProductTransferCommand(changes, fields ?? []), $"transfer-split-{Guid.NewGuid():N}", CancellationToken.None);

        foreach (var field in new[] { ";;%20", "Kadın Mavi Midi Etek;;", ";Yeni metin;" })
        {
            var refused = await PreviewAsync(true, field);
            Assert.Empty(refused.Changes);
            Assert.Empty(refused.ProductChanges!);
            Assert.All(refused.Rows, row => Assert.Equal("ERROR", row.Outcome));
            Assert.StartsWith("Aynı modelin (KENE77) renklerine farklı model kodu yazılmış ya da bir rengin model kodu silinmiş (satır ", refused.Rows[0].Message, StringComparison.Ordinal);
        }

        var codesOnly = await PreviewAsync(true, ";;");
        Assert.All(codesOnly.Rows, row => Assert.Equal("UPDATE", row.Outcome));
        var forced = await SendAsync(codesOnly.Changes, [new ProductTransferProductChange(seed.A2.Id, await VersionAsync(db, seed.A2.Id), null, 20m)]);
        Assert.Equal((ProductTransferService.ModelFieldMixedCode, 422), (forced.Error?.Code, forced.Error?.Status));
        db.ChangeTracker.Clear();
        Assert.All((await CardsAsync(db, seed)).Values, card => Assert.Equal(10m, card.VatRate));

        var coded = await SendAsync(codesOnly.Changes, null);
        Assert.True(coded.Succeeded, coded.Error?.Message);
        db.ChangeTracker.Clear();
        var later = await PreviewAsync(false, "Kadın Mavi Midi Etek;Yeni metin;%20");
        var valued = await SendAsync(later.Changes, later.ProductChanges);
        Assert.True(valued.Succeeded, valued.Error?.Message);
        db.ChangeTracker.Clear();
        var cards = await CardsAsync(db, seed);
        Assert.Equal(("Kadın Siyah Etek", "Açıklama", 10m), (cards[seed.A1.Id].Title, cards[seed.A1.Id].Description, cards[seed.A1.Id].VatRate));
        Assert.Equal(("Kadın Mavi Midi Etek", "Yeni metin", 20m), (cards[seed.A2.Id].Title, cards[seed.A2.Id].Description, cards[seed.A2.Id].VatRate));
    }

    private static Task<long> VersionAsync(AppDbContext db, Guid productId) => db.Products.AsNoTracking().Where(x => x.Id == productId).Select(x => x.Version).SingleAsync();
}
