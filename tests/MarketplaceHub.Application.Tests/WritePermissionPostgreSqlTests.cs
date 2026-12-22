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
public sealed partial class WritePermissionPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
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
        // A test environment meets the write switches like a live one, on every marketplace (owner decision, 10 Dec 2026).
        yield return on with { Environment = "STAGE", Global = false };
        yield return on with { Environment = "STAGE", Switch = false };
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
            if (state.RunRow(run.Tenant.Id, run.Connection.Id, Start.AddMinutes(-30)) is { } openRun) db.FullStockReconcileRuns.Add(openRun);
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
            // A run the sweep started now (a row's own open run was seeded half an hour before).
            run = await db.FullStockReconcileRuns.AsNoTracking().Where(x => x.ConnectionId == seed.ConnectionId && x.CreatedAt >= Start).OrderBy(x => x.CreatedAt).FirstOrDefaultAsync();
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
        var draft = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, seed.ConnectionId, new() { Automatic = true, ResendVariantIds = [seed.VariantId], ResendRideAlong = true }, CancellationToken.None);
        Assert.True(draft.Succeeded, draft.Error?.Code);
        var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(jobId, seed.ConnectionId, "SUBMIT", draft.Value!.PayloadHash, draft.Value.PayloadJson, draft.Value.Lines, null, null,
            Automatic: true, Trigger: PriceStockSendTriggers.Reconcile, ResendVariantIds: [seed.VariantId], ResendRideAlong: true));
        var job = new IntegrationJob { Id = jobId, TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"write-permission:{jobId:N}", EffectIdempotencyKey = $"write-permission:{jobId:N}", Status = JobStatus.Leased, AvailableAt = Start, CorrelationId = "wp", CreatedAt = Start, Version = 1 }.Stamped();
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
                queued = await CatalogServiceGraph.Create(db, null!, seed.Configuration, new FrozenClock(Start), new MemoryCache(new MemoryCacheOptions()))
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
                        && await sales.WritesEnabled(seed.TenantId, seed.ConnectionId, CancellationToken.None)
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

    // End to end: the panel's own services (MarketplaceSalesService: the shipment action queues its job, the return decision
    // is sent at once), the job through the processor, a scripted marketplace, the adapter's gate with the context it got.
    private static readonly string[] OrderActionGateCodes = ["ENVIRONMENT_INVALID", "EXTERNAL_WRITES_DISABLED", "EXTERNAL_WRITE_POLICY_DISABLED", "CAPABILITY_EVIDENCE_REQUIRED"];

    // Pazarama names an order item by a GUID, the others by a number.
    private static RemoteOrder ActionOrder(string platform)
    {
        var lineId = platform == "PAZARAMA" ? "3f1c2a4e-1b2d-4c5e-8f90-a1b2c3d4e5f6" : "1";
        return new("7001", "7001", Start.AddDays(-1), Start.AddHours(-3), "TRY", 100m, 0m, 100m,
            "{\"customerFirstName\":\"Yazma\"}", "{\"city\":\"İstanbul\"}", "{\"city\":\"İstanbul\"}",
            [new RemoteOrderLine(lineId, Sku, Barcode, "Ürün", 2m, 50m, 20m, "Created")],
            [new RemotePackage("7001", null, "Created", Start.AddHours(-3), "ARAS", "TRK7", [new RemotePackageAllocation(lineId, 2m, 0, 0, 0, 0)], 100m, 0m, 100m)], "{}", StoreFrontCode: "TR");
    }

    // The action each marketplace takes from the panel for an open package (Hepsiburada: unpacking).
    private static ShipmentActionCommand ShipmentCommand(string platform) =>
        platform == "HEPSIBURADA" ? new("UNPACK", "{}") : new("PICKING", "{}");

    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task OrderActions_TheRealPathEndToEndAndEvaluateAgree(string platform)
    {
        var rows = new List<string>();
        var states = States(platform).Concat([new GateState(platform, Shipment: false, Return: false), new GateState(platform, Shipment: null, Return: null), new GateState(platform, Environment: "STAGE", Global: false)]);
        foreach (var state in states)
        {
            var seed = await SeedAsync(state);
            await using (var db = fixture.CreateContext(new FrozenClock(Start.AddMinutes(-30))))
            {
                var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), new FrozenClock(Start.AddMinutes(-30)));
                await processor.UpsertOrders(seed.TenantId, seed.ConnectionId, [ActionOrder(platform)], CancellationToken.None);
            }
            // A return claim waiting for the seller's decision on the order's line.
            await using (var db = fixture.CreateContext())
            {
                var order = await db.Orders.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.ConnectionId == seed.ConnectionId && x.ExternalOrderId == "7001");
                var orderLine = await db.OrderLines.AsNoTracking().FirstAsync(x => x.TenantId == seed.TenantId && x.OrderId == order.Id);
                var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, OrderId = order.Id, ExternalClaimId = "9001", Status = ReturnClaimStatus.ActionRequired, RawStatus = "WaitingInAction", LastRemoteModifiedAt = Start.AddHours(-1), CreatedAt = Start.AddHours(-1), UpdatedAt = Start.AddHours(-1), Version = 1 };
                db.ReturnClaims.Add(claim);
                db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ClaimId = claim.Id, OrderLineId = orderLine.Id, ExternalLineId = "9001", Quantity = 1m, RawStatus = "WaitingInAction" });
                await db.SaveChangesAsync();
            }
            foreach (var shipment in new[] { true, false })
            {
                var evaluated = await EvaluateAsync(seed, shipment ? WriteResource.Shipment : WriteResource.Return, WriteTrigger.OrderAction);
                var port = new GoldenMarketplace();
                port.Answers["orders.PackageAction"] = args => AdapterResult<PackageActionResult>.Success(new(((PackageActionCommand)args[0]!).ExternalPackageId, "ACCEPTED", "wp-op"));
                port.Answers["orders.GetHinted"] = _ => AdapterResult<RemoteOrder>.Success(ActionOrder(platform));
                port.Answers["returns.Execute"] = _ => AdapterResult<ReturnActionResult>.Success(new("claim", "ACCEPTED", "wp-return-op"));
                (bool Sent, string Trace) path;
                await using (var db = fixture.CreateContext(new FrozenClock(Start)))
                {
                    var sales = new MarketplaceSalesService(db, new CursorCodec(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), TimeProvider.System), seed.Configuration, null!, port, port, null!, new FrozenClock(Start));
                    if (shipment)
                    {
                        var package = await db.ShipmentPackages.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.ConnectionId == seed.ConnectionId && x.ExternalPackageId == "7001");
                        var queued = await sales.EnqueueShipmentActionAsync(seed.TenantId, package.Id, package.Version, ShipmentCommand(platform), $"wp-{Guid.NewGuid():N}", "wp", CancellationToken.None);
                        if (!queued.Succeeded)
                        {
                            Assert.True(OrderActionGateCodes.Contains(queued.Error!.Code), $"{state} shipment: refused past its gates: {queued.Error.Code} {queued.Error.Message}");
                            path = (false, $"service {queued.Error.Code}");
                        }
                        else
                        {
                            var job = (await JobsAsync(seed, MarketplaceJobTypes.ShipmentAction)).Single(x => x.Id == queued.Value);
                            var (result, calls) = await RunJobAsync(seed, job, port);
                            path = await ActionAdapterAsync(seed, calls, "orders.PackageAction", $"job {result.Kind} {result.ErrorCode}", [MarketplaceCapabilities.ShipmentWrite], [MarketplaceCapabilities.ShipmentWrite]);
                        }
                    }
                    else
                    {
                        var claim = await db.ReturnClaims.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.ConnectionId == seed.ConnectionId);
                        var decided = await sales.ProcessReturnActionInstantAsync(seed.TenantId, Guid.CreateVersion7(), claim.Id, claim.Version, new ReturnDecisionCommand("APPROVE", null, null, null, FinalizedWith: platform == "HEPSIBURADA" ? "Refund" : null), $"wp-{Guid.NewGuid():N}", "wp", CancellationToken.None);
                        if (!decided.Succeeded && OrderActionGateCodes.Contains(decided.Error!.Code)) path = (false, $"service {decided.Error.Code}");
                        else
                        {
                            // The decision is sent at once by the service, or queued for the job (RETURN_ACTION) that sends it.
                            var calls = port.Calls.ToList();
                            if (!calls.Any(call => call.StartsWith("returns.Execute", StringComparison.Ordinal)) && (await JobsAsync(seed, MarketplaceJobTypes.ReturnAction)).FirstOrDefault() is { } job)
                                calls = (await RunJobAsync(seed, job, port)).Calls;
                            path = await ActionAdapterAsync(seed, calls, "returns.Execute", decided.Succeeded ? "decided" : $"service {decided.Error!.Code}", [], [MarketplaceCapabilities.ReturnWrite]);
                        }
                    }
                }
                Agrees(seed, WriteTrigger.OrderAction, path, evaluated, rows);
            }
            await RetireAsync(seed);
        }
        if (platform != "PTTAVM") Covered(rows);
    }

    // --- A test environment (Hepsiburada SIT, Trendyol test store) meets the write switches (owner decision, 10 Dec 2026) -----

    // The order, its package and a return claim waiting for the seller's decision, and a scripted marketplace that would
    // answer every call: a refused path leaves its call list empty.
    private async Task<GoldenMarketplace> SeedOrderAndReturnAsync(Seed seed)
    {
        await using (var db = fixture.CreateContext(new FrozenClock(Start.AddMinutes(-30))))
        {
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), new FrozenClock(Start.AddMinutes(-30)));
            await processor.UpsertOrders(seed.TenantId, seed.ConnectionId, [ActionOrder(seed.State.Platform)], CancellationToken.None);
        }
        await using (var db = fixture.CreateContext())
        {
            var order = await db.Orders.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.ConnectionId == seed.ConnectionId && x.ExternalOrderId == "7001");
            var orderLine = await db.OrderLines.AsNoTracking().FirstAsync(x => x.TenantId == seed.TenantId && x.OrderId == order.Id);
            var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, OrderId = order.Id, ExternalClaimId = "9001", Status = ReturnClaimStatus.ActionRequired, RawStatus = "WaitingInAction", LastRemoteModifiedAt = Start.AddHours(-1), CreatedAt = Start.AddHours(-1), UpdatedAt = Start.AddHours(-1), Version = 1 };
            db.ReturnClaims.Add(claim);
            db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ClaimId = claim.Id, OrderLineId = orderLine.Id, ExternalLineId = "9001", Quantity = 1m, RawStatus = "WaitingInAction" });
            await db.SaveChangesAsync();
        }
        var port = new GoldenMarketplace();
        port.Answers["orders.PackageAction"] = args => AdapterResult<PackageActionResult>.Success(new(((PackageActionCommand)args[0]!).ExternalPackageId, "ACCEPTED", "wp-op"));
        port.Answers["orders.GetHinted"] = _ => AdapterResult<RemoteOrder>.Success(ActionOrder(seed.State.Platform));
        port.Answers["returns.Execute"] = _ => AdapterResult<ReturnActionResult>.Success(new("claim", "ACCEPTED", "wp-return-op"));
        return port;
    }

    // What each manual path of the connection answers: the refusal (code and message) or "queued" / "sent".
    private async Task<List<string>> ManualPathsAsync(Seed seed, GoldenMarketplace port)
    {
        static string Answer<T>(string path, ServiceResult<T> result, string accepted) => result.Succeeded ? $"{path}: {accepted}" : $"{path}: {result.Error!.Code} | {result.Error.Message}";
        var answers = new List<string>();
        await using var db = fixture.CreateContext(new FrozenClock(Start));
        var codec = new CursorCodec(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), TimeProvider.System);
        var sales = new MarketplaceSalesService(db, codec, seed.Configuration, null!, port, port, null!, new FrozenClock(Start));
        var package = await db.ShipmentPackages.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.ConnectionId == seed.ConnectionId && x.ExternalPackageId == "7001");
        answers.Add(Answer("shipment action", await sales.EnqueueShipmentActionAsync(seed.TenantId, package.Id, package.Version, ShipmentCommand(seed.State.Platform), $"wp-{Guid.NewGuid():N}", "wp", CancellationToken.None), "queued"));
        var claim = await db.ReturnClaims.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.ConnectionId == seed.ConnectionId);
        answers.Add(Answer("return decision", await sales.ProcessReturnActionInstantAsync(seed.TenantId, Guid.CreateVersion7(), claim.Id, claim.Version, new ReturnDecisionCommand("APPROVE", null, null, null, FinalizedWith: seed.State.Platform == "HEPSIBURADA" ? "Refund" : null), $"wp-{Guid.NewGuid():N}", "wp", CancellationToken.None), "sent"));
        var inventory = new InventoryService(db, codec, new FrozenClock(Start), seed.Configuration);
        answers.Add(Answer("panel price and stock send", await inventory.EnqueueProductPriceInventorySyncAsync(seed.TenantId, seed.ProductId, seed.ConnectionId, $"wp-{Guid.NewGuid():N}", "wp", CancellationToken.None), "queued"));
        return answers;
    }

    // With a write switch off a STAGE connection is refused exactly as the live one is (same code, same message) on the
    // shipment action, the return decision and the panel's price and stock send, and nothing goes to the marketplace.
    [PostgreSqlTheory]
    [InlineData("HEPSIBURADA", false, true)]
    [InlineData("HEPSIBURADA", true, false)]
    [InlineData("HEPSIBURADA", false, false)]
    [InlineData("TRENDYOL", false, true)]
    [InlineData("TRENDYOL", true, false)]
    [InlineData("TRENDYOL", false, false)]
    public async Task TestEnvironment_WithAWriteSwitchOff_SendsNothingAndIsRefusedAsTheLiveConnectionIs(string platform, bool global, bool connectionSwitch)
    {
        var answers = new Dictionary<string, List<string>>();
        foreach (var environment in new[] { "STAGE", "PRODUCTION" })
        {
            var seed = await SeedAsync(new GateState(platform, Environment: environment, Global: global, Switch: connectionSwitch));
            var port = await SeedOrderAndReturnAsync(seed);
            answers[environment] = await ManualPathsAsync(seed, port);
            Assert.Empty(port.Calls);
            await RetireAsync(seed);
        }
        Assert.Equal(3, answers["STAGE"].Count);
        Assert.StartsWith("shipment action: EXTERNAL_WRITES_DISABLED | ", answers["STAGE"][0], StringComparison.Ordinal);
        Assert.StartsWith("return decision: EXTERNAL_WRITES_DISABLED | ", answers["STAGE"][1], StringComparison.Ordinal);
        Assert.StartsWith($"panel price and stock send: {PanelPriceStockSendPolicy.BlockedCode} | ", answers["STAGE"][2], StringComparison.Ordinal);
        Assert.Equal(answers["PRODUCTION"], answers["STAGE"]);
    }

    // With both switches on the test environment goes as it did: the shipment action and the panel send are queued, the return
    // decision reaches the marketplace.
    [PostgreSqlTheory]
    [InlineData("HEPSIBURADA")]
    [InlineData("TRENDYOL")]
    public async Task TestEnvironment_WithBothSwitchesOn_IsLetThroughAsBefore(string platform)
    {
        var seed = await SeedAsync(new GateState(platform, Environment: "STAGE"));
        var port = await SeedOrderAndReturnAsync(seed);
        var answers = await ManualPathsAsync(seed, port);
        Assert.Equal(["shipment action: queued", "return decision: sent", "panel price and stock send: queued"], answers);
        Assert.Contains(port.Calls, call => call.StartsWith("returns.Execute", StringComparison.Ordinal));
        await RetireAsync(seed);
    }

    // The Trendyol test store's own write paths that had no switch check at all (owner decision, 10 Dec 2026): the test order and
    // the LABEL_WRITE probe (a Picking request and a common label) need both switches; the LABEL_READ probe only reads and does not.
    [PostgreSqlTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TrendyolTestStore_TestOrderAndLabelWriteProbe_NeedBothSwitches(bool global, bool connectionSwitch)
    {
        var run = new GoldenRun(fixture, "TRENDYOL") { Environment = "STAGE", ExternalStoreId = "2738", ConnectionSettingsJson = connectionSwitch ? "{\"ExternalWritesEnabled\":true}" : null };
        run.Settings["FeatureFlags:ExternalWrites"] = global ? "true" : "false";
        await run.SeedAsync();
        await using (var db = fixture.CreateContext(new FrozenClock(Start.AddMinutes(-30))))
        {
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), new FrozenClock(Start.AddMinutes(-30)));
            await processor.UpsertOrders(run.Tenant.Id, run.Connection.Id, [ActionOrder("TRENDYOL")], CancellationToken.None);
        }
        try
        {
            var both = global && connectionSwitch;
            var actor = Guid.CreateVersion7();
            var port = new GoldenMarketplace();
            await using var db = fixture.CreateContext(new FrozenClock(Start));
            var codec = new CursorCodec(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), TimeProvider.System);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(run.Settings).Build();
            var sales = new MarketplaceSalesService(db, codec, configuration, null!, port, port, null!, new FrozenClock(Start));
            var package = await db.ShipmentPackages.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id && x.ConnectionId == run.Connection.Id);

            var orderKey = $"wp-{Guid.NewGuid():N}";
            var order = await sales.EnqueueStageTestOrderAsync(run.Tenant.Id, actor, run.Connection.Id, orderKey, "wp", CancellationToken.None);
            var write = await sales.EnqueueLabelCapabilityProbeAsync(run.Tenant.Id, actor, package.Id, package.Version, MarketplaceCapabilities.LabelWrite, 1, 10m, $"wp-{Guid.NewGuid():N}", "wp", CancellationToken.None);
            var read = await sales.EnqueueLabelCapabilityProbeAsync(run.Tenant.Id, actor, package.Id, package.Version, MarketplaceCapabilities.LabelRead, 1, 10m, $"wp-{Guid.NewGuid():N}", "wp", CancellationToken.None);

            Assert.Equal(both, order.Succeeded);
            if (!both) Assert.Equal("EXTERNAL_WRITES_DISABLED", order.Error!.Code);
            if (both)
            {
                // Its key belongs to its connection: the same one is answered with its job, the test store set up anew under it is refused.
                var again = await sales.EnqueueStageTestOrderAsync(run.Tenant.Id, actor, run.Connection.Id, orderKey, "wp", CancellationToken.None);
                Assert.Equal(order.Value, again.Value);
                var second = IdempotencyTargetKit.Connection(run.Tenant.Id, "TRENDYOL");
                (second.Environment, second.ExternalStoreId) = ("STAGE", "2738");
                await using (var seeding = fixture.CreateContext())
                {
                    await seeding.PlatformConnections.Where(x => x.Id == run.Connection.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "DELETED"));
                    seeding.PlatformConnections.Add(second);
                    await seeding.SaveChangesAsync();
                }
                var other = await sales.EnqueueStageTestOrderAsync(run.Tenant.Id, actor, second.Id, orderKey, "wp", CancellationToken.None);
                Assert.Equal((409, "IDEMPOTENCY_KEY_CONFLICT"), (other.Error?.Status, other.Error?.Code));
                await db.PlatformConnections.Where(x => x.Id == second.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "DELETED"));
                await db.PlatformConnections.Where(x => x.Id == run.Connection.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "ACTIVE"));
            }
            Assert.Equal(!both, write.Error?.Code == "EXTERNAL_WRITES_DISABLED");
            Assert.True(read.Succeeded, read.Error?.Message);
            Assert.Equal(both ? 1 : 0, await db.IntegrationJobs.AsNoTracking().CountAsync(x => x.TenantId == run.Tenant.Id && x.JobType == MarketplaceJobTypes.StageTestOrder));
            Assert.Empty(port.Calls);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.PlatformConnections.Where(x => x.Id == run.Connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, "DELETED"));
        }
    }

    // The marketplace call the path made (PTT AVM's adapter refuses every shipment action and return decision), then the
    // adapter's own gate with the operation it was given.
    private async Task<(bool Sent, string Trace)> ActionAdapterAsync(Seed seed, List<string> calls, string method, string trace, string[] hepsiburadaEvidence, string[] shopifyScopes)
    {
        var call = calls.FirstOrDefault(x => x.StartsWith(method, StringComparison.Ordinal));
        if (call is null) return (false, $"{trace}: no marketplace call");
        if (seed.State.Platform == "PTTAVM") return (false, "PttAVM adapter: unsupported");
        return await AdapterAsync(seed, call.Contains("op=Automatic", StringComparison.Ordinal) ? IntegrationOperation.Automatic : IntegrationOperation.Manual, hepsiburadaEvidence, shopifyScopes);
    }

    // --- An open full-check run ---------------------------------------------------------------------------------

    // The real sweep skips the slot while a run of the connection is open. A paused deep run is a lasting hold: Evaluate says
    // Closed (FULL_RECONCILE_RUN_PAUSED) on both lines. A running run holds only this moment: Evaluate says CheckedAtSend with
    // RUN_IN_PROGRESS, never Open. With no open run the same schedule starts (the control row).
    [PostgreSqlTheory]
    [InlineData("N11")]
    [InlineData("TRENDYOL")]
    public async Task AnOpenRun_TheRealSweepAndEvaluateAgree(string platform)
    {
        foreach (var (openRun, hourly) in new[] { ("PAUSED", false), ("PAUSED", true), ("RUNNING", false), ("RUNNING", true), (null as string, false), (null, true) })
        {
            var state = new GateState(platform, Schedule: hourly ? "HOURLY" : "DAILY", CycleMode: "DIFF", OpenRun: openRun);
            var seed = await SeedAsync(state, scheduleHour: hourly ? 13 : 12);
            var trigger = hourly ? WriteTrigger.HourlyReconcile : WriteTrigger.NightlyReconcile;
            var evaluated = await EvaluateAsync(seed, WriteResource.Stock, trigger);
            var path = await FullReconcileAsync(seed, hourly);
            var line = $"{state} {trigger}: path {(path.Sent ? "sent" : "held")} ({path.Trace}), evaluate {evaluated.State} [{string.Join(",", evaluated.Reasons.Select(x => x.Code))}]";
            switch (openRun)
            {
                case "PAUSED":
                    Assert.False(path.Sent, line);
                    Assert.Equal(WritePermissionState.Closed, evaluated.State);
                    Assert.Contains(evaluated.Reasons, x => x.Code == "FULL_RECONCILE_RUN_PAUSED");
                    break;
                case "RUNNING":
                    Assert.False(path.Sent, line);
                    Assert.Equal(WritePermissionState.CheckedAtSend, evaluated.State);
                    Assert.Contains(evaluated.SendTimeChecks, x => x.Code == "RUN_IN_PROGRESS");
                    break;
                default:
                    Assert.True(path.Sent, line);
                    Assert.True(evaluated.Allowed, line);
                    break;
            }
            await RetireAsync(seed);
        }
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
