using System.Text.Json;
using System.Xml.Linq;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// PTT AVM's "no change detected" answer to a price/stock send is counted in one log line per job (PttAvmNoChangeMeasure) and changes
// nothing of what is sent next: the lines are applied as with any accepted answer. A row whose value differs from the one PTT AVM was last
// known to hold says it is not proven (PttAvmUnprovenAnswers). The answer goes through the real tracking mapper.
[Collection("postgres-integration")]
public sealed class PttAvmNoChangeMeasurePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Prefix = "PTTAVM_NO_CHANGE_MEASURE";
    private const string NoChange = "Ürün bilgilerinde herhangi bir değişiklik tespit edilemedi.";
    private const string Updated = "Ürün güncellendi.";
    private const string Refused = "Ürün güncellemesi başarısız.";

    // One product the panel holds at 120 TL and 4 pieces, with what PTT AVM last confirmed for it and what it answers now.
    private sealed record Item(string Code, decimal? Price, decimal? Stock, string Answer = NoChange, string? ConfirmedCode = null)
    {
        // What PTT AVM was last read to hold (a day ago), and the earlier rows of the send log: hours ago, price, stock, code.
        public (decimal? Price, decimal? Stock)? Read { get; init; }
        public IReadOnlyList<(int HoursAgo, decimal Price, decimal Stock, string? Code)> Earlier { get; init; } = [];
        // The read's start, hours ago, on the run that stored it; none: the run is no longer kept.
        public int? ReadBegan { get; init; }
        // The earlier rows were replaced by a newer value before their answer.
        public bool Superseded { get; init; }
        // Its panel stock moves after the send, before PTT AVM's answer is read.
        public bool Moved { get; init; }
        // Answered with the status of an updated product, whatever the text says.
        public bool Taken { get; init; }
        // PTT AVM's own order of the product, hours ago.
        public int? Ordered { get; init; }
    }

    private static readonly Item[] Mixed =
    [
        new("NC-EQUAL", 120m, 4m),
        new("NC-PRICE1", 100m, 4m),
        new("NC-PRICE2", 110m, 4m),
        new("NC-STOCK", 120m, 5m),
        new("NC-BOTH", 100m, 5m),
        new("NC-NEVER", null, null),
        // No confirmed stock: counted as never confirmed alone, though its price differs.
        new("NC-NOSTOCK", 100m, null),
        // What was confirmed belongs to another code of the listing.
        new("NC-RECODED", 100m, 5m, ConfirmedCode: "NC-OLD"),
        // Other answers are not counted, whatever they carried.
        new("NC-UPDATED", 100m, 5m, Updated),
        new("NC-REFUSED", 100m, 5m, Refused)
    ];

    private sealed record Sent(Guid TenantId, Guid ConnectionId, Guid JobId, JobExecutionResult Result, IReadOnlyList<(LogLevel Level, string Message)> Logged);

    // The automatic send of the items through its submit and its poll.
    private async Task<Sent> SendAsync(string name, params Item[] items)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ptt-nc-{name}-{Guid.NewGuid():N}"[..40], DisplayName = name, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "PTTAVM", Environment = "PRODUCTION", DisplayName = "PTT AVM", ExternalStoreId = "store-1", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}", Version = 1 };
        var jobId = Guid.CreateVersion7();
        await using (var db = fixture.CreateContext())
        {
            db.AddRange(tenant, connection);
            foreach (var policy in new[] { MarketplaceExternalWritePolicies.Stock, MarketplaceExternalWritePolicies.Price })
                db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = policy, IntervalSeconds = 0, Enabled = true, UserDefined = true, Version = 1 });
            foreach (var item in items)
            {
                var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = item.Code, Description = "no change", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
                var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = item.Code, SkuNormalized = item.Code, Barcode = item.Code, BarcodeNormalized = item.Code, ModelCode = item.Code, OptionSignature = "", CreatedAt = now, UpdatedAt = now };
                // No mark (LastPriceHash, LastStockProjectionVersion): both values are due, the unchanged ones too.
                var offer = new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ListPrice = 120m, SalePrice = 120m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", PriceVersion = 2, Version = 1 };
                if (item.Price is not null || item.Stock is not null)
                    (offer.LastSentCode, offer.LastSentQuantity, offer.LastSentSalePrice, offer.LastSentListPrice, offer.LastSentAt) = (item.ConfirmedCode ?? item.Code, item.Stock, item.Price, item.Price, now.AddDays(-2));
                db.AddRange(product, variant, offer,
                    new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 4m, Available = 4m, ProjectionVersion = 2, Version = 1 },
                    new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, ExternalId = $"id-{item.Code}", ExternalCode = item.Code },
                    new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = item.Code, Version = 1 });
                Guid? observer = item.ReadBegan is { } began ? Observer(db, tenant.Id, connection.Id, now.AddHours(-began)) : null;
                if (item.Read is { } read)
                    db.OfferWriteStates.Add(new OfferWriteState
                    {
                        OfferId = offer.Id,
                        TenantId = tenant.Id,
                        ConnectionId = connection.Id,
                        VariantId = variant.Id,
                        PlatformCode = "PTTAVM",
                        StockMode = OfferLaneModes.Send,
                        StockConfirmedState = OfferConfirmedStates.None,
                        PriceConfirmedState = OfferConfirmedStates.None,
                        ObservedSale = read.Price,
                        ObservedStock = read.Stock,
                        ObservedAt = now.AddDays(-1),
                        ObservedRunId = observer,
                        CreatedAt = now,
                        UpdatedAt = now
                    });
                db.PriceStockSendLogs.AddRange(item.Earlier.Select(row => new PriceStockSendLog
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant.Id,
                    ConnectionId = connection.Id,
                    PlatformCode = "PTTAVM",
                    JobId = Guid.CreateVersion7(),
                    VariantId = variant.Id,
                    OfferId = offer.Id,
                    Barcode = item.Code,
                    NewSalePrice = row.Price,
                    NewListPrice = row.Price,
                    NewQuantity = row.Stock,
                    Currency = "TRY",
                    Trigger = PriceStockSendTriggers.FullReconcile,
                    Result = item.Superseded ? PriceStockSendResults.Superseded : PriceStockSendResults.Applied,
                    ErrorCode = row.Code,
                    CreatedAt = now.AddHours(-row.HoursAgo),
                    CompletedAt = now.AddHours(-row.HoursAgo)
                }));
                if (item.Ordered is { } ordered)
                {
                    var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = item.Code, OrderNumber = item.Code, Currency = "TRY", DerivedStatus = "NEW", CustomerSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", OrderedAt = now.AddHours(-ordered), CreatedAt = now, UpdatedAt = now };
                    OrderBuyerTypes.Apply(order);
                    OrderCustomerSearchNames.Apply(order);
                    db.AddRange(order, new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, VariantId = variant.Id, ExternalLineId = item.Code, Sku = item.Code, TitleSnapshot = item.Code, RawStatus = "NEW", OrderedQuantity = 1m });
                }
            }
            await db.SaveChangesAsync();
            var build = await new PriceInventoryComposer(db).BuildAsync(tenant.Id, connection.Id, new() { Automatic = true, PttAvmPartialAllowed = [] }, CancellationToken.None);
            Assert.True(build.Succeeded, build.Error?.Message);
            var draft = build.Value!;
            Assert.Equal(items.Length, draft.Lines.Count);
            var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(jobId, connection.Id, "SUBMIT", draft.PayloadHash, draft.PayloadJson, draft.Lines, null, null, null, Automatic: true, Trigger: PriceStockSendTriggers.PriceEdit, PttAvmPartialAllowed: []));
            db.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = tenant.Id, ConnectionId = connection.Id, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = PriceInventoryOutboxPolicy.DedupKey(connection.Id, draft.Lines), EffectIdempotencyKey = $"price-inventory:{jobId:N}", Status = JobStatus.Leased, AvailableAt = now, CorrelationId = "ptt-no-change", CreatedAt = now, Version = 1 }.Stamped());
            await db.SaveChangesAsync();
        }
        var marketplace = new GoldenMarketplace();
        marketplace.Answers["inventory.Push"] = _ => AdapterResult<RemoteOperationRef>.Success(new($"t:{jobId:N}", "PRICE_STOCK_UPDATE", DateTimeOffset.UtcNow));
        marketplace.Answers["products.GetOperation"] = args => AdapterResult<RemoteOperationStatus>.Success(Tracked((string)args[0]!, items));
        var logger = new CapturedLog();
        JobExecutionResult result = null!;
        for (var phase = 0; phase < 2; phase++)
        {
            await using var db = fixture.CreateContext();
            var moved = items.Where(item => item.Moved).Select(item => item.Code).ToArray();
            if (phase == 1 && moved.Length > 0)
                await db.InventoryItems.Where(x => x.TenantId == tenant.Id && db.ProductVariants.Any(variant => variant.Id == x.VariantId && moved.Contains(variant.Sku)))
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.OnHand, 3m).SetProperty(x => x.Available, 3m).SetProperty(x => x.ProjectionVersion, 3));
            var payload = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId)).PayloadJson;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();
            var processor = new MarketplaceJobProcessor(db, marketplace, marketplace, marketplace, marketplace, marketplace, marketplace, marketplace, marketplace, null!, marketplace, configuration, TimeProvider.System, logger: logger);
            result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PriceInventorySync, payload, "ptt-no-change", CancellationToken.None, jobId);
        }
        return new(tenant.Id, connection.Id, jobId, result, logger.Lines);
    }

    // A finished nightly control whose read began then.
    private static Guid Observer(AppDbContext db, Guid tenantId, Guid connectionId, DateTimeOffset began)
    {
        var (runId, readId) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        db.AddRange(
            new MarketplaceComparisonRun { Id = readId, TenantId = tenantId, ConnectionId = connectionId, BatchId = readId, Scope = MarketplaceComparisonPolicy.ScopeAll, Fields = MarketplaceComparisonFields.SalePrice, Status = MarketplaceComparisonStatuses.Completed, StartedAt = began, CreatedAt = began.AddMinutes(-1), CompletedAt = began.AddHours(5), Version = 1 },
            new FullStockReconcileRun { Id = runId, TenantId = tenantId, ConnectionId = connectionId, Status = FullStockReconcilePolicy.Completed, Trigger = FullStockReconcilePolicy.ScheduledTrigger, Mode = FullStockReconcileModes.Shadow, Phase = FullStockReconcilePhases.Done, RequestKey = $"{runId:N}", PlannedJson = "[]", ReadComparisonRunId = readId, CreatedAt = began.AddMinutes(-1), UpdatedAt = began.AddHours(6), CompletedAt = began.AddHours(6), Version = 1 });
        return runId;
    }

    private static RemoteOperationStatus Tracked(string operationId, IEnumerable<Item> items) =>
        PttAvmPriceInventoryRules.Tracking(operationId, XElement.Parse($"""
            <GetProductsTrackingResultResult><Status>COMPLETED</Status><ProductBasedInfos>{string.Concat(items.Select(item => $"""
                <ProductBasedInfo><Message>{item.Answer}</Message><Status>{(item.Taken || item.Answer == Updated ? "COMPLETED" : "CANCELLED")}</Status><Barcode>{item.Code}</Barcode><ProductId>1523</ProductId></ProductBasedInfo>
                """))}</ProductBasedInfos></GetProductsTrackingResultResult>
            """))!;

    [PostgreSqlFact]
    public async Task AMixedAnswer_IsCountedInOneLineOfNumbersAndIds()
    {
        var sent = await SendAsync("mixed", Mixed);

        var (level, message) = Assert.Single(sent.Logged, line => line.Message.Contains(Prefix, StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, level);
        // Price: PRICE1, PRICE2, BOTH. Stock: STOCK, BOTH. Never confirmed: NEVER, NOSTOCK, RECODED. The whole line: no code or name.
        Assert.Equal($"{Prefix} ConnectionId: {sent.ConnectionId}, JobId: {sent.JobId}, Lines: 8, PriceChanged: 3, StockChanged: 2, NeverConfirmed: 3", message);
    }

    [PostgreSqlFact]
    public async Task AnAnswerWithoutTheText_WritesNoLine()
    {
        var sent = await SendAsync("none", [.. Mixed.Select(item => item with { Answer = item.Answer == Refused ? Refused : Updated })]);

        Assert.DoesNotContain(sent.Logged, line => line.Message.Contains(Prefix, StringComparison.Ordinal));
    }

    // C-01, 74-3: the panel sends 120 TL and 4 pieces. PTT AVM's "no change" proves nothing when the value differs from the one last read
    // there, else from the last one it took: the row says so and nothing else changes. What was taken after the read counts over it.
    [PostgreSqlFact]
    public async Task ANoChangeAnswerToAValuePttAvmWasNotKnownToHold_IsNotShownAsProven()
    {
        const string Code = PriceStockSendResults.UnprovenNoChange;
        Item[] items =
        [
            // Live MZ015U: recorded as confirmed night after night, read at another price.
            new("NC-READ", 120m, 4m) { Read = (100m, 4m), Earlier = [(48, 120m, 4m, null)] },
            new("NC-READSAME", 100m, 4m) { Read = (120m, 4m) },
            new("NC-TAKEN", 120m, 4m) { Read = (100m, 4m), Earlier = [(2, 120m, 4m, null)] },
            // A second answer of the kind does not prove the first.
            new("NC-AGAIN", 120m, 4m) { Earlier = [(2, 120m, 4m, Code)] },
            new("NC-FIRST", 100m, 4m),
            new("NC-STOCK", 120m, 5m),
            // PTT AVM sold one itself: its stock went down without the send.
            new("NC-SOLD", 120m, 5m) { Read = (120m, 5m), Ordered = 1 },
            // The read began 30 hours ago and was stored 24 hours ago: what was taken or sold in between is newer than what it saw.
            new("NC-DURING", 120m, 4m) { Read = (100m, 4m), ReadBegan = 30, Earlier = [(26, 120m, 4m, null)] },
            new("NC-SOLDDURING", 120m, 5m) { Read = (120m, 5m), ReadBegan = 30, Ordered = 26 },
            new("NC-BEFORE", 120m, 4m) { Read = (100m, 4m), ReadBegan = 30, Earlier = [(32, 120m, 4m, null)] },
            // A row a newer value replaced proves its values when PTT AVM took them, not when it found no change; one whose answer nobody kept
            // leaves unknown what PTT AVM holds, the older read included.
            new("NC-REPLACED", 120m, 4m) { Read = (100m, 4m), Earlier = [(2, 120m, 4m, PriceStockSendResults.SupersededTaken)], Superseded = true },
            new("NC-REPLACEDOTHER", 120m, 4m) { Read = (120m, 4m), Earlier = [(2, 110m, 4m, PriceStockSendResults.SupersededTaken)], Superseded = true },
            new("NC-REPLACEDSAME", 120m, 4m) { Read = (100m, 4m), Earlier = [(2, 120m, 4m, PriceStockSendResults.SupersededNoChange)], Superseded = true },
            new("NC-REPLACEDOLD", 120m, 4m) { Read = (100m, 5m), Earlier = [(2, 110m, 5m, null)], Superseded = true },
            new("NC-REPLACEDOLDNOREAD", 100m, 5m) { Earlier = [(2, 110m, 5m, null)], Superseded = true },
            // The read began after it: what the read saw is known.
            new("NC-REPLACEDREAD", 120m, 4m) { Read = (100m, 4m), Earlier = [(40, 120m, 4m, null)], Superseded = true },
            new("NC-UNKNOWN", null, null),
            new("NC-DONE", 100m, 5m, Updated) { Read = (100m, 5m) }
        ];

        var sent = await SendAsync("unproven", items);

        Assert.True(sent.Result.Succeeded, sent.Result.ErrorSummary);
        await using var db = fixture.CreateContext();
        var rows = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == sent.TenantId && x.JobId == sent.JobId).ToDictionaryAsync(x => x.Barcode);
        Assert.All(rows.Values, row => Assert.Equal(PriceStockSendResults.Applied, row.Result));
        Assert.Equal(["NC-AGAIN", "NC-BEFORE", "NC-FIRST", "NC-READ", "NC-REPLACEDOTHER", "NC-REPLACEDREAD", "NC-REPLACEDSAME", "NC-STOCK"], rows.Values.Where(row => row.ErrorCode == Code).Select(row => row.Barcode).Order(StringComparer.Ordinal));
        Assert.All(rows.Values.Where(row => row.ErrorCode != Code), row => Assert.Equal((null, null), (row.ErrorCode, row.ErrorMessage)));
        Assert.Equal($"PttAVM değişiklik bulmadığını bildirdi, gönderilen değer doğrulanmadı. Fiyat: gönderilen 120,00 TL, PttAVM'den son okunan 100,00 TL. PttAVM yanıtı: {NoChange}", rows["NC-READ"].ErrorMessage);
        Assert.Contains("Stok: gönderilen 4, bir önceki 5.", rows["NC-STOCK"].ErrorMessage, StringComparison.Ordinal);
        // Counted and filtered as received, not confirmed: outside "Uygulandı" in the send log, inside "Kabul Edilen" in the job's own counts.
        var log = new PriceStockSendLogService(db);
        async Task<int> ListedAsync(params string[] results) => (await log.OffsetPageAsync(sent.TenantId, new(Results: results, JobIds: [sent.JobId]), 0, 50, CancellationToken.None)).Value!.TotalCount;
        Assert.Equal([(PriceStockSendResults.Applied, items.Length - 8), (PriceStockSendResults.Unconfirmed, 8)],
            (await log.CountsAsync(sent.TenantId, new(JobIds: [sent.JobId]), CancellationToken.None)).Value!.Select(x => (x.Result, x.Count)));
        Assert.Equal((items.Length - 8, 8, items.Length, 0), (await ListedAsync(PriceStockSendResults.Applied), await ListedAsync(PriceStockSendResults.Unconfirmed),
            await ListedAsync(PriceStockSendResults.Applied, PriceStockSendResults.Unconfirmed), await ListedAsync(PriceStockSendResults.Rejected)));
        var changes = new JobChangesService(db, log, null!, TimeProvider.System);
        var counts = (await changes.SummaryAsync(sent.TenantId, sent.JobId, CancellationToken.None)).Value!.Counts;
        Assert.Equal((items.Length, items.Length, 0, 0), (counts.Sent, counts.Applied, counts.Rejected, counts.Uncertain));
        Assert.Equal(items.Length, (await changes.PageAsync(sent.TenantId, sent.JobId, new(), CancellationToken.None)).Value!.TotalCount);
        // Only an applied row can be one: the code on any other result counts as that result.
        await db.PriceStockSendLogs.Where(x => x.TenantId == sent.TenantId && x.JobId == sent.JobId && x.Barcode == "NC-READ").ExecuteUpdateAsync(set => set.SetProperty(x => x.Result, PriceStockSendResults.Superseded));
        Assert.Equal((7, 1), (await ListedAsync(PriceStockSendResults.Unconfirmed), await ListedAsync(PriceStockSendResults.Superseded)));
        Assert.Equal([(PriceStockSendResults.Applied, items.Length - 8), (PriceStockSendResults.Superseded, 1), (PriceStockSendResults.Unconfirmed, 7)],
            (await log.CountsAsync(sent.TenantId, new(JobIds: [sent.JobId]), CancellationToken.None)).Value!.Select(x => (x.Result, x.Count)));
        // No resend and no failure of it: the marks and the confirmed values move, no record opens, and the next automatic build has nothing to send.
        Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == sent.TenantId));
        Assert.All(await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == sent.TenantId).ToListAsync(), offer => Assert.Equal((4m, 120m, 2L), (offer.LastSentQuantity, offer.LastSentSalePrice, offer.LastStockProjectionVersion)));
        var next = await new PriceInventoryComposer(db).BuildAsync(sent.TenantId, sent.ConnectionId, new() { Automatic = true, PttAvmPartialAllowed = [] }, CancellationToken.None);
        Assert.True(!next.Succeeded || next.Value!.Lines.Count == 0);
    }

    // Live 27 Dec 2026 (MZ015U): "updated" every night to a price read back otherwise every night. Such an answer proves the price no more than
    // the ones before it, and PTT AVM's own words are kept; a price sent for the first time since the read is taken at its word.
    [PostgreSqlFact]
    public async Task APriceTakenBeforeAndShownOtherwiseSince_IsNotShownAsProven()
    {
        const string Locked = "Ürün kilitli olduğu için fiyatı güncellenmedi.";
        var sent = await SendAsync("repeated",
            new("NC-SHOWNOTHER", 120m, 4m, Updated) { Read = (100m, 4m), Earlier = [(48, 120m, 4m, null)] },
            new("NC-SHOWNSAME", 120m, 4m, Updated) { Read = (120m, 4m), Earlier = [(48, 120m, 4m, null)] },
            // Raised now: the read before it shows what it replaces.
            new("NC-RAISED", 100m, 4m, Updated) { Read = (100m, 4m) },
            // Raised after the read, sent again before the next one.
            new("NC-RAISEDTWICE", 120m, 4m, Updated) { Read = (100m, 4m), Earlier = [(2, 120m, 4m, null)] },
            // The answer before was not proven either.
            new("NC-SHOWNAGAIN", 120m, 4m, Updated) { Read = (100m, 4m), Earlier = [(2, 120m, 4m, PriceStockSendResults.UnprovenNoChange)] },
            new("NC-NOTREAD", 120m, 4m, Updated),
            // Only the price is judged so: a stock read otherwise may have been sold since.
            new("NC-STOCKOTHER", 120m, 4m, Updated) { Read = (120m, 5m), Earlier = [(48, 120m, 4m, null)] },
            new("NC-LOCKED", 100m, 4m, Locked) { Taken = true });

        Assert.True(sent.Result.Succeeded, sent.Result.ErrorSummary);
        await using var db = fixture.CreateContext();
        var rows = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == sent.TenantId && x.JobId == sent.JobId).ToDictionaryAsync(x => x.Barcode);
        Assert.All(rows.Values, row => Assert.Equal(PriceStockSendResults.Applied, row.Result));
        Assert.Equal(["NC-LOCKED", "NC-SHOWNAGAIN", "NC-SHOWNOTHER"], rows.Values.Where(row => row.ErrorCode == PriceStockSendResults.UnprovenNoChange).Select(row => row.Barcode).Order(StringComparer.Ordinal));
        Assert.All(rows.Values.Where(row => row.ErrorCode is null), row => Assert.Null(row.ErrorMessage));
        Assert.Equal($"PttAVM bu fiyatı daha önce de kabul etti ama göstermedi, gönderilen değer doğrulanmadı. Fiyat: gönderilen 120,00 TL, PttAVM'den son okunan 100,00 TL. PttAVM yanıtı: {Updated}", rows["NC-SHOWNOTHER"].ErrorMessage);
        Assert.Equal($"PttAVM ürünün kilitli olduğunu bildirdi, gönderilen değer doğrulanmadı. PttAVM yanıtı: {Locked}", rows["NC-LOCKED"].ErrorMessage);
        // Received like any accepted answer: no resend, no record.
        Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == sent.TenantId));
        var next = await new PriceInventoryComposer(db).BuildAsync(sent.TenantId, sent.ConnectionId, new() { Automatic = true, PttAvmPartialAllowed = [] }, CancellationToken.None);
        Assert.True(!next.Succeeded || next.Value!.Lines.Count == 0);
    }

    // A line replaced while PTT AVM's answer was awaited keeps that answer on its row, apart from the code an applied one gets.
    [PostgreSqlFact]
    public async Task AReplacedLine_KeepsWhatPttAvmAnswered()
    {
        var sent = await SendAsync("replaced", new("NC-MOVEDTAKEN", 100m, 4m, Updated) { Moved = true }, new("NC-MOVEDSAME", 100m, 4m) { Moved = true }, new("NC-STAYED", 100m, 4m, Updated));

        await using var db = fixture.CreateContext();
        var rows = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == sent.TenantId && x.JobId == sent.JobId).ToDictionaryAsync(x => x.Barcode, x => (x.Result, x.ErrorCode));
        Assert.Equal((PriceStockSendResults.Superseded, PriceStockSendResults.SupersededTaken), rows["NC-MOVEDTAKEN"]);
        Assert.Equal((PriceStockSendResults.Superseded, PriceStockSendResults.SupersededNoChange), rows["NC-MOVEDSAME"]);
        Assert.Equal((PriceStockSendResults.Applied, (string?)null), rows["NC-STAYED"]);
    }

    // The same products answered "no change" and "updated" end alike: applied, and the values sent are the confirmed ones.
    [PostgreSqlFact]
    public async Task TheAnswer_IsStillAppliedLikeAnyAcceptedOne()
    {
        var items = Mixed.Where(item => item.Answer == NoChange).ToArray();

        var unchanged = await SendAsync("same", items);
        var updated = await SendAsync("same", [.. items.Select(item => item with { Answer = Updated })]);

        foreach (var sent in new[] { unchanged, updated })
        {
            Assert.True(sent.Result.Succeeded, sent.Result.ErrorSummary);
            Assert.Null(sent.Result.ErrorCode);
            await using var db = fixture.CreateContext();
            var rows = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == sent.TenantId).ToListAsync();
            Assert.Equal(items.Length, rows.Count);
            Assert.All(rows, row => Assert.Equal(PriceStockSendResults.Applied, row.Result));
            string[] unproven = sent == unchanged ? ["NC-BOTH", "NC-NOSTOCK", "NC-PRICE1", "NC-PRICE2", "NC-STOCK"] : [];
            Assert.Equal(unproven, rows.Where(row => row.ErrorCode == PriceStockSendResults.UnprovenNoChange).Select(row => row.Barcode).Order(StringComparer.Ordinal));
            Assert.All(rows.Where(row => !unproven.Contains(row.Barcode)), row => Assert.Equal((null, null), (row.ErrorCode, row.ErrorMessage)));
            var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == sent.TenantId).ToListAsync();
            Assert.Equal(items.Select(item => item.Code).Order(StringComparer.Ordinal), offers.Select(offer => offer.LastSentCode!).Order(StringComparer.Ordinal));
            Assert.All(offers, offer =>
            {
                Assert.Equal((4m, 120m, 120m), (offer.LastSentQuantity, offer.LastSentSalePrice, offer.LastSentListPrice));
                Assert.Equal((PriceInventoryComposer.PttAvmPriceHash(offer), 2L), (offer.LastPriceHash, offer.LastStockProjectionVersion));
                Assert.True(offer.LastSentAt > DateTimeOffset.UtcNow.AddHours(-1));
            });
            Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == sent.TenantId));
        }
    }

    // A partial send carries the stock alone: its price is neither compared nor missed.
    [Fact]
    public void AValueTheLineDidNotCarry_IsNotLookedAt()
    {
        var offer = new ChannelOffer { Id = Guid.CreateVersion7(), Currency = "TRY", VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", LastSentCode = "NC-1/1", LastSentQuantity = 5m };
        var line = new PriceInventoryPushLine(Guid.CreateVersion7(), offer.Id, "NC-1/1", 4m, 120m, 120m, "TRY", 2, 2, "hash", ExternalVariantId: "NC-1", PriceOmitted: true);

        var measure = PttAvmNoChangeMeasure.Of([line], new Dictionary<Guid, ChannelOffer> { [offer.Id] = offer },
            Tracked("t:1", [new("NC-1", null, null)]).Lines.ToDictionary(x => x.ExternalKey));

        Assert.Equal(new PttAvmNoChangeMeasure(1, 0, 1, 0), measure);
    }

    // The measurement fails no send: a line whose offer it cannot find is one warning, without a code, and is not counted.
    [Fact]
    public void AMeasurementThatFails_IsOneWarning_AndThrowsNothing()
    {
        var line = new PriceInventoryPushLine(Guid.CreateVersion7(), Guid.CreateVersion7(), "NC-1/1", 4m, 120m, 120m, "TRY", 2, 2, "hash", ExternalVariantId: "NC-1");
        var logger = new CapturedLog();

        var measure = PttAvmNoChangeMeasure.TryOf([line], new Dictionary<Guid, ChannelOffer>(), Tracked("t:1", [new("NC-1", null, null)]).Lines.ToDictionary(x => x.ExternalKey), logger);

        Assert.Null(measure);
        var warning = Assert.Single(logger.Lines);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.StartsWith("PTTAVM_NO_CHANGE_MEASURE could not be taken", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("NC-1", warning.Message, StringComparison.Ordinal);
    }

    private sealed class CapturedLog : ILogger<MarketplaceJobProcessor>
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add((logLevel, formatter(state, exception)));
    }
}
