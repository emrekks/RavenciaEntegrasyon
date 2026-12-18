using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Application.Tests;

// A store on one marketplace with linked models, for the sale-status tests: the service that queues, the worker that runs the
// job and a marketplace that answers as told. No request leaves the process.
internal sealed class SaleStatusStore(PostgreSqlTenantIsolationFixture fixture, string platform)
{
    internal sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal sealed record Card(Guid Id, string Model, string Color, IReadOnlyList<(Guid VariantId, string Sku)> Variants);

    public Clock Time { get; } = new(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero));
    public Guid TenantId { get; } = Guid.CreateVersion7();
    public Guid UserId { get; } = Guid.CreateVersion7();
    public PlatformConnection Connection { get; private set; } = null!;
    public List<Card> Cards { get; } = [];
    public Marketplace Port { get; } = new();
    private Guid brandId;
    private long variantNumber = 1_013_134_900;

    public async Task<SaleStatusStore> OpenAsync(string status = "ACTIVE", bool writes = true, bool manualWrites = true)
    {
        var now = Time.Now;
        brandId = Guid.CreateVersion7();
        Connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platform,
            Environment = "PRODUCTION",
            DisplayName = MarketplaceDisplayNames.Of(platform, platform),
            ExternalStoreId = $"store-{Guid.NewGuid():N}",
            Status = status,
            ApiVersion = "v1",
            SettingsJson = writes ? """{"ExternalWritesEnabled":true}""" : """{"ExternalWritesEnabled":false}""",
            Version = 1
        };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(new Tenant { Id = TenantId, Code = $"sale-{Guid.NewGuid():N}", DisplayName = "sale", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Brands.Add(new Brand { Id = brandId, TenantId = TenantId, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.PlatformConnections.Add(Connection);
        db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = TenantId, ConnectionId = Connection.Id, ResourceType = MarketplaceExternalWritePolicies.Manual, Enabled = manualWrites, IntervalSeconds = 0 });
        await db.SaveChangesAsync();
        return this;
    }

    // A model's colour cards, two sizes each, linked to the store. number: the marketplace's product number, on the first card
    // only (a PTT AVM product is linked to one of its cards). saleState: what the store's list said last night. productCode: the
    // product's own barcode there when it is not the model code. barcodeOf: the marketplace keeps its own variant id in the link and
    // the barcode beside it (Trendyol); null leaves the link without one. reason: the listed closure's reason.
    public async Task<List<Card>> AddModelAsync(string model, string[] colors, string? number, string? saleState, bool linked = true, ProductStatus status = ProductStatus.Active, string offerStatus = "ACTIVE",
        Guid? brand = null, string? productCode = null, Func<string, string?>? barcodeOf = null, string? reason = null)
    {
        var now = Time.Now;
        var added = new List<Card>();
        await using var db = fixture.CreateContext();
        foreach (var (color, index) in colors.Select((color, index) => (color, index)))
        {
            var card = new Product { Id = Guid.CreateVersion7(), TenantId = TenantId, BrandId = brand ?? brandId, Title = $"{model} {color}", Description = "Açıklama", Status = status, CreatedAt = now.AddMinutes(index), UpdatedAt = now, VatRate = 10m, VatInclusion = "INCLUDED" };
            db.Products.Add(card);
            var variants = new List<(Guid, string)>();
            foreach (var (size, order) in new[] { "M", "L" }.Select((size, order) => (size, order)))
            {
                var sku = $"{model}-{color[..1]}{size}-{TenantId.ToString("N")[..6]}".ToUpperInvariant();
                var variant = new ProductVariant
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = TenantId,
                    ProductId = card.Id,
                    Sku = sku,
                    SkuNormalized = sku,
                    Barcode = sku,
                    BarcodeNormalized = sku,
                    ModelCode = model,
                    SortOrder = order,
                    OptionSignature = $"Renk: {color} | Beden: {size}",
                    DefaultListPrice = 100m,
                    DefaultSalePrice = 100m,
                    Desi = 1m,
                    Status = status,
                    CreatedAt = now,
                    UpdatedAt = now,
                    Version = 1
                };
                db.ProductVariants.Add(variant);
                variants.Add((variant.Id, sku));
                db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = TenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 5m, Available = 5m, ProjectionVersion = 3, Version = 1 });
                if (!linked) continue;
                var barcode = barcodeOf?.Invoke(sku);
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = TenantId,
                    ConnectionId = Connection.Id,
                    VariantId = variant.Id,
                    ExternalId = barcodeOf is null ? sku : $"{++variantNumber}",
                    ExternalBarcode = barcode,
                    SaleState = saleState,
                    SaleStateReason = reason,
                    SaleStateReadAt = saleState is null ? null : now.AddHours(-6)
                });
                if (barcode is not null) Port.Barcodes[barcode] = (saleState, reason);
                var offer = new ChannelOffer
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = TenantId,
                    ConnectionId = Connection.Id,
                    VariantId = variant.Id,
                    ListPrice = 100m,
                    SalePrice = 100m,
                    Currency = "TRY",
                    VatRate = 10m,
                    VatInclusion = "INCLUDED",
                    RoundingMode = "HALF_EVEN",
                    Status = offerStatus,
                    LastStockProjectionVersion = 3,
                    LastSentCode = sku,
                    LastSentQuantity = 5m,
                    LastSentSalePrice = 100m,
                    LastSentListPrice = 100m,
                    LastSentAt = now.AddDays(-1),
                    Version = 1
                };
                offer.LastPriceHash = PriceInventoryComposer.CurrentPriceHash(platform, offer);
                db.ChannelOffers.Add(offer);
            }
            if (linked && index == 0 && number is not null)
                db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = TenantId, ConnectionId = Connection.Id, ProductId = card.Id, ExternalId = number, ExternalCode = productCode ?? model });
            added.Add(new(card.Id, model, color, variants));
        }
        await db.SaveChangesAsync();
        Cards.AddRange(added);
        if (number is not null) Port.Models[number] = (model, colors, saleState);
        return added;
    }

    public async Task<Guid> AddBrandAsync(string name)
    {
        var id = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        db.Brands.Add(new Brand { Id = id, TenantId = TenantId, Name = name, NormalizedName = name.ToUpperInvariant(), IsActive = true, CreatedAt = Time.Now, UpdatedAt = Time.Now, Version = 1 });
        await db.SaveChangesAsync();
        return id;
    }

    public SaleStatusService Service(AppDbContext db, bool globalWrites = true) => new(db, Settings(globalWrites), Time);

    public async Task<ServiceResult<Guid>> AskAsync(IEnumerable<Guid> products, bool close, string key = "click-1", bool globalWrites = true, SaleStatusExpected? expected = null)
    {
        await using var db = fixture.CreateContext();
        return await Service(db, globalWrites).EnqueueAsync(TenantId, UserId, new([.. products], Connection.Id, close, expected), key, "corr", CancellationToken.None);
    }

    public async Task<SaleStatusConnection> PreviewAsync(IEnumerable<Guid> products)
    {
        await using var db = fixture.CreateContext();
        var preview = await Service(db).PreviewAsync(TenantId, new([.. products]), CancellationToken.None);
        return preview.Value!.Connections.Single();
    }

    // One turn of the worker on the job, as it is stored now.
    public async Task<JobExecutionResult> RunAsync(Guid jobId, bool globalWrites = true)
    {
        await using var db = fixture.CreateContext();
        var payload = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == jobId).Select(x => x.PayloadJson).SingleAsync();
        var processor = new MarketplaceJobProcessor(db, null!, null!, Port, null!, null!, null!, null!, null!, null!, null!, Settings(globalWrites), Time);
        return await processor.ProcessAsync(TenantId, Connection.Id, MarketplaceJobTypes.ProductArchive, payload, "corr", CancellationToken.None, jobId);
    }

    // A product pull of the store ("Fiyat ve Stokları Güncelle" and its like), reading the given list.
    public async Task<JobExecutionResult> ImportAsync(IReadOnlyList<RemoteCatalogProduct> list, string payload)
    {
        Port.Catalog = list;
        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, new Contracts.ProductImportGoldenPostgreSqlTests.RefusingReferences(), Port, null!, null!, null!, null!, null!, null!, null!, Settings(globalWrites: true), Time);
        var result = await processor.ProcessAsync(TenantId, Connection.Id, MarketplaceJobTypes.ProductSync, payload, $"pull-{Guid.NewGuid():N}", CancellationToken.None);
        Port.Catalog = null;
        return result;
    }

    // Publishes one card: the worker's send of a queued PRODUCT_CREATE, as the marketplace's adapter gets it (Port.Created).
    public async Task<JobExecutionResult> PublishAsync(Guid productId, string payloadJson)
    {
        var (profileId, jobId) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var payload = JsonSerializer.Serialize(new ProductPublicationJobPayload(jobId, productId, profileId, "SUBMIT", "H", payloadJson, null, null));
        await using (var db = fixture.CreateContext())
        {
            db.ChannelListingProfiles.Add(new ChannelListingProfile { Id = profileId, TenantId = TenantId, ConnectionId = Connection.Id, ProductId = productId, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "QUEUED", Version = 1 });
            MarketplaceHub.Infrastructure.Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(TenantId, Connection.Id, MarketplaceJobTypes.ProductCreate, payload, $"create:{jobId:N}", "corr", Time.Now) { Id = jobId, EffectIdempotencyKey = $"create:{jobId:N}", TriggerType = "user", CreatedAt = Time.Now });
            await db.SaveChangesAsync();
        }
        await using var run = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(run, null!, null!, Port, null!, null!, null!, null!, null!, null!, null!, Settings(globalWrites: true), Time);
        return await processor.ProcessAsync(TenantId, Connection.Id, MarketplaceJobTypes.ProductCreate, payload, "corr", CancellationToken.None, jobId);
    }

    // Until the job ends: every "run me again" is waited out on the clock and, as the worker does, the job's status follows.
    public async Task<(JobExecutionResult Result, int Runs)> FinishAsync(Guid jobId, int maximumRuns = 200, bool globalWrites = true)
    {
        JobExecutionResult? last = null;
        for (var runs = 1; runs <= maximumRuns; runs++)
        {
            var result = last = await RunAsync(jobId, globalWrites);
            if (result.Kind != JobCompletionKind.Retry)
            {
                await using var db = fixture.CreateContext();
                var status = result.Kind switch { JobCompletionKind.Succeeded => JobStatus.Succeeded, JobCompletionKind.ManualReview => JobStatus.ManualReview, _ => JobStatus.Blocked };
                await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, status));
                return (result, runs);
            }
            Time.Now += result.RetryAfter ?? TimeSpan.FromSeconds(2);
        }
        throw new InvalidOperationException($"The job did not end: {last?.ErrorCode} {last?.ErrorSummary}");
    }

    public async Task<SaleStatusJobPayload> PayloadAsync(Guid jobId)
    {
        await using var db = fixture.CreateContext();
        return JsonSerializer.Deserialize<SaleStatusJobPayload>(await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == jobId).Select(x => x.PayloadJson).SingleAsync())!;
    }

    private static IConfiguration Settings(bool globalWrites) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = globalWrites ? "true" : "false" }).Build();

    // The marketplace: Answer decides each call (null: it accepts), and by default an accepted call shows in the list at once.
    internal sealed class Marketplace : IProductPort
    {
        public Dictionary<string, (string Model, string[] Colors, string? State)> Models { get; } = new(StringComparer.Ordinal);
        public List<(string Code, bool Close)> Calls { get; } = [];
        public List<string> Reads { get; } = [];
        public Func<string, AdapterError?> Answer { get; set; } = _ => null;
        public Func<string, RemoteOperationLine?> Line { get; set; } = _ => null;
        public Action? OnCall { get; set; }
        // Whether an accepted call changes what the list says; off, the marketplace says yes and changes nothing.
        public bool Applies { get; set; } = true;
        // Whether an unclear call took effect all the same.
        public bool AppliesUnclear { get; set; }
        public Func<AdapterError?> ReadAnswer { get; set; } = () => null;
        // The whole list a product pull reads; null: one product, asked by its code.
        public IReadOnlyList<RemoteCatalogProduct>? Catalog { get; set; }
        public List<string> Created { get; } = [];
        // Trendyol's shape: each barcode's own listing, archived or not; an archived one is listed only when asked with
        // archived=true while HidesArchived. A barcode in OpensWithoutStock comes out of the archive with a stock of 0.
        public Dictionary<string, (string? State, string? Reason)> Barcodes { get; } = new(StringComparer.Ordinal);
        public bool HidesArchived { get; set; }
        public HashSet<string> OpensWithoutStock { get; } = new(StringComparer.Ordinal);
        public List<bool> ArchivedReads { get; } = [];
        public HashSet<string> NotListedPlain { get; } = new(StringComparer.Ordinal);
        public Func<AdapterError?> ArchivedReadAnswer { get; set; } = () => null;
        // How many result reads answer that the marketplace still works on the request (Trendyol's batch IN_PROGRESS).
        public int PendingPolls { get; set; }
        public int Polls { get; private set; }
        // The reason the list gives a product the request closed (Hepsiburada BY_SELLER, n11 SUSPENDED, Shopify DRAFT); null: Trendyol's
        // archive for a barcode, none for a model. OpenUnmarked: an opened model is listed without a state (Shopify ACTIVE).
        // AnswersAtOnce: the call carries its answer in its id (Hepsiburada, Shopify), so no result is read.
        public string? ClosedReason { get; set; }
        public bool OpenUnmarked { get; set; }
        public bool AnswersAtOnce { get; set; }
        // ByLine: a call changes the list only for the codes its own line accepts (Hepsiburada answers listing by listing).
        // ListsActive: what the status of a product listed without a state says (Shopify ACTIVE; off: UNLISTED or another status).
        public bool ByLine { get; set; }
        public bool ListsActive { get; set; } = true;

        public Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken)
        {
            OnCall?.Invoke();
            var items = JsonNode.Parse(payloadJson)!["items"]!.AsArray().Select(item => (Code: (item!["productId"] ?? item["barcode"] ?? item["sku"] ?? item["stockCode"])!.GetValue<string>(), Close: item["archived"]!.GetValue<bool>())).ToList();
            Calls.AddRange(items);
            var error = Answer(items[0].Code);
            if (error is null ? Applies : AppliesUnclear)
                foreach (var (code, close) in items.Where(item => !ByLine || Line(item.Code) is not { Succeeded: false }))
                {
                    if (Models.TryGetValue(code, out var model)) Models[code] = model with { State = close ? ListingSaleState.OffSale : OpenUnmarked ? null : ListingSaleState.OnSale };
                    if (Barcodes.ContainsKey(code))
                        Barcodes[code] = close ? (ListingSaleState.OffSale, ClosedReason ?? ListingSaleState.Archived) : OpensWithoutStock.Contains(code) ? (ListingSaleState.OffSale, ListingSaleState.StockZero) : (ListingSaleState.OnSale, null);
                }
            if (error is null && AnswersAtOnce)
                return Task.FromResult(AdapterResult<RemoteOperationRef>.Success(new(SaleStatusAnswers.Of([.. items.Select(item => Line(item.Code) ?? new RemoteOperationLine(item.Code, true, null, null, false))]), "SALE_STATUS", DateTimeOffset.UtcNow)));
            return Task.FromResult(error is not null ? AdapterResult<RemoteOperationRef>.Failure(error) : AdapterResult<RemoteOperationRef>.Success(new(string.Join('|', items.Select(item => item.Code)), "SALE_STATUS", DateTimeOffset.UtcNow)));
        }

        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken)
        {
            Polls++;
            if (PendingPolls > 0)
            {
                PendingPolls--;
                return Task.FromResult(AdapterResult<RemoteOperationStatus>.Success(new(externalOperationId, "IN_PROGRESS", [])));
            }
            return GetCompletedAsync(externalOperationId);
        }

        private Task<AdapterResult<RemoteOperationStatus>> GetCompletedAsync(string externalOperationId) =>
            Task.FromResult(AdapterResult<RemoteOperationStatus>.Success(new(externalOperationId, "COMPLETED", [.. externalOperationId.Split('|').Select(code => Line(code) ?? new RemoteOperationLine(code, true, null, null, false))])));

        // PTT AVM's shape: a model under its barcode, its variants named by single colour and size values, the product's state on each.
        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken)
        {
            if (Catalog is { } catalog) return Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(catalog, null, false, catalog.Count, [])));
            if ((filter.Barcodes ?? (filter.Barcode is { } single ? [single] : [])) is { Count: > 0 } asked && asked.Any(Barcodes.ContainsKey))
                return Task.FromResult(Listing(filter, asked));
            Reads.Add(filter.Barcode ?? filter.ContentId!);
            if (ReadAnswer() is { } error) return Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Failure(error));
            // Shopify's product is asked by its own number (id:), PTT AVM's by its model code.
            var found = Models.Where(model => filter.ContentId is { } number ? model.Key == number : model.Value.Model == filter.Barcode).ToList();
            List<RemoteCatalogProduct> items = found.Count > 0
                ? [.. found.Select(model => new RemoteCatalogProduct(model.Key, model.Value.Model, model.Value.Model, "", null, null, null, null, [],
                    [.. model.Value.Colors.Concat(["M", "L"]).Select((value, index) => new RemoteCatalogVariant($"{model.Value.Model}/{index + 1}", $"{model.Value.Model}-{value}", null, model.Value.Model,
                        new Dictionary<string, string> { ["Varyant"] = value }, false, null, null, null, null, "TRY", "{}", [], SaleState: model.Value.State, SaleStateReason: model.Value.State == ListingSaleState.OffSale ? ClosedReason : null)
                    { ListedActive = OpenUnmarked && model.Value.State is null ? ListsActive : null })], "{}"))]
                // Pazarama's list names the barcode without a sale state.
                : [new RemoteCatalogProduct($"code:{filter.Barcode}", filter.Barcode!, filter.Barcode!, "", null, null, null, null, [],
                    [new RemoteCatalogVariant(filter.Barcode!, filter.Barcode!, filter.Barcode, null, new Dictionary<string, string>(), false, null, null, null, null, "TRY", "{}", [])], "{}")];
            return Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(items, null, false, items.Count, [])));
        }

        // Trendyol's approved list asked by barcode(s): a plain read names each barcode (an archived one not while HidesArchived, one
        // in NotListedPlain never); status=archived names only the archived ones. Each call is one entry in Reads.
        private AdapterResult<AdapterPageResult<RemoteCatalogProduct>> Listing(ProductReadFilter filter, IReadOnlyList<string> asked)
        {
            Reads.Add(string.Join(',', asked));
            ArchivedReads.Add(filter.ArchivedOnly);
            if ((filter.ArchivedOnly ? ArchivedReadAnswer() : ReadAnswer()) is { } error) return AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Failure(error);
            List<RemoteCatalogProduct> items = [];
            foreach (var code in asked.Where(Barcodes.ContainsKey))
            {
                var listed = Barcodes[code];
                var archived = listed.Reason == ListingSaleState.Archived;
                if (filter.ArchivedOnly ? !archived : HidesArchived && archived || NotListedPlain.Contains(code)) continue;
                items.Add(new($"content:{code}", code, code, "", null, null, null, null, [],
                    [new RemoteCatalogVariant($"v:{code}", code, code, null, new Dictionary<string, string>(), archived, null, null, null, null, "TRY", "{}", [],
                        SaleState: listed.State, SaleStateReason: listed.Reason)], "{}"));
            }
            return AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(items, null, false, items.Count, []));
        }

        public Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken)
        {
            Created.Add(publication.PayloadJson);
            return Task.FromResult(AdapterResult<RemoteOperationRef>.Success(new("t:1", "PRODUCT_UPSERT", DateTimeOffset.UtcNow)));
        }
        public Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
