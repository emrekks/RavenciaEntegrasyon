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
// nothing else: the lines are applied as with any accepted answer. The answer goes through the real tracking mapper.
[Collection("postgres-integration")]
public sealed class PttAvmNoChangeMeasurePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Prefix = "PTTAVM_NO_CHANGE_MEASURE";
    private const string NoChange = "Ürün bilgilerinde herhangi bir değişiklik tespit edilemedi.";
    private const string Updated = "Ürün güncellendi.";
    private const string Refused = "Ürün güncellemesi başarısız.";

    // One product the panel holds at 120 TL and 4 pieces, with what PTT AVM last confirmed for it and what it answers now.
    private sealed record Item(string Code, decimal? Price, decimal? Stock, string Answer = NoChange, string? ConfirmedCode = null);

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
            var payload = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId)).PayloadJson;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();
            var processor = new MarketplaceJobProcessor(db, marketplace, marketplace, marketplace, marketplace, marketplace, marketplace, marketplace, marketplace, null!, marketplace, configuration, TimeProvider.System, logger: logger);
            result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PriceInventorySync, payload, "ptt-no-change", CancellationToken.None, jobId);
        }
        return new(tenant.Id, connection.Id, jobId, result, logger.Lines);
    }

    private static RemoteOperationStatus Tracked(string operationId, IEnumerable<Item> items) =>
        PttAvmPriceInventoryRules.Tracking(operationId, XElement.Parse($"""
            <GetProductsTrackingResultResult><Status>COMPLETED</Status><ProductBasedInfos>{string.Concat(items.Select(item => $"""
                <ProductBasedInfo><Message>{item.Answer}</Message><Status>{(item.Answer == Updated ? "COMPLETED" : "CANCELLED")}</Status><Barcode>{item.Code}</Barcode><ProductId>1523</ProductId></ProductBasedInfo>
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
            Assert.All(rows, row => Assert.Equal((PriceStockSendResults.Applied, null, null), (row.Result, row.ErrorCode, row.ErrorMessage)));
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
