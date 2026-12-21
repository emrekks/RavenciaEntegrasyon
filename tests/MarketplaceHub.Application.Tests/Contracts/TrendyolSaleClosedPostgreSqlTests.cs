using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Owner, 20 Dec 2026 (SaleClosedPriceStock): Trendyol refuses every price and stock write of a blacklisted listing ("Satışa
// kapatılan ürünlerin fiyat stoğu güncellenemez."; live 13-19 Dec 2026: 8 of 8 such sends refused, archived 55 of 55 and
// stock-zero 1,423 of 1,423 applied). The pure rules. Archived Trendyol listings are held by ListingSendHold since 21 Dec 2026, not by this refusal rule.
public sealed class SaleClosedPriceStockTests
{
    [Theory]
    [InlineData("TRENDYOL", ListingSaleState.OffSale, ListingSaleState.Blacklisted, true)]
    [InlineData("trendyol", ListingSaleState.OffSale, ListingSaleState.Blacklisted, true)]
    // Archived and stock-zero listings take price and stock (live); a lock is not known to refuse them.
    [InlineData("TRENDYOL", ListingSaleState.OffSale, ListingSaleState.Archived, false)]
    [InlineData("TRENDYOL", ListingSaleState.OffSale, ListingSaleState.StockZero, false)]
    [InlineData("TRENDYOL", ListingSaleState.OffSale, ListingSaleState.Locked, false)]
    // Unknown stays unknown: never read, read without a reason, or on sale.
    [InlineData("TRENDYOL", ListingSaleState.OffSale, null, false)]
    [InlineData("TRENDYOL", null, null, false)]
    [InlineData("TRENDYOL", null, ListingSaleState.Blacklisted, false)]
    [InlineData("TRENDYOL", ListingSaleState.OnSale, ListingSaleState.Blacklisted, false)]
    // No other marketplace names such a closure.
    [InlineData("HEPSIBURADA", ListingSaleState.OffSale, ListingSaleState.Blacklisted, false)]
    [InlineData("N11", ListingSaleState.OffSale, ListingSaleState.Suspended, false)]
    [InlineData(null, ListingSaleState.OffSale, ListingSaleState.Blacklisted, false)]
    public void Only_a_closure_under_which_the_marketplace_refuses_every_write_stops_the_send(string? platform, string? state, string? reason, bool refuses) =>
        Assert.Equal(refuses, SaleClosedPriceStock.Refuses(platform, state, reason));

    [Fact]
    public void The_reason_reads_in_plain_words()
    {
        Assert.Equal("Trendyol bu ürünü satışa kapattı (kara liste); güncellenemez.", SaleClosedPriceStock.Note("TRENDYOL"));
        Assert.Equal("Trendyol bu ürünü satışa kapattı (kara liste); güncellenemez. Fiyat ve stok gönderilmedi: SC-2.", SaleClosedPriceStock.SkippedNote("TRENDYOL", ["SC-2", "SC-2"]));
        var summary = PriceInventoryJobSupersession.SaleClosedSummary("TRENDYOL", ["0101010105932", "0066K01016"]);
        Assert.Equal("Trendyol şu ürünleri satışa kapattı (kara liste); fiyat ve stokları güncellenemez: 0066K01016, 0101010105932. "
            + "Panel bu ürünlere fiyat ve stok göndermiyor; pazaryerinin reddi sorun sayılmadı ve bu kayıt kapatıldı.", summary);
        Assert.DoesNotContain(" · ", summary);
    }

    private static PriceInventoryPushLine Line(Guid variant, string barcode, bool quantityOmitted = false, bool priceOmitted = false) =>
        new(variant, Guid.CreateVersion7(), barcode, 1, 10, 10, "TRY", 1, 1, "h", QuantityOmitted: quantityOmitted, PriceOmitted: priceOmitted);

    // Every line and field the job did not confirm itself must be on a closed listing; at least one line must be.
    [Fact]
    public void A_job_closes_by_the_closure_only_when_every_line_it_left_open_is_on_a_closed_listing()
    {
        var (open, closed) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var kept = Line(open, "A");
        var refused = Line(closed, "B", priceOmitted: true);
        HashSet<Guid> blacklisted = [closed];
        PriceInventoryJobSupersession.ConfirmedRow Own(PriceInventoryPushLine line, bool stock = true, bool price = true) => new(line.OfferId, line.Barcode, DateTimeOffset.UnixEpoch, stock, price);

        // A refused batch of the closed listing alone.
        Assert.Equal(new[] { refused }, PriceInventoryJobSupersession.SaleClosedCovers([refused], blacklisted)!);
        // A review: its own accepted line needs nothing, the refused one is on the closed listing.
        Assert.Equal(new[] { refused }, PriceInventoryJobSupersession.SaleClosedCovers([kept, refused], blacklisted, [Own(kept)])!);
        // A line of another listing the job did not confirm (or confirmed only in part) keeps it.
        Assert.Null(PriceInventoryJobSupersession.SaleClosedCovers([kept, refused], blacklisted));
        Assert.Null(PriceInventoryJobSupersession.SaleClosedCovers([kept, refused], blacklisted, [Own(kept, price: false)]));
        // Nothing on a closed listing: the closure has nothing to say (the later-send rule decides).
        Assert.Null(PriceInventoryJobSupersession.SaleClosedCovers([kept], blacklisted, [Own(kept)]));
        Assert.Null(PriceInventoryJobSupersession.SaleClosedCovers([refused], new HashSet<Guid>()));
        // Its own confirmation of the closed listing's line leaves nothing open there either.
        Assert.Null(PriceInventoryJobSupersession.SaleClosedCovers([refused], blacklisted, [Own(refused)]));
    }

    [Fact]
    public void Any_failed_or_reviewed_job_but_a_settings_block_or_a_replaced_one_is_a_candidate_refused_values_included()
    {
        Assert.True(PriceInventoryJobSupersession.IsSaleClosedCandidate(JobStatus.Blocked, "PRICE_INVENTORY_REJECTED"));
        Assert.True(PriceInventoryJobSupersession.IsSaleClosedCandidate(JobStatus.ManualReview, "PRICE_INVENTORY_PARTIAL_FAILURE"));
        Assert.True(PriceInventoryJobSupersession.IsSaleClosedCandidate(JobStatus.Dead, null));
        Assert.False(PriceInventoryJobSupersession.IsSaleClosedCandidate(JobStatus.Blocked, "EXTERNAL_WRITES_DISABLED"));
        Assert.False(PriceInventoryJobSupersession.IsSaleClosedCandidate(JobStatus.Blocked, "PRICE_INVENTORY_SUPERSEDED"));
        foreach (var status in new[] { JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled, JobStatus.Succeeded, JobStatus.Cancelled })
            Assert.False(PriceInventoryJobSupersession.IsSaleClosedCandidate(status, null));
    }
}

// The same against PostgreSQL, through the composer every send builds with and the scheduler's closing sweep. The scripted
// Trendyol refuses every line of the barcodes it is told are closed with the live text. Made-up codes and values; nothing is
// sent to a marketplace.
[Collection("postgres-integration")]
public sealed class TrendyolSaleClosedPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;
    private const string WritesOn = "{\"ExternalWritesEnabled\":true}";
    private const string ClosedText = "Satışa kapatılan ürünlerin fiyat stoğu güncellenemez.";
    private static readonly string[] Barcodes = ["869300000001", "869300000002", "869300000003", "869300000004"];

    private sealed class ScriptedTrendyol
    {
        private readonly Dictionary<string, string> payloads = new(StringComparer.Ordinal);
        public List<string> Pushes { get; } = [];
        public HashSet<string> Refusing { get; } = new(StringComparer.Ordinal);

        public GoldenMarketplace Port()
        {
            var port = new GoldenMarketplace();
            port.Answers["inventory.Push"] = args =>
            {
                var json = (string)args[0]!;
                Pushes.Add(json);
                var id = $"batch-{Pushes.Count}";
                payloads[id] = json;
                return AdapterResult<RemoteOperationRef>.Success(new(id, "PRICE_INVENTORY", Start.AddMinutes(1)));
            };
            port.Answers["products.GetOperation"] = args =>
            {
                var id = (string)args[0]!;
                var lines = JsonNode.Parse(payloads[id])!["items"]!.AsArray().Select(item =>
                {
                    var barcode = item!["barcode"]!.GetValue<string>();
                    return Refusing.Contains(barcode) ? new RemoteOperationLine(barcode, false, null, ClosedText, false, Reasons: [ClosedText]) : new RemoteOperationLine(barcode, true, null, null, false);
                }).ToList();
                return AdapterResult<RemoteOperationStatus>.Success(new(id, "COMPLETED", lines));
            };
            return port;
        }
    }

    private async Task<(GoldenRun Run, Guid ProductId, Guid[] Variants)> SeedAsync()
    {
        var run = new GoldenRun(fixture, "TRENDYOL") { ConnectionSettingsJson = WritesOn };
        run.Settings["FeatureFlags:ExternalWrites"] = "true";
        var productId = Guid.Empty;
        var variants = new List<Guid>();
        await run.SeedAsync(db =>
        {
            var product = new Product { Id = run.NewId(), TenantId = run.Tenant.Id, Title = "Kara liste ürünü", Description = "golden", Status = ProductStatus.Active, CreatedAt = Start, UpdatedAt = Start };
            productId = product.Id;
            db.Products.Add(product);
            for (var index = 0; index < Barcodes.Length; index++)
            {
                var sku = $"SC-{index + 1}";
                var barcode = Barcodes[index];
                var variant = new ProductVariant { Id = run.NewId(), TenantId = run.Tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku, Barcode = barcode, BarcodeNormalized = barcode, ModelCode = "SC-MODEL", OptionSignature = $"Renk=Siyah|Beden={index}", CreatedAt = Start, UpdatedAt = Start };
                variants.Add(variant.Id);
                db.ProductVariants.Add(variant);
                db.InventoryItems.Add(new InventoryItem { Id = run.NewId(), TenantId = run.Tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 5m, Available = 5m });
                db.ChannelOffers.Add(new ChannelOffer { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, VariantId = variant.Id, ListPrice = 150m, SalePrice = 120m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE" });
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, VariantId = variant.Id, ExternalId = barcode, ExternalBarcode = barcode, ExternalSku = sku, Version = 1 });
            }
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, ResourceType = MarketplaceExternalWritePolicies.Manual, IntervalSeconds = 0, Enabled = true, UserDefined = true });
        });
        return (run, productId, [.. variants]);
    }

    // What a catalog read wrote on the link (the nightly verification, a comparison, an import).
    private async Task ReadSaleStateAsync(GoldenRun run, Guid variantId, string? state, string? reason)
    {
        await using var db = fixture.CreateContext();
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == run.Tenant.Id && x.VariantId == variantId).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.SaleState, state).SetProperty(x => x.SaleStateReason, reason).SetProperty(x => x.SaleStateReadAt, run.Clock.GetUtcNow()));
    }

    private async Task<(ServiceResult<PriceInventoryDraft> Draft, IReadOnlyList<(Guid VariantId, string Sku, string Reason)> SaleClosed)> BuildAsync(GoldenRun run, PriceInventoryBuildOptions options)
    {
        await using var db = fixture.CreateContext(new FrozenClock(Start));
        var composer = new PriceInventoryComposer(db);
        var draft = await composer.BuildAsync(run.Tenant.Id, run.Connection.Id, options, CancellationToken.None);
        return (draft, [.. composer.SaleClosed.Select(x => (x.VariantId, x.Sku, x.Reason))]);
    }

    private static string[] Sent(ServiceResult<PriceInventoryDraft> draft) => [.. draft.Value!.Lines.Select(line => line.Barcode).Order()];

    // A send from the panel ("Fiyat ve Stok Gönder" of the product, or of one variant), run until it ends; the job keeps its end as the queue would.
    private async Task<(Guid JobId, JobExecutionResult Result)> SendFromPanelAsync(GoldenRun run, GoldenMarketplace port, Guid productId, string label, Guid? variantId = null)
    {
        var jobId = run.NewId();
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var draft = await new PriceInventoryComposer(db).BuildAsync(run.Tenant.Id, run.Connection.Id, new() { VariantId = variantId, ProductId = variantId is null ? productId : null }, CancellationToken.None);
            Assert.True(draft.Succeeded, draft.Error?.Code);
            var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(jobId, run.Connection.Id, "SUBMIT", draft.Value!.PayloadHash, draft.Value.PayloadJson, draft.Value.Lines, null, null,
                VariantId: variantId, ProductId: variantId is null ? productId : null, Manual: true));
            db.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"golden-pi:{jobId:N}", EffectIdempotencyKey = $"price-inventory:{label}:{jobId:N}", Status = JobStatus.Leased, AvailableAt = Start, CorrelationId = "golden", CreatedAt = run.Clock.GetUtcNow(), Version = 1, TriggerType = "user" }.Stamped());
            await db.SaveChangesAsync();
        }
        JobExecutionResult result = null!;
        for (var index = 0; index < 4; index++)
        {
            string payloadJson;
            await using (var db = fixture.CreateContext())
                payloadJson = await db.IntegrationJobs.Where(x => x.Id == jobId).Select(x => x.PayloadJson).SingleAsync();
            run.Clock.Advance(TimeSpan.FromSeconds(30));
            result = await run.RunAsync($"{label}-{index}", MarketplaceJobTypes.PriceInventorySync, port, payloadJson, jobId);
            if (result.Kind != JobCompletionKind.Retry) break;
        }
        var status = result.Kind switch
        {
            JobCompletionKind.Succeeded => JobStatus.Succeeded,
            JobCompletionKind.Blocked => JobStatus.Blocked,
            JobCompletionKind.Dead => JobStatus.Dead,
            _ => JobStatus.ManualReview
        };
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, status).SetProperty(x => x.LastErrorCode, result.ErrorCode)
                .SetProperty(x => x.LastErrorSummary, result.ErrorSummary).SetProperty(x => x.CompletedAt, run.Clock.GetUtcNow()));
        return (jobId, result);
    }

    private async Task<IntegrationJob> JobAsync(Guid id)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == id);
    }

    private async Task<List<OperationalIssue>> IssuesAsync(GoldenRun run)
    {
        await using var db = fixture.CreateContext();
        return await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == run.Tenant.Id).ToListAsync();
    }

    private async Task<int> CloseAsync(GoldenRun run)
    {
        await using var db = fixture.CreateContext();
        return await PriceInventoryJobSupersession.CloseAsync(db, run.Clock.GetUtcNow().AddHours(2), CancellationToken.None, run.Tenant.Id);
    }

    // Every automatic path (the event send and the 15-minute catch-up: a whole-connection build; the nightly and hourly checks and
    // "Stok ve Fiyatı Gönder": a resend build; the offer write model decides inside the same build) and a send from the panel for the
    // variant alone leave a blacklisted listing out, and since 21 Dec 2026 an archived one too (ListingSendHold). Stock-zero and unread
    // listings still go; once a read no longer names the blacklist the listing goes again, with nothing written meanwhile.
    [PostgreSqlFact]
    public async Task ABlacklistedOrArchivedListingGetsNoSend_StockZeroAndUnknownStillGo_AndItGoesAgainOnceTheReadClearsIt()
    {
        var (run, _, variants) = await SeedAsync();
        await ReadSaleStateAsync(run, variants[1], ListingSaleState.OffSale, ListingSaleState.Blacklisted);
        await ReadSaleStateAsync(run, variants[2], ListingSaleState.OffSale, ListingSaleState.Archived);
        await ReadSaleStateAsync(run, variants[3], ListingSaleState.OffSale, ListingSaleState.StockZero);
        string[] others = [Barcodes[0], Barcodes[3]];

        var automatic = await BuildAsync(run, new() { Automatic = true });
        Assert.Equal(others, Sent(automatic.Draft));
        Assert.Equal([(variants[1], "SC-2", ListingSaleState.Blacklisted), (variants[2], "SC-3", ListingSaleState.Archived)], automatic.SaleClosed.OrderBy(x => x.Sku));

        var resend = await BuildAsync(run, new() { Automatic = true, ResendVariantIds = variants, ResendPrice = true });
        Assert.Equal(others, Sent(resend.Draft));

        // The panel's send for that variant alone: nothing to send, and the build says why.
        var alone = await BuildAsync(run, new() { VariantId = variants[1] });
        Assert.Equal("NO_EXTERNAL_CHANGES", alone.Draft.Error?.Code);
        Assert.Equal("SC-2", Assert.Single(alone.SaleClosed).Sku);
        var aloneAutomatic = await BuildAsync(run, new() { Automatic = true, VariantId = variants[1] });
        Assert.False(aloneAutomatic.Draft.Succeeded);

        // Nothing of the offer or its marks was written.
        await using (var db = fixture.CreateContext())
        {
            var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id && x.VariantId == variants[1]);
            Assert.Null(offer.LastPriceHash);
            Assert.Null(offer.LastStockProjectionVersion);
            Assert.Null(offer.LastSentAt);
        }

        // The next read no longer names the blacklist: the listing goes again by itself.
        await ReadSaleStateAsync(run, variants[1], ListingSaleState.OnSale, null);
        await ReadSaleStateAsync(run, variants[2], ListingSaleState.OnSale, null);
        var again = await BuildAsync(run, new() { Automatic = true });
        Assert.Equal(Barcodes, Sent(again.Draft));
        Assert.Empty(again.SaleClosed);
    }

    // Live 19 Dec 2026, replayed: sends refused for a listing not yet read as blacklisted (a partly refused batch awaiting review and
    // a refused send of the variant alone) close once a read names the blacklist, with their per-line records and the refused-price
    // mark the old rule left; the refusal of a listing read otherwise (archived) keeps its job. Nothing reopens.
    [PostgreSqlFact]
    public async Task TheRefusedSendsCloseOnceTheReadNamesTheBlacklist_WithTheirRecords_AndAnotherListingsRefusalKeepsItsJob()
    {
        var (run, productId, variants) = await SeedAsync();
        var trendyol = new ScriptedTrendyol();
        trendyol.Refusing.UnionWith([Barcodes[1], Barcodes[2]]);
        var port = trendyol.Port();

        var (partial, partialResult) = await SendFromPanelAsync(run, port, productId, "product");
        Assert.Equal((JobCompletionKind.ManualReview, "PRICE_INVENTORY_PARTIAL_FAILURE"), (partialResult.Kind, partialResult.ErrorCode));
        var (alone, aloneResult) = await SendFromPanelAsync(run, port, productId, "variant", variants[1]);
        Assert.Equal((JobCompletionKind.Blocked, "PRICE_INVENTORY_REJECTED"), (aloneResult.Kind, aloneResult.ErrorCode));
        // The text names the sale closure and the stock: no refused-price mark (it made the next send go stock-only, refused again).
        var issues = await IssuesAsync(run);
        Assert.DoesNotContain(issues, x => x.Code == TrendyolPriceRefusal.Code);
        Assert.Contains(issues, x => x.Status == IssueStatus.Open && x.DedupeKey.StartsWith($"price-inventory:{run.Connection.Id}:{Barcodes[1]}:", StringComparison.Ordinal));
        // A mark the rule of before had left for the blacklisted variant (live: four of them).
        await using (var db = fixture.CreateContext())
        {
            db.OperationalIssues.Add(new OperationalIssue
            {
                Id = Guid.CreateVersion7(),
                TenantId = run.Tenant.Id,
                DedupeKey = TrendyolPriceRefusal.Key(run.Connection.Id, variants[1]),
                Code = TrendyolPriceRefusal.Code,
                Summary = $"Trendyol {Barcodes[1]} için fiyatı reddetti (satış 120,00 TL, liste 150,00 TL): {ClosedText} {TrendyolPriceRefusal.MarkStart}0123456789abcdef]",
                Status = IssueStatus.Open,
                FirstSeenAt = Start,
                LastSeenAt = Start,
                OccurrenceCount = 1
            });
            await db.SaveChangesAsync();
        }

        // Before any read names the closure nothing closes (unknown stays unknown).
        Assert.Equal(0, await CloseAsync(run));

        await ReadSaleStateAsync(run, variants[1], ListingSaleState.OffSale, ListingSaleState.Blacklisted);
        await ReadSaleStateAsync(run, variants[2], ListingSaleState.OffSale, ListingSaleState.Archived);
        Assert.Equal(1, await CloseAsync(run));

        var closed = await JobAsync(alone);
        Assert.Equal((JobStatus.Cancelled, SaleClosedPriceStock.Code), (closed.Status, closed.LastErrorCode));
        Assert.Contains("Trendyol şu ürünleri satışa kapattı (kara liste)", closed.LastErrorSummary);
        Assert.Contains(Barcodes[1], closed.LastErrorSummary);
        // The batch also refused the archived listing: still a problem.
        Assert.Equal(JobStatus.ManualReview, (await JobAsync(partial)).Status);
        issues = await IssuesAsync(run);
        Assert.All(issues.Where(x => x.DedupeKey.StartsWith($"price-inventory:{run.Connection.Id}:{Barcodes[1]}:", StringComparison.Ordinal) || x.Code == TrendyolPriceRefusal.Code), issue =>
        {
            Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (issue.Status, issue.ResolutionKind));
            Assert.EndsWith("Trendyol bu ürünü satışa kapattı (kara liste); güncellenemez; kayıt kapatıldı.", issue.Summary, StringComparison.Ordinal);
        });
        Assert.Contains(issues, x => x.Status == IssueStatus.Open && x.DedupeKey.StartsWith($"price-inventory:{run.Connection.Id}:{Barcodes[2]}:", StringComparison.Ordinal));

        // Read blacklisted too: the review's other lines Trendyol took, so it closes.
        await ReadSaleStateAsync(run, variants[2], ListingSaleState.OffSale, ListingSaleState.Blacklisted);
        Assert.Equal(1, await CloseAsync(run));
        var review = await JobAsync(partial);
        Assert.Equal((JobStatus.Cancelled, SaleClosedPriceStock.Code), (review.Status, review.LastErrorCode));
        Assert.Contains($"{Barcodes[1]}, {Barcodes[2]}", review.LastErrorSummary);
        Assert.Equal(0, await CloseAsync(run));
        await using (var db = fixture.CreateContext())
            Assert.Empty(await OpenJobFailures.Query(db, run.Tenant.Id, includeAcknowledged: true).Where(x => x.Id == partial || x.Id == alone).ToListAsync());

        // The panel's next send of that variant alone sends nothing and says why.
        var pushes = trendyol.Pushes.Count;
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var jobId = run.NewId();
            var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(jobId, run.Connection.Id, "SUBMIT", "stale", "{\"items\":[]}", [], null, null, VariantId: variants[1], Manual: true));
            db.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"golden-pi:{jobId:N}", EffectIdempotencyKey = $"price-inventory:later:{jobId:N}", Status = JobStatus.Leased, AvailableAt = Start, CorrelationId = "golden", CreatedAt = Start, Version = 1, TriggerType = "user" }.Stamped());
            await db.SaveChangesAsync();
            var result = await run.RunAsync("later", MarketplaceJobTypes.PriceInventorySync, port, payload, jobId);
            Assert.Equal((JobCompletionKind.Succeeded, SaleClosedPriceStock.Code), (result.Kind, result.ErrorCode));
            Assert.Equal("Trendyol bu ürünü satışa kapattı (kara liste); güncellenemez. Fiyat ve stok gönderilmedi: SC-2.", result.ErrorSummary);
        }
        Assert.Equal(pushes, trendyol.Pushes.Count);
    }
}
