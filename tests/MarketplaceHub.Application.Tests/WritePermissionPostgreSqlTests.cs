using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-012: for every row of the matrix, the REAL send path's decision equals WritePermission.Evaluate's. Each row seeds one
// connection (its status, environment, switch, policies, capabilities, schedule, credential and the server's flags), runs the
// path as the panel and the worker run it (the outbox, the scheduler, the full-reconcile sweep, the panel's services, the job
// processor with a scripted marketplace) and asks the adapter's own write gate (ExternalWriteGate, IntegrationRuntimePolicy and
// the evidence check each adapter makes, as each adapter calls them) with the context the job gave the marketplace call. The
// row is "sent" when the request passed every gate; Evaluate must say Open or CheckedAtSend exactly then, Closed otherwise.
// Item conditions are kept satisfied (one active, linked offer with a valid price and stock) and the order read off, so the
// row is about the connection's gates alone; OrderFreshness_HoldsTheDispatch_AndEvaluateSaysCheckedAtSend covers that gate.
[Collection("postgres-integration")]
public sealed class WritePermissionPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;
    private const string Barcode = "869300000077";
    private const string Sku = "WP-1";

    private sealed record Seed(GoldenRun Run, GateState State, Guid ProductId, Guid VariantId, Guid OfferId)
    {
        public Guid TenantId => Run.Tenant.Id;
        public Guid ConnectionId => Run.Connection.Id;
        public IConfiguration Configuration => new ConfigurationBuilder().AddInMemoryCollection(Run.Settings).Build();
    }

    // The states of the matrix: everything on as on live, then one gate off at a time.
    private static IEnumerable<GateState> States(string platform, bool rowsAlwaysPresent = false)
    {
        var on = new GateState(platform);
        yield return on;
        yield return on with { Global = false };
        yield return on with { Switch = false };
        yield return on with { Price = false };
        yield return on with { Stock = false };
        if (!rowsAlwaysPresent) yield return on with { Price = null };
        yield return on with { Status = "VERIFIED" };
        yield return on with { Status = "DISABLED" };
        yield return on with { Environment = "STAGE" };
        if (platform is "HEPSIBURADA" or "SHOPIFY") yield return on with { Capabilities = false };
        if (platform == "HEPSIBURADA") yield return on with { HepsiburadaBasic = false };
        if (platform == "PTTAVM") yield return on with { Manual = false };
        yield return on with { Credential = false };
    }

    private async Task<Seed> SeedAsync(GateState state, int scheduleHour = 12)
    {
        var run = new GoldenRun(fixture, state.Platform, state.Status) { Environment = state.Environment, ExternalStoreId = GateState.StoreId, ConnectionSettingsJson = state.SettingsJson };
        run.Settings["FeatureFlags:ExternalWrites"] = state.Global ? "true" : "false";
        run.Settings["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = state.InvoiceWrites ? "true" : "false";
        if (state.HepsiburadaBasic) run.Settings["Hepsiburada:AuthenticationMode"] = "BASIC";
        Guid productId = Guid.Empty, variantId = Guid.Empty, offerId = Guid.Empty;
        await run.SeedAsync(db =>
        {
            run.Connection.ApiVersion = state.ApiVersion;
            run.Connection.LastErrorCode = state.LastError;
            var product = new Product { Id = run.NewId(), TenantId = run.Tenant.Id, Title = "Yazma durumu ürünü", Description = "test", Status = ProductStatus.Active, CreatedAt = Start, UpdatedAt = Start };
            productId = product.Id;
            db.Products.Add(product);
            if (state.Platform == "PTTAVM")
                db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, ProductId = product.Id, ExternalId = "WP-MODEL", ExternalCode = "WP-MODEL" });
            var variant = new ProductVariant { Id = run.NewId(), TenantId = run.Tenant.Id, ProductId = product.Id, Sku = Sku, SkuNormalized = Sku, Barcode = Barcode, BarcodeNormalized = Barcode, ModelCode = "WP-MODEL", OptionSignature = "Renk=Siyah|Beden=S", CreatedAt = Start, UpdatedAt = Start };
            variantId = variant.Id;
            db.ProductVariants.Add(variant);
            db.InventoryItems.Add(new InventoryItem { Id = run.NewId(), TenantId = run.Tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 5m, Available = 5m, ProjectionVersion = 1 });
            // A price the marketplace confirmed before (110 for this code), so no scheduled run holds it as a first-ever price.
            var offer = new ChannelOffer
            {
                Id = run.NewId(),
                TenantId = run.Tenant.Id,
                ConnectionId = run.Connection.Id,
                VariantId = variant.Id,
                ListPrice = 150m,
                SalePrice = 120m,
                Currency = "TRY",
                VatRate = 20m,
                VatInclusion = "INCLUDED",
                RoundingMode = "HALF_EVEN",
                Status = "ACTIVE",
                LastSentCode = Barcode,
                LastSentSalePrice = 110m,
                LastSentListPrice = 150m
            };
            offerId = offer.Id;
            db.ChannelOffers.Add(offer);
            var externalId = state.Platform switch { "HEPSIBURADA" => "HBV00001WRITEPERM", "SHOPIFY" => "gid://shopify/ProductVariant/80077", _ => Barcode };
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, VariantId = variant.Id, ExternalId = externalId, ExternalBarcode = Barcode, ExternalSku = Sku, Version = 1 });
            db.ConnectionSyncPolicies.AddRange(state.Policies(run.Tenant.Id, run.Connection.Id));
            db.PlatformCapabilities.AddRange(state.CapabilityRows(run.Tenant.Id, run.Connection.Id));
            if (state.ScheduleRow(run.Tenant.Id, run.Connection.Id, scheduleHour) is { } schedule) db.FullStockReconcileSchedules.Add(schedule);
            if (state.Credential)
                db.PlatformCredentials.Add(new PlatformCredential { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, CredentialType = "API_KEY", ProtectedPayload = "write-permission-test", MaskedHint = "****", CreatedAt = Start });
        });
        return new(run, state, productId, variantId, offerId);
    }

    // The row leaves the shared database alone: its connection no longer runs and its schedule is off.
    private async Task RetireAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        await db.PlatformConnections.Where(x => x.Id == seed.ConnectionId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, "DELETED"));
        await db.FullStockReconcileSchedules.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Frequency, FullStockReconcilePolicy.Off));
    }

    private async Task<WritePermissionResult> EvaluateAsync(Seed seed, WriteResource resource, WriteTrigger trigger)
    {
        await using var db = fixture.CreateContext();
        var snapshot = await WriteGateSnapshot.LoadAsync(db, seed.Configuration, seed.TenantId, seed.ConnectionId, CancellationToken.None);
        return WritePermission.Evaluate(snapshot!, resource, trigger);
    }

    private async Task<List<IntegrationJob>> JobsAsync(Seed seed, string jobType)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.TenantId && x.ConnectionId == seed.ConnectionId && x.JobType == jobType).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync();
    }

    private async Task<List<IntegrationJob>> AllJobsAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.TenantId && x.ConnectionId == seed.ConnectionId).OrderBy(x => x.CreatedAt).ToListAsync();
    }

    private static GoldenMarketplace Marketplace()
    {
        var port = new GoldenMarketplace();
        var number = 0;
        port.Answers["inventory.Push"] = _ => AdapterResult<RemoteOperationRef>.Success(new($"wp-op-{++number}", "PRICE_INVENTORY", Start));
        return port;
    }

    private async Task<(JobExecutionResult Result, List<string> Calls)> RunJobAsync(Seed seed, IntegrationJob job, GoldenMarketplace port)
    {
        await using var db = fixture.CreateContext(new FrozenClock(Start));
        var result = await seed.Run.Processor(db, port).ProcessAsync(seed.TenantId, seed.ConnectionId, job.JobType, job.PayloadJson, "write-permission", CancellationToken.None, job.Id);
        var calls = port.Calls.ToList();
        port.Calls.Clear();
        return (result, calls);
    }

    // SUBMIT of the queued PRICE_INVENTORY_SYNC through the job processor; when the marketplace call is made, the adapter's own
    // price-and-stock gate with the operation the job gave it.
    private async Task<(bool Sent, string Trace)> SubmitAsync(Seed seed, IntegrationJob job)
    {
        var (result, calls) = await RunJobAsync(seed, job, Marketplace());
        var push = calls.FirstOrDefault(call => call.StartsWith("inventory.Push", StringComparison.Ordinal));
        if (push is null) return (false, $"submit {result.Kind} {result.ErrorCode}");
        var operation = push.Contains("op=Automatic", StringComparison.Ordinal) ? IntegrationOperation.Automatic : IntegrationOperation.Manual;
        return await AdapterAsync(seed, operation, [MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite], [MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite]);
    }

    // The adapters' write gates as each adapter calls them, on the stored connection: a credential (every LoadAsync), Trendyol's
    // settings reader and CanWrite, Hepsiburada's BASIC mode, AllowsRuntimeWrite and HasVerifiedWriteEvidenceAsync, Shopify's
    // CanWriteAsync (both switches, AllowsExternalWrite, one verified record per scope), the others' WriteBlocked
    // (AllowsProductionWrite). invoiceDeliveryWrites: the automatic invoice delivery's own adapter condition.
    private async Task<(bool Sent, string Trace)> AdapterAsync(Seed seed, IntegrationOperation operation, string[] hepsiburadaEvidence, string[] shopifyScopes, bool automaticInvoice = false)
    {
        await using var db = fixture.CreateContext();
        var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == seed.ConnectionId);
        var credential = await db.PlatformCredentials.AsNoTracking().AnyAsync(x => x.ConnectionId == seed.ConnectionId && x.RevokedAt == null);
        var capabilities = await db.PlatformCapabilities.AsNoTracking().Where(x => x.ConnectionId == seed.ConnectionId).ToListAsync();
        var configuration = seed.Configuration;
        var global = ExternalWriteGate.GlobalWritesEnabled(configuration);
        var context = new AdapterContext(seed.TenantId, seed.ConnectionId, "wp", "wp", Start, Operation: operation, IsAutomaticInvoiceMarketplaceDelivery: automaticInvoice);
        bool Verified(string code) => capabilities.Count(x => x.Code == code) == 1 && CapabilityEvidencePolicy.IsVerifiedWriteCapability(capabilities.Single(x => x.Code == code), connection, code);
        var invoiceAllowed = !automaticInvoice || IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDelivery(connection, context, configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites"));
        if (!credential) return (false, "adapter: no credential");
        var sent = connection.PlatformCode switch
        {
            "TRENDYOL" => TrendyolReader(connection) is { } trendyolSwitch && IntegrationRuntimePolicy.AllowsExternalWrite(connection, context, global, trendyolSwitch) && invoiceAllowed,
            "HEPSIBURADA" => string.Equals(configuration["Hepsiburada:AuthenticationMode"], "BASIC", StringComparison.OrdinalIgnoreCase)
                && ExternalWriteGate.AllowsRuntimeWrite(connection, context, global) && hepsiburadaEvidence.All(Verified) && invoiceAllowed,
            "SHOPIFY" => global && ExternalWriteGate.ConnectionWritesEnabled(connection.SettingsJson)
                && IntegrationRuntimePolicy.AllowsExternalWrite(connection, context, true, true) && shopifyScopes.All(Verified) && invoiceAllowed,
            "N11" or "PAZARAMA" or "PTTAVM" => ExternalWriteGate.AllowsProductionWrite(connection, global),
            _ => false
        };
        return (sent, $"adapter {operation}");
    }

    // TrendyolAuthenticationHandler.LoadAsync's settings: API V2, a User-Agent identity it accepts; the record's switch.
    private static bool? TrendyolReader(PlatformConnection connection)
    {
        if (connection.ApiVersion != "V2") return null;
        using var document = JsonDocument.Parse(connection.SettingsJson);
        if (!document.RootElement.TryGetProperty("UserAgentIdentity", out var identity) || !Infrastructure.Adapters.Trendyol.TrendyolUserAgentPolicy.IsHeaderSafe(identity.GetString())) return null;
        return document.RootElement.TryGetProperty("ExternalWritesEnabled", out var enabled) && enabled.ValueKind == JsonValueKind.True;
    }

    private static void Agrees(Seed seed, WriteTrigger trigger, (bool Sent, string Trace) path, WritePermissionResult evaluated, List<string> rows)
    {
        var line = $"{seed.State} {trigger}: path {(path.Sent ? "sent" : "held")} ({path.Trace}), evaluate {evaluated.State} [{string.Join(",", evaluated.Reasons.Select(x => x.Code))}]";
        rows.Add(line);
        Assert.True(path.Sent == evaluated.Allowed, line);
        Assert.DoesNotContain(evaluated.Reasons, x => x.Code.StartsWith("GATE_CLOSED_", StringComparison.Ordinal));
    }

    // A matrix that proves something: some rows really sent, some were really held.
    private static void Covered(List<string> rows)
    {
        Assert.Contains(rows, row => row.Contains(": path sent", StringComparison.Ordinal));
        Assert.Contains(rows, row => row.Contains(": path held", StringComparison.Ordinal));
    }

    public static TheoryData<string> PlatformData() => [.. GateState.Platforms];

    // --- Price and stock: a panel change and a poll's follow-up ------------------------------------------------------

    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task ChangeDispatch_TheRealPathAndEvaluateAgree(string platform)
    {
        var rows = new List<string>();
        foreach (var state in States(platform))
        {
            var seed = await SeedAsync(state);
            var evaluated = await EvaluateAsync(seed, WriteResource.Stock, WriteTrigger.ChangeDispatch);
            Assert.Equal(evaluated.State, (await EvaluateAsync(seed, WriteResource.Price, WriteTrigger.ChangeDispatch)).State);
            await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            {
                await StockProjectionOutbox.EnqueueAsync(db, seed.TenantId, [new StockProjectionChange(seed.VariantId, 1, "write-permission-change")], Start, CancellationToken.None);
                await db.SaveChangesAsync();
            }
            Agrees(seed, WriteTrigger.ChangeDispatch, await DispatchAsync(seed), evaluated, rows);
            await RetireAsync(seed);
        }
        Covered(rows);
    }

    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task FollowUp_TheRealPathAndEvaluateAgree(string platform)
    {
        var rows = new List<string>();
        foreach (var state in States(platform))
        {
            var seed = await SeedAsync(state);
            var evaluated = await EvaluateAsync(seed, WriteResource.Stock, WriteTrigger.FollowUp);
            await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            {
                await StockProjectionOutbox.EnqueueSupersededAsync(db, seed.TenantId, seed.ConnectionId, Guid.CreateVersion7(), [seed.VariantId], Start, CancellationToken.None);
                await db.SaveChangesAsync();
            }
            Agrees(seed, WriteTrigger.FollowUp, await DispatchAsync(seed), evaluated, rows);
            await RetireAsync(seed);
        }
        Covered(rows);
    }

    // The dispatch the outbox queued, through the job processor; then the push it queued.
    private async Task<(bool Sent, string Trace)> DispatchAsync(Seed seed)
    {
        var dispatch = (await JobsAsync(seed, MarketplaceJobTypes.StockProjectionDispatch)).SingleOrDefault();
        if (dispatch is null) return (false, "no dispatch queued");
        var (result, _) = await RunJobAsync(seed, dispatch, Marketplace());
        var push = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).SingleOrDefault();
        return push is null ? (false, $"dispatch {result.Kind} {result.ErrorCode}") : await SubmitAsync(seed, push);
    }

    // --- Price and stock: "Bekleyen Stok ve Fiyat Gönderimi" ---------------------------------------------------------

    // The scheduler's own pass queues the scan (every row keeps its policies explicit: the pass fills missing ones).
    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task CatchUpScan_TheRealPathAndEvaluateAgree(string platform)
    {
        var rows = new List<string>();
        // No full-check schedule: its run (due at the same moment) would hold the connection's stock lane and the scan would wait.
        foreach (var state in States(platform, rowsAlwaysPresent: true).Append(new GateState(platform, CatchUp: false)).Select(state => state with { Schedule = null }))
        {
            var seed = await SeedAsync(state);
            var evaluated = await EvaluateAsync(seed, WriteResource.Stock, WriteTrigger.CatchUpScan);
            await using (var db = fixture.CreateStrictContext())
                await new ScheduledJobProducer(db, new FrozenClock(Start), seed.Configuration).EnqueueDueAsync(CancellationToken.None);
            var scan = (await JobsAsync(seed, MarketplaceJobTypes.StockReconciliation)).SingleOrDefault(x => x.JobDedupKey.StartsWith("scheduled:stock-reconcile-short:", StringComparison.Ordinal));
            (bool, string) path;
            if (scan is null) path = (false, $"no scan queued; queued: {string.Join(",", (await AllJobsAsync(seed)).Select(x => $"{x.JobType}/{x.JobDedupKey}"))}");
            else
            {
                var (result, _) = await RunJobAsync(seed, scan, Marketplace());
                var push = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).SingleOrDefault();
                path = push is null ? (false, $"scan {result.Kind} {result.ErrorCode}") : await SubmitAsync(seed, push);
            }
            Agrees(seed, WriteTrigger.CatchUpScan, path, evaluated, rows);
            await RetireAsync(seed);
        }
        Covered(rows);
    }

    // --- Price and stock: the full check's deep run and hourly cycles ---------------------------------------------

    private static IEnumerable<GateState> ScheduleStates(string platform, bool hourly)
    {
        foreach (var state in States(platform, rowsAlwaysPresent: true))
            yield return hourly ? state with { Schedule = "HOURLY", CycleMode = "DIFF" } : state;
        yield return new GateState(platform, Schedule: null);
        yield return new GateState(platform, Schedule: "OFF");
        if (hourly)
        {
            yield return new GateState(platform, Schedule: "HOURLY", CycleMode: "SHADOW");
            yield return new GateState(platform, Schedule: "DAILY");
        }
    }

    // The deep run: the sweep starts the run at its slot (12:00 in Istanbul, JobGolden.Start), its first round queues the
    // batch, the batch's SUBMIT goes to the marketplace.
    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task NightlyReconcile_TheRealPathAndEvaluateAgree(string platform)
    {
        var rows = new List<string>();
        foreach (var state in ScheduleStates(platform, hourly: false))
        {
            var seed = await SeedAsync(state, scheduleHour: 12);
            var evaluated = await EvaluateAsync(seed, WriteResource.Stock, WriteTrigger.NightlyReconcile);
            Agrees(seed, WriteTrigger.NightlyReconcile, await FullReconcileAsync(seed, hourly: false), evaluated, rows);
            await RetireAsync(seed);
        }
        Covered(rows);
    }

    // An hourly cycle: the schedule's deep hour is 13:00, so the 12:00 slot is a cycle. A DIFF cycle reads the marketplace
    // before it sends; the batch it would queue is an automatic PRICE_INVENTORY_SYNC like the deep run's, sent the same way.
    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task HourlyReconcile_TheRealPathAndEvaluateAgree(string platform)
    {
        var rows = new List<string>();
        foreach (var state in ScheduleStates(platform, hourly: true))
        {
            var seed = await SeedAsync(state, scheduleHour: 13);
            var evaluated = await EvaluateAsync(seed, WriteResource.Stock, WriteTrigger.HourlyReconcile);
            Agrees(seed, WriteTrigger.HourlyReconcile, await FullReconcileAsync(seed, hourly: true), evaluated, rows);
            await RetireAsync(seed);
        }
        // PTT AVM has no hourly cycle at all: every row is held there.
        if (platform != "PTTAVM") Covered(rows);
    }

    private async Task<(bool Sent, string Trace)> FullReconcileAsync(Seed seed, bool hourly)
    {
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            await FullStockReconcileRuns.SweepAsync(db, seed.Configuration, Start, CancellationToken.None);
        FullStockReconcileRun? run;
        string? skip;
        await using (var db = fixture.CreateContext())
        {
            run = await db.FullStockReconcileRuns.AsNoTracking().Where(x => x.ConnectionId == seed.ConnectionId).OrderBy(x => x.CreatedAt).FirstOrDefaultAsync();
            skip = await db.FullStockReconcileSchedules.AsNoTracking().Where(x => x.ConnectionId == seed.ConnectionId).Select(x => x.LastSkipReason).FirstOrDefaultAsync();
        }
        if (run is null) return (false, $"no run ({skip ?? "not due"})");
        if (hourly)
        {
            Assert.Equal(FullStockReconcileCycles.Hourly, run.Cycle);
            if (run.Mode != FullStockReconcileModes.Diff) return (false, $"hourly {run.Mode} sends nothing");
            return await SubmitAsync(seed, await QueueAutomaticBatchAsync(seed));
        }
        Assert.Null(run.Cycle);
        var round = (await JobsAsync(seed, MarketplaceJobTypes.StockReconciliation)).FirstOrDefault(x => x.JobDedupKey.StartsWith(FullStockReconcilePolicy.DedupPrefix, StringComparison.Ordinal));
        if (round is null) return (false, $"run {run.Status} queued no round");
        var (result, _) = await RunJobAsync(seed, round, Marketplace());
        var batch = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).SingleOrDefault();
        return batch is null ? (false, $"round {result.Kind} {result.ErrorCode}") : await SubmitAsync(seed, batch);
    }

    // The automatic batch an hourly DIFF cycle queues for a difference it found: the variant's request built by the composer,
    // Automatic, carried as a resend of the variant (as the run's batches are).
    private async Task<IntegrationJob> QueueAutomaticBatchAsync(Seed seed)
    {
        var jobId = Guid.CreateVersion7();
        await using var db = fixture.CreateContext(new FrozenClock(Start));
        var draft = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, seed.ConnectionId, CancellationToken.None, automatic: true, resendVariantIds: [seed.VariantId], resendRideAlong: true);
        Assert.True(draft.Succeeded, draft.Error?.Code);
        var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(jobId, seed.ConnectionId, "SUBMIT", draft.Value!.PayloadHash, draft.Value.PayloadJson, draft.Value.Lines, null, null,
            Automatic: true, Trigger: PriceStockSendTriggers.Reconcile, ResendVariantIds: [seed.VariantId], ResendRideAlong: true));
        var job = new IntegrationJob { Id = jobId, TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"write-permission:{jobId:N}", EffectIdempotencyKey = $"write-permission:{jobId:N}", Status = JobStatus.Leased, AvailableAt = Start, CorrelationId = "wp", CreatedAt = Start, Version = 1 };
        db.IntegrationJobs.Add(job);
        await db.SaveChangesAsync();
        return job;
    }

    // --- Price and stock: "Platformlarda Güncelle" ------------------------------------------------------------------

    private static readonly string[] PanelSendGateCodes = ["ACTIVE_CONNECTION_REQUIRED", "ENVIRONMENT_INVALID", PanelPriceStockSendPolicy.BlockedCode, PttAvmManualWritePolicy.DisabledCode];

    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task ManualPanelSend_TheRealPathAndEvaluateAgree(string platform)
    {
        var rows = new List<string>();
        foreach (var state in States(platform).Append(new GateState(platform, Price: false, Stock: null)))
        {
            var seed = await SeedAsync(state);
            var evaluated = await EvaluateAsync(seed, WriteResource.Stock, WriteTrigger.ManualPanelSend);
            ServiceResult<Guid> queued;
            await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            {
                var service = new InventoryService(db, new CursorCodec(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), TimeProvider.System), new FrozenClock(Start), seed.Configuration);
                queued = await service.EnqueueProductPriceInventorySyncAsync(seed.TenantId, seed.ProductId, seed.ConnectionId, $"wp-{Guid.NewGuid():N}", "wp", CancellationToken.None);
            }
            (bool, string) path;
            if (!queued.Succeeded)
            {
                Assert.True(PanelSendGateCodes.Contains(queued.Error!.Code), $"{state}: the panel send failed past its gates: {queued.Error.Code} {queued.Error.Message}");
                path = (false, $"panel {queued.Error.Code}");
            }
            else path = await SubmitAsync(seed, (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Single(x => x.Id == queued.Value));
            Agrees(seed, WriteTrigger.ManualPanelSend, path, evaluated, rows);
            await RetireAsync(seed);
        }
        if (platform != "SHOPIFY") Covered(rows);
    }

    // --- Product publication ("Yayınla") ----------------------------------------------------------------------------

    private static readonly string[] PublicationGateCodes = ["ACTIVE_CONNECTION_REQUIRED", "ENVIRONMENT_INVALID", "EXTERNAL_WRITES_DISABLED", "SHOPIFY_PUBLICATION_SCOPES_REQUIRED", "HEPSIBURADA_AUTHENTICATION_UNVERIFIED", "HEPSIBURADA_WRITE_CAPABILITY_EVIDENCE_REQUIRED", PttAvmManualWritePolicy.DisabledCode];

    // The panel's service decides with its gates before it composes the card (a refusal names the gate); the job's SUBMIT asks
    // JobWriteSwitches (the switches, PTT AVM's MANUAL_WRITE, Hepsiburada's mode and evidence) and the adapter its create gate.
    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task Publication_TheRealGatesAndEvaluateAgree(string platform)
    {
        var rows = new List<string>();
        foreach (var state in States(platform).Append(new GateState(platform, Environment: "STAGE", LastError: "AUTH_FAILED")))
        {
            var seed = await SeedAsync(state);
            var evaluated = await EvaluateAsync(seed, WriteResource.Publication, WriteTrigger.Publication);
            ServiceResult<PublicationEnqueued> queued;
            await using (var db = fixture.CreateContext(new FrozenClock(Start)))
                queued = await new CatalogService(db, null!, seed.Configuration, new FrozenClock(Start), new MemoryCache(new MemoryCacheOptions()))
                    .EnqueuePublicationWithSkippedAsync(seed.TenantId, seed.ProductId, seed.ConnectionId, $"wp-{Guid.NewGuid():N}", "wp", CancellationToken.None);
            (bool, string) path;
            if (!queued.Succeeded && PublicationGateCodes.Contains(queued.Error!.Code)) path = (false, $"service {queued.Error.Code}");
            else
            {
                bool submit;
                await using (var db = fixture.CreateContext())
                {
                    var switches = new JobWriteSwitches(db, seed.Configuration);
                    submit = (state.Status is "ACTIVE" or "VERIFIED")
                        && await switches.ExternalWriteMasterAllowedAsync(seed.TenantId, seed.ConnectionId, CancellationToken.None)
                        && (!PttAvmManualWritePolicy.Applies(platform) || await switches.PttAvmManualWritesAllowedAsync(seed.TenantId, seed.ConnectionId, CancellationToken.None))
                        && (platform != "HEPSIBURADA" || string.Equals(seed.Configuration["Hepsiburada:AuthenticationMode"], "BASIC", StringComparison.OrdinalIgnoreCase)
                            && await switches.HasHepsiburadaPublicationEvidenceAsync(seed.TenantId, seed.ConnectionId, CancellationToken.None));
                }
                path = !submit ? (false, "submit refused")
                    : await AdapterAsync(seed, IntegrationOperation.Manual, HepsiburadaStageCertificationPolicy.PublicationEvidenceCapabilities(seed.Run.Connection),
                        [MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.PublicationRead, MarketplaceCapabilities.PublicationWrite]);
            }
            Agrees(seed, WriteTrigger.Publication, path, evaluated, rows);
            await RetireAsync(seed);
        }
        Covered(rows);
    }

    // --- Shipment actions and return decisions ----------------------------------------------------------------------

    // ShipmentService and ReturnDecisionService ask SalesContext in this order (stage, production, the switches, Hepsiburada's
    // RETURN_WRITE record outside STAGE, the policy row), ActionJobService asks JobWriteSwitches.ExternalWriteAllowedAsync, and
    // the adapter its write gate; PTT AVM has no shipment or return write.
    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task OrderActions_TheRealGatesAndEvaluateAgree(string platform)
    {
        var rows = new List<string>();
        var states = States(platform).Concat([new GateState(platform, Shipment: false, Return: false), new GateState(platform, Shipment: null, Return: null), new GateState(platform, Environment: "STAGE", Global: false)]);
        foreach (var state in states)
        {
            var seed = await SeedAsync(state);
            foreach (var shipment in new[] { true, false })
            {
                var evaluated = await EvaluateAsync(seed, shipment ? WriteResource.Shipment : WriteResource.Return, WriteTrigger.OrderAction);
                var policy = shipment ? MarketplaceExternalWritePolicies.Shipment : MarketplaceExternalWritePolicies.Return;
                bool service, job;
                await using (var db = fixture.CreateContext())
                {
                    var sales = new SalesContext(db, null!, seed.Configuration, null!, null!, null!, null!, new FrozenClock(Start));
                    var stage = await sales.IsStageConnection(seed.TenantId, seed.ConnectionId, CancellationToken.None);
                    service = (stage || await sales.IsProductionConnection(seed.TenantId, seed.ConnectionId, CancellationToken.None))
                        && (stage || await sales.WritesEnabled(seed.TenantId, seed.ConnectionId, CancellationToken.None))
                        && (shipment || platform != "HEPSIBURADA" || stage || await sales.Supported(seed.TenantId, seed.ConnectionId, MarketplaceCapabilities.ReturnWrite, CancellationToken.None))
                        && (await sales.ExternalWritePolicyAsync(seed.TenantId, seed.ConnectionId, policy, CancellationToken.None)).Enabled;
                    job = state.Status is "ACTIVE" or "VERIFIED" && await new JobWriteSwitches(db, seed.Configuration).ExternalWriteAllowedAsync(seed.TenantId, seed.ConnectionId, policy, CancellationToken.None);
                }
                (bool, string) path = !service ? (false, "service refused") : !job ? (false, "job refused")
                    : platform == "PTTAVM" ? (false, "PttAVM adapter: unsupported")
                    : await AdapterAsync(seed, IntegrationOperation.Manual, shipment ? [MarketplaceCapabilities.ShipmentWrite] : [], [shipment ? MarketplaceCapabilities.ShipmentWrite : MarketplaceCapabilities.ReturnWrite]);
                Agrees(seed, WriteTrigger.OrderAction, path, evaluated, rows);
            }
            await RetireAsync(seed);
        }
        if (platform != "PTTAVM") Covered(rows);
    }

    // --- The order-read freshness gate ----------------------------------------------------------------------------

    // With the order read on and its hot cursor not yet past the change, the dispatch waits (ORDER_READ_PENDING) instead of
    // sending: Evaluate says CheckedAtSend with ORDER_READ_FRESHNESS, never Open.
    [PostgreSqlFact]
    public async Task OrderFreshness_HoldsTheDispatch_AndEvaluateSaysCheckedAtSend()
    {
        var seed = await SeedAsync(new GateState("N11", Orders: true));
        await using (var db = fixture.CreateContext())
        {
            db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, ResourceType = OrderFreshnessGatePolicy.OrderReadCursor, LastAttemptAt = Start.AddMinutes(-5), LastSuccessAt = Start.AddMinutes(-5) });
            await db.SaveChangesAsync();
        }
        var evaluated = await EvaluateAsync(seed, WriteResource.Stock, WriteTrigger.ChangeDispatch);
        Assert.Equal(WritePermissionState.CheckedAtSend, evaluated.State);
        Assert.Contains(evaluated.SendTimeChecks, x => x.Code == "ORDER_READ_FRESHNESS");
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            await StockProjectionOutbox.EnqueueAsync(db, seed.TenantId, [new StockProjectionChange(seed.VariantId, 1, "write-permission-fresh")], Start, CancellationToken.None);
            await db.SaveChangesAsync();
        }
        var dispatch = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.StockProjectionDispatch));
        var (result, _) = await RunJobAsync(seed, dispatch, Marketplace());
        Assert.Equal(OrderFreshnessGatePolicy.WaitCode, result.ErrorCode);
        Assert.Empty(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync));
        await RetireAsync(seed);
    }

    // The service reads the stored state through the same snapshot: a connection of another tenant is not found.
    [PostgreSqlFact]
    public async Task TheService_AnswersOnlyTheTenantsOwnMarketplaceConnection()
    {
        var seed = await SeedAsync(new GateState("TRENDYOL"));
        await using var db = fixture.CreateContext();
        var service = new WritePermissionService(db, seed.Configuration, new FrozenClock(Start));
        var view = await service.DiagnoseAsync(seed.TenantId, seed.ConnectionId, CancellationToken.None);
        Assert.True(view.Succeeded);
        Assert.Equal(WritePermissionService.Lines.Count, view.Value!.Lines.Count);
        Assert.Equal("RESOURCE_NOT_FOUND", (await service.DiagnoseAsync(Guid.CreateVersion7(), seed.ConnectionId, CancellationToken.None)).Error?.Code);
        await RetireAsync(seed);
        Assert.Equal("RESOURCE_NOT_FOUND", (await service.DiagnoseAsync(seed.TenantId, seed.ConnectionId, CancellationToken.None)).Error?.Code);
    }
}
