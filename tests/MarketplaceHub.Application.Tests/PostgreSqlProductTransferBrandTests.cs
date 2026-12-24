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
    private static async Task<Seed> SeedAsync(AppDbContext db, bool blueFirst = false)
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
        var early = blueFirst ? AddCard(db, tenant.Id, categoryId, x, "Mavi", 0) : null;
        var a1 = AddCard(db, tenant.Id, categoryId, x, "Siyah", 0);
        var a2 = early ?? AddCard(db, tenant.Id, categoryId, x, "Mavi", 1);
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

    // U-5: the brand the file opens is named in Ürün Hareketleri, not "Silinmiş kayıt".
    [PostgreSqlFact]
    public async Task ABrandTheFileOpens_IsNamedInTheHistory()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        await ApplyAsync(db, seed, new ProductTransferProductChange(seed.A1.Id, 1, null, null, Brand: "Mavera"));

        var history = await db.ProductChangeEntries.AsNoTracking().Where(x => x.TenantId == seed.TenantId && x.Field == ProductChangeFields.Brand).ToListAsync();
        Assert.Equal(2, history.Count);
        Assert.All(history, x => Assert.Equal(("Ravencia", "Mavera"), (x.PreviousValue, x.NewValue)));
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
    // value of a field of the model would write that value to the colours leaving too: refused in the preview and at the apply.
    // The codes alone go through, and the value sent afterwards stays with its own colour.
    [PostgreSqlTheory]
    [InlineData("N1", "N2", "N1")]
    [InlineData("KENE77", "sil", "KENE77")]
    public async Task AFilePartingAModelsColours_TakesNoModelFieldWithIt(string blackCode, string blueCode, string greenCode)
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var yesil = await AddGreenAsync(db, seed);
        (await db.Products.SingleAsync(x => x.Id == seed.A2.Id)).Status = ProductStatus.Draft; // only a draft may lose its code
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var rows = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == seed.TenantId && x.ProductId != seed.B.Id).OrderBy(x => x.SortOrder).ToListAsync();
        var service = new ProductTransferService(db, fixture.TimeProvider);
        async Task<ProductTransferImportPreview> PreviewAsync(bool codes, string blueFields)
        {
            var csv = "Stok Kodu;Model Kodu;Ürün Adı;Marka;KDV Oranı;Desi;Açıklama\r\n" + string.Concat(rows.Select(x => x.ProductId != seed.A2.Id
                ? $"{x.Sku};{(!codes ? "" : x.ProductId == yesil.Id ? greenCode : blackCode)};;;;;\r\n" : $"{x.Sku};{(codes ? blueCode : "")};{blueFields}\r\n"));
            var preview = await service.PreviewAsync(seed.TenantId, "urunler.csv", new MemoryStream(System.Text.Encoding.UTF8.GetBytes(csv)),
                [ProductTransferFields.ModelCode, ProductTransferFields.Title, ProductTransferFields.Brand, ProductTransferFields.Vat, ProductTransferFields.Desi, ProductTransferFields.Description], CancellationToken.None);
            Assert.True(preview.Succeeded, preview.Error?.Message);
            return preview.Value!;
        }
        async Task<ServiceResult<ProductTransferApplyResult>> SendAsync(IReadOnlyList<ProductTransferChange> changes, IReadOnlyList<ProductTransferProductChange>? fields)
        {
            var sent = await service.ApplyAsync(seed.TenantId, Guid.CreateVersion7(), new ApplyProductTransferCommand(changes, fields ?? []), $"transfer-split-{Guid.NewGuid():N}", CancellationToken.None);
            db.ChangeTracker.Clear();
            return sent;
        }
        async Task<string> ShownAsync(Guid id)
        {
            var card = (await CardsAsync(db, seed))[id];
            var desi = await EffectiveCatalog.Variants(db).Where(x => x.ProductId == id).Select(x => x.Desi).Distinct().SingleAsync();
            return FormattableString.Invariant($"{card.Title}|{card.BrandId == seed.X}|{card.VatRate:0}|{desi:0}|{card.Description}");
        }

        var codesOnly = await PreviewAsync(true, ";;;;");
        Assert.All(codesOnly.Rows, row => Assert.NotEqual("ERROR", row.Outcome));
        foreach (var (cells, label) in new[] { ("Kadın Mavi Midi Etek;;;;", "Ürün Adı"), (";Mavera;;;", "Marka"), (";;%20;;", "KDV Oranı"), (";;;4;", "Desi"), (";;;;Yeni metin", "Açıklama"), ("Kadın Mavi Midi Etek;;;4;", "Ürün Adı, Desi") })
        {
            const string start = "Aynı modelin (KENE77) renklerine farklı model kodu yazılmış ya da bir rengin model kodu silinmiş";
            var end = $"; böyle bir dosyada şunlar değiştirilemez: {label}. Önce yalnız model kodlarını yükleyin, öteki değişiklikleri ayrı bir dosyayla yapın.";
            var refused = await PreviewAsync(true, cells);
            Assert.Empty(refused.Changes);
            Assert.Empty(refused.ProductChanges!);
            Assert.All(refused.Rows, row => Assert.Contains(row.Outcome, new[] { "ERROR", "UNCHANGED" }));
            Assert.StartsWith(start + " (satır ", refused.Rows[0].Message, StringComparison.Ordinal);
            Assert.EndsWith(end, refused.Rows[0].Message, StringComparison.Ordinal);

            // A client that joins the two previews itself is refused at the apply.
            var value = await PreviewAsync(false, cells);
            var desiOf = value.Changes.Where(change => change.SetDesi).ToDictionary(change => change.VariantId, change => change.Desi);
            var forced = await SendAsync([.. codesOnly.Changes.Select(change => desiOf.TryGetValue(change.VariantId, out var desi) ? change with { SetDesi = true, Desi = desi } : change)], value.ProductChanges);
            Assert.Equal((ProductTransferService.ModelFieldMixedCode, 422, start + end + " Hiçbir değişiklik kaydedilmedi."), (forced.Error?.Code, forced.Error?.Status, forced.Error?.Message));
        }
        Assert.Equal("Kadın Mavi Etek|True|10|1|Açıklama", await ShownAsync(seed.A2.Id));
        Assert.Equal("Kadın Yeşil Etek|True|10|1|Açıklama", await ShownAsync(yesil.Id));

        var coded = await SendAsync(codesOnly.Changes, null);
        Assert.True(coded.Succeeded, coded.Error?.Message);
        var later = await PreviewAsync(false, "Kadın Mavi Midi Etek;Mavera;%20;4;Yeni metin");
        var valued = await SendAsync(later.Changes, later.ProductChanges);
        Assert.True(valued.Succeeded, valued.Error?.Message);
        Assert.Equal("Kadın Mavi Midi Etek|False|20|4|Yeni metin", await ShownAsync(seed.A2.Id));
        Assert.Equal("Kadın Siyah Etek|True|10|1|Açıklama", await ShownAsync(seed.A1.Id));
        Assert.Equal("Kadın Yeşil Etek|True|10|1|Açıklama", await ShownAsync(yesil.Id));
    }

    private static async Task<Product> AddGreenAsync(AppDbContext db, Seed seed)
    {
        var green = AddCard(db, seed.TenantId, await db.Categories.Where(x => x.TenantId == seed.TenantId).Select(x => x.Id).SingleAsync(), seed.X, "Yeşil", 3);
        await db.SaveChangesAsync();
        return green;
    }

    private static async Task<string> CodesOfAsync(AppDbContext db, Guid cardId) =>
        string.Join("|", await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == cardId).Select(x => x.ModelCode ?? "").Distinct().ToListAsync());

    // The rows of a file: the stock codes of a colour's sizes, each with its cells.
    private static async Task<string> RowsAsync(AppDbContext db, Guid cardId, string cells) =>
        string.Concat((await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == cardId).OrderBy(x => x.SortOrder).Select(x => x.Sku).ToListAsync()).Select(sku => $"{sku};{cells}\r\n"));

    private async Task<ProductTransferImportPreview> PreviewFileAsync(AppDbContext db, Seed seed, string column, string field, string rows, params string[] more)
    {
        var preview = await new ProductTransferService(db, fixture.TimeProvider).PreviewAsync(seed.TenantId, "urunler.csv",
            new MemoryStream(System.Text.Encoding.UTF8.GetBytes($"Stok Kodu;{column}\r\n{rows}")), [field, .. more], CancellationToken.None);
        Assert.True(preview.Succeeded, preview.Error?.Message);
        return preview.Value!;
    }

    private async Task<ServiceResult<ProductTransferApplyResult>> ApplyPreviewAsync(AppDbContext db, Seed seed, IReadOnlyList<ProductTransferChange> changes)
    {
        var applied = await new ProductTransferService(db, fixture.TimeProvider).ApplyAsync(seed.TenantId, Guid.CreateVersion7(), new ApplyProductTransferCommand(changes, []), $"transfer-split-{Guid.NewGuid():N}", CancellationToken.None);
        db.ChangeTracker.Clear();
        return applied;
    }

    // 21-4: a file giving a model's colours two codes must give every colour one: a colour left out, or one whose row keeps the
    // old code, would follow whichever new code is written first. An archived colour is not asked for.
    [PostgreSqlTheory]
    [InlineData(null)]
    [InlineData("KENE77")]
    public async Task AFileGivingTheColoursTwoCodes_MustGiveEveryColourOne(string? greenCode)
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var green = await AddGreenAsync(db, seed);
        db.ChangeTracker.Clear();
        var rows = await RowsAsync(db, seed.A1.Id, "N1") + await RowsAsync(db, seed.A2.Id, "N2") + (greenCode is null ? "" : await RowsAsync(db, green.Id, greenCode));

        var preview = await PreviewFileAsync(db, seed, "Model Kodu", ProductTransferFields.ModelCode, rows);
        Assert.Empty(preview.Changes);
        const string end = "; ama şu renklere dosyada yeni model kodu yazılmamış: Yeşil. Bu modelin bütün renklerini dosyaya ekleyin ve her birine yeni model kodunu yazın.";
        Assert.Equal("Aynı modelin (KENE77) renklerine farklı model kodu yazılmış ya da bir rengin model kodu silinmiş (satır 2, 3, 4, 5)" + end, preview.Rows[0].Message);

        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == seed.A1.Id || x.ProductId == seed.A2.Id).ToListAsync();
        ProductTransferChange[] changes = [.. variants.Select(x => new ProductTransferChange(x.Id, x.Version, false, null, false, null, SetModelCode: true, ModelCode: x.ProductId == seed.A1.Id ? "N1" : "N2"))];
        var forced = await ApplyPreviewAsync(db, seed, changes);
        Assert.Equal((ProductTransferService.ModelFieldMixedCode, 422), (forced.Error?.Code, forced.Error?.Status));
        Assert.EndsWith(end + " Hiçbir değişiklik kaydedilmedi.", forced.Error!.Message, StringComparison.Ordinal);
        foreach (var card in new[] { seed.A1.Id, seed.A2.Id, green.Id }) Assert.Equal(ModelCode, await CodesOfAsync(db, card));

        (await db.Products.SingleAsync(x => x.Id == green.Id)).Status = ProductStatus.Archived;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var archived = await PreviewFileAsync(db, seed, "Model Kodu", ProductTransferFields.ModelCode, rows);
        var parted = await ApplyPreviewAsync(db, seed, [.. archived.Changes.Where(change => changes.Any(asked => asked.VariantId == change.VariantId))]);
        Assert.True(parted.Succeeded, parted.Error?.Message);
        Assert.Equal(("N1", "N2"), (await CodesOfAsync(db, seed.A1.Id), await CodesOfAsync(db, seed.A2.Id)));
    }

    // 21-4: a draft colour's code removed moves no other colour: the colours the file leaves out, or whose code cell is empty, are
    // not asked for and keep their code. Beside a new code they are, since the new one would move them.
    [PostgreSqlFact]
    public async Task AFileRemovingAColoursCode_AsksForTheOtherColoursOnlyBesideANewCode()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var green = await AddGreenAsync(db, seed);
        (await db.Products.SingleAsync(x => x.Id == seed.A2.Id)).Status = ProductStatus.Draft;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var blue = await RowsAsync(db, seed.A2.Id, "sil");

        var both = await PreviewFileAsync(db, seed, "Model Kodu", ProductTransferFields.ModelCode, blue + await RowsAsync(db, seed.A1.Id, "N1"));
        Assert.Empty(both.Changes);
        Assert.Contains("yeni model kodu yazılmamış: Yeşil. ", both.Rows[0].Message, StringComparison.Ordinal);

        var alone = await PreviewFileAsync(db, seed, "Model Kodu", ProductTransferFields.ModelCode, blue + await RowsAsync(db, seed.A1.Id, ""));
        Assert.Equal((2, 0), (alone.ModelCodeClears, alone.Errors));
        Assert.True((await ApplyPreviewAsync(db, seed, alone.Changes)).Succeeded);
        Assert.Equal((ModelCode, "", ModelCode), (await CodesOfAsync(db, seed.A1.Id), await CodesOfAsync(db, seed.A2.Id), await CodesOfAsync(db, green.Id)));
    }

    // 21-4: an archived colour the file names, in the preview and at the apply alike. Its code counts beside the others': a colour on
    // sale left out is asked for, and colours on sale take no field with them.
    [PostgreSqlTheory]
    [InlineData("N2", "", null)]
    [InlineData(null, "", "ama şu renklere dosyada yeni model kodu yazılmamış: Yeşil. ")]
    [InlineData("N2", "%20", "böyle bir dosyada şunlar değiştirilemez: KDV Oranı. ")]
    public async Task AnArchivedColourTheFileNames_CountsTheSameInThePreviewAndAtTheApply(string? greenCode, string vat, string? refusal)
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var green = await AddGreenAsync(db, seed);
        await ArchiveAsync(db, seed.A1.Id);
        async Task<string> FileAsync(string blueVat) => await RowsAsync(db, seed.A1.Id, "N1;") + await RowsAsync(db, seed.A2.Id, $"N2;{blueVat}") + (greenCode is null ? "" : await RowsAsync(db, green.Id, $"{greenCode};"));

        var preview = await PreviewFileAsync(db, seed, "Model Kodu;KDV Oranı", ProductTransferFields.ModelCode, await FileAsync(vat), ProductTransferFields.Vat);
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == seed.A1.Id || x.ProductId == seed.A2.Id || greenCode != null && x.ProductId == green.Id).ToListAsync();
        var applied = await new ProductTransferService(db, fixture.TimeProvider).ApplyAsync(seed.TenantId, Guid.CreateVersion7(), new ApplyProductTransferCommand(
            [.. variants.Select(x => new ProductTransferChange(x.Id, x.Version, false, null, false, null, SetModelCode: true, ModelCode: x.ProductId == seed.A1.Id ? "N1" : "N2"))],
            vat.Length == 0 ? [] : [new ProductTransferProductChange(seed.A2.Id, (await CardsAsync(db, seed))[seed.A2.Id].Version, null, 20m)]), "transfer-archived", CancellationToken.None);
        db.ChangeTracker.Clear();

        Assert.Equal((refusal is null, refusal is null), (preview.Changes.Count == variants.Count, applied.Succeeded));
        if (refusal is null) { Assert.Equal(("N1", "N2", "N2"), (await CodesOfAsync(db, seed.A1.Id), await CodesOfAsync(db, seed.A2.Id), await CodesOfAsync(db, green.Id))); return; }
        Assert.Empty(preview.Changes);
        Assert.Contains(refusal, preview.Rows[0].Message, StringComparison.Ordinal);
        Assert.Contains(refusal, applied.Error!.Message, StringComparison.Ordinal);
    }

    // The one colour on sale beside an archived one the file names: neither takes the other's value, so nothing is refused.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnArchivedColourAndTheOneOnSale_KeepTheirOwnValues(bool archivedRowChanges)
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        await ArchiveAsync(db, seed.A1.Id);
        var (changed, other) = archivedRowChanges ? (seed.A1.Id, seed.A2.Id) : (seed.A2.Id, seed.A1.Id);
        const string values = ";Yeni Etek;Mavera;%20;4;Yeni metin";
        string Cells(Guid card, string code) => code + (card == changed ? values : ";;;;;");
        var preview = await PreviewFileAsync(db, seed, "Model Kodu;Ürün Adı;Marka;KDV Oranı;Desi;Açıklama", ProductTransferFields.ModelCode,
            await RowsAsync(db, seed.A1.Id, Cells(seed.A1.Id, "N1")) + await RowsAsync(db, seed.A2.Id, Cells(seed.A2.Id, "N2")),
            ProductTransferFields.Title, ProductTransferFields.Brand, ProductTransferFields.Vat, ProductTransferFields.Desi, ProductTransferFields.Description);
        Assert.Equal(4, preview.Changes.Count);
        var before = (await CardsAsync(db, seed))[other];
        var applied = await new ProductTransferService(db, fixture.TimeProvider).ApplyAsync(seed.TenantId, Guid.CreateVersion7(), new ApplyProductTransferCommand(preview.Changes, preview.ProductChanges), "transfer-archived", CancellationToken.None);
        Assert.True(applied.Succeeded, applied.Error?.Message);
        db.ChangeTracker.Clear();
        var cards = await CardsAsync(db, seed);
        var desis = await EffectiveCatalog.Variants(db).Where(x => x.TenantId == seed.TenantId).Select(x => new { x.ProductId, x.Desi }).Distinct().ToDictionaryAsync(x => x.ProductId, x => x.Desi);
        Assert.Equal((before.Title, before.BrandId, 10m, before.Description, 1m), (cards[other].Title, cards[other].BrandId, cards[other].VatRate, cards[other].Description, desis[other]));
        Assert.Equal(("Yeni Etek", 20m, "Yeni metin", 4m), (cards[changed].Title, cards[changed].VatRate, cards[changed].Description, desis[changed]));
        Assert.NotEqual(before.BrandId, cards[changed].BrandId);
    }

    private static async Task ArchiveAsync(AppDbContext db, Guid cardId)
    {
        (await db.Products.SingleAsync(x => x.Id == cardId)).Status = ProductStatus.Archived;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    // One new code moves the whole model, the colours the file leaves out too (Bölüm 3.3); a code written in two spellings is one
    // code, and the colours left out take the same spelling whatever order the cards were added in.
    [PostgreSqlFact]
    public async Task OneNewCode_MovesTheColoursTheFileLeavesOut_TheSameWayInAnyOrder()
    {
        foreach (var blueFirst in new[] { false, true })
        {
            await using var db = fixture.CreateContext();
            var seed = await SeedAsync(db, blueFirst);
            var green = await AddGreenAsync(db, seed);
            db.ChangeTracker.Clear();
            var preview = await PreviewFileAsync(db, seed, "Model Kodu", ProductTransferFields.ModelCode, await RowsAsync(db, seed.A1.Id, "MZ 5") + await RowsAsync(db, seed.A2.Id, "MZ-5"));
            var applied = await ApplyPreviewAsync(db, seed, preview.Changes);
            Assert.True(applied.Succeeded, applied.Error?.Message);
            Assert.Equal("MZ 5", await CodesOfAsync(db, green.Id));
            Assert.Equal(ModelCode, await CodesOfAsync(db, seed.B.Id)); // another brand's model of the code
            var cards = await CardsAsync(db, seed);
            Assert.Equal((cards[seed.A1.Id].FamilyId, cards[seed.A1.Id].FamilyId), (cards[seed.A2.Id].FamilyId, cards[green.Id].FamilyId));

            var one = await PreviewFileAsync(db, seed, "Model Kodu", ProductTransferFields.ModelCode, await RowsAsync(db, seed.A2.Id, "MZ6"));
            Assert.True((await ApplyPreviewAsync(db, seed, one.Changes)).Succeeded);
            foreach (var card in new[] { seed.A1.Id, seed.A2.Id, green.Id }) Assert.Equal("MZ6", await CodesOfAsync(db, card));
        }
    }

    // Any save giving two colours two codes (not only a file) sends the colours it does not name to the same one, whatever order the
    // cards were added in.
    [PostgreSqlFact]
    public async Task TwoCodesInOneSave_SendTheOtherColoursToTheSameOne_InAnyOrder()
    {
        foreach (var blueFirst in new[] { false, true })
        {
            await using var db = fixture.CreateContext();
            var seed = await SeedAsync(db, blueFirst);
            var green = await AddGreenAsync(db, seed);
            foreach (var variant in await db.ProductVariants.Where(x => x.ProductId == seed.A1.Id || x.ProductId == seed.A2.Id).ToListAsync())
                variant.ModelCode = variant.ProductId == seed.A1.Id ? "N1" : "N2";
            await db.SaveChangesAsync();
            Assert.Equal("N1", await CodesOfAsync(db, green.Id));
        }
    }

    // The desi is the model's and no save empties it: "sil" is refused on a draft too, in the preview and at the apply.
    [PostgreSqlFact]
    public async Task ADesiCannotBeRemovedByAFile_OnADraftNeither()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var draft = await db.Products.SingleAsync(x => x.Id == seed.B.Id); // a model of one colour
        draft.Status = ProductStatus.Draft;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var preview = await PreviewFileAsync(db, seed, "Desi", ProductTransferFields.Desi, await RowsAsync(db, seed.B.Id, "sil"));
        Assert.Empty(preview.Changes);
        Assert.Equal(0, preview.DesiClears);
        Assert.All(preview.Rows, row => Assert.Equal(("ERROR", "Desi silinemez; yeni desiyi yazın ya da hücreyi boş bırakın."), (row.Outcome, row.Message)));

        var forced = await ApplyPreviewAsync(db, seed, [.. (await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == seed.B.Id).ToListAsync()).Select(x => new ProductTransferChange(x.Id, x.Version, false, null, true, null))]);
        Assert.Equal(("PRODUCT_TRANSFER_REQUIRED_FIELD", 422), (forced.Error?.Code, forced.Error?.Status));
        Assert.All(await EffectiveCatalog.Variants(db).Where(x => x.ProductId == seed.B.Id).ToListAsync(), x => Assert.Equal(1m, x.Desi));
    }
}
