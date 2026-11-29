using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A connection set passive for a while and then active again (owner questions, 29 Nov 2026). Invented order numbers and
// codes only.
[Collection("postgres-integration")]
public sealed class PassiveReactivationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // "Panel stock was 10, four were sold on the marketplace while the connection was passive: does it drop to 6 after
    // activation?" The activation's full order read stores the gap's orders through the same ingestion as any read
    // (OrderIngestionService.ProjectOrderReservations): a line read for the first time takes its units whatever its status
    // (OrderInventoryStockPolicy.InitialBaselineQuantity), a line cancelled in full takes none, a return gives nothing back
    // by itself (only the owner's "Stoğa Ekle", RETURN_PASS). Reading the same orders again moves nothing a second time.
    // With automatic price/stock writes off nothing is queued for the other marketplaces.
    [PostgreSqlFact]
    public async Task TheActivationReadTakesTheGapsOrdersFromPanelStockOnce()
    {
        var (tenant, connection) = await SeedAsync("PAZARAMA");
        var items = new Dictionary<string, Guid>();
        foreach (var sku in new[] { "PSV-OPEN", "PSV-DELIVERED", "PSV-CANCELLED", "PSV-RETURNED" })
            items[sku] = await AddStockedVariantAsync(tenant.Id, sku, 10m);
        await CaughtUpStoreAsync(tenant.Id, connection.Id);
        await SetStatusAsync(connection.Id, "DISABLED");
        await SetStatusAsync(connection.Id, "ACTIVE");

        var now = fixture.Now;
        var gap = new List<RemoteOrder>();
        for (var n = 1; n <= 4; n++)
        {
            gap.Add(Remote($"PSV-O-{n}", "PSV-OPEN", now.AddDays(-20), "Created", (1m, 0m, 0m, 0m, 0m)));
            gap.Add(Remote($"PSV-D-{n}", "PSV-DELIVERED", now.AddDays(-20), "Delivered", (1m, 0m, 1m, 1m, 0m)));
            gap.Add(Remote($"PSV-C-{n}", "PSV-CANCELLED", now.AddDays(-20), "Cancelled", (0m, 1m, 0m, 0m, 0m), cancelled: 1m));
            gap.Add(Remote($"PSV-R-{n}", "PSV-RETURNED", now.AddDays(-20), "Returned", (1m, 0m, 1m, 1m, 1m)));
        }
        var full = JsonSerializer.Serialize(new { connectionId = connection.Id, externalOrderId = (string?)null, full = true });
        await RunAsync(tenant.Id, connection.Id, bootstrap: true, full, gap);

        Assert.Equal(new decimal[] { 6m, 6m, 10m, 6m }, await OnHandAsync(items["PSV-OPEN"], items["PSV-DELIVERED"], items["PSV-CANCELLED"], items["PSV-RETURNED"]));

        // The next regular read sees the same orders again: nothing moves a second time.
        await RunAsync(tenant.Id, connection.Id, bootstrap: false, "{}", gap.Select(order => order with { LastModifiedAt = order.LastModifiedAt.AddMinutes(1) }).ToList());
        Assert.Equal(new decimal[] { 6m, 6m, 10m, 6m }, await OnHandAsync(items["PSV-OPEN"], items["PSV-DELIVERED"], items["PSV-CANCELLED"], items["PSV-RETURNED"]));

        await using var check = fixture.CreateContext();
        Assert.False(await check.IntegrationJobs.AnyAsync(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.StockProjectionDispatch));
        Assert.Equal(12, await check.StockLedgerEntries.CountAsync(x => x.TenantId == tenant.Id && x.MovementType == "ORDER_RECEIVED"));
    }

    // Gap 3: after passive → active the order cursor still has its old LastSuccessAt, so a read that stored the pause's
    // orders after a failed (or still running) activation read announced them all, new ones and cancellations alike.
    // Re-activation now counts as catching up until the activation's full order read succeeded or an order read completed
    // after it; the cursor itself is not touched.
    [PostgreSqlFact]
    public async Task AReadAfterAFailedActivationReadAnnouncesNothingUntilTheStoreCaughtUp()
    {
        var (tenant, connection) = await SeedAsync("PAZARAMA");
        await CaughtUpStoreAsync(tenant.Id, connection.Id);
        var now = DateTimeOffset.UtcNow;
        // An order the owner already had as work before the pause.
        await RunAsync(tenant.Id, connection.Id, bootstrap: true, "{}", [Remote("PSV-K-1", "PSV-NOTICE", now.AddDays(-10), "Created", (1m, 0m, 0m, 0m, 0m))]);
        await SetStatusAsync(connection.Id, "DISABLED");
        await SetStatusAsync(connection.Id, "ACTIVE");
        // The activation's full order read ended without success (its retries used up).
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PazaramaOrderRecoverySync, $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:3:orders", JobStatus.Dead, DateTimeOffset.UtcNow);

        // The next regular read brings the pause's orders: two new ones of today and the old one cancelled meanwhile.
        await RunAsync(tenant.Id, connection.Id, bootstrap: false, "{}", [
            Remote("PSV-N-1", "PSV-NOTICE", now.AddHours(-3), "Created", (1m, 0m, 0m, 0m, 0m)),
            Remote("PSV-N-2", "PSV-NOTICE", now.AddHours(-2), "Created", (1m, 0m, 0m, 0m, 0m)),
            Remote("PSV-K-1", "PSV-NOTICE", now.AddDays(-10), "Cancelled", (0m, 1m, 0m, 0m, 0m), cancelled: 1m, modifiedAt: now.AddHours(-1))]);
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(4, await db.Orders.CountAsync(x => x.TenantId == tenant.Id));
            Assert.False(await db.PanelNotifications.AnyAsync(x => x.TenantId == tenant.Id));
            // The cursor's data position is as it was.
            var cursor = await db.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ResourceType == NewOrderNoticePolicy.CaughtUpCursor);
            Assert.True(cursor.LastSuccessAt < now.AddDays(-20));
        }

        // An order read completes after the activation: the store has caught up and a really new order is announced.
        await using (var db = fixture.CreateContext())
            await db.SyncCursors.Where(x => x.TenantId == tenant.Id && x.ResourceType == NewOrderNoticePolicy.CaughtUpCursor)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.LastSuccessAt, DateTimeOffset.UtcNow));
        await RunAsync(tenant.Id, connection.Id, bootstrap: false, "{}", [Remote("PSV-N-3", "PSV-NOTICE", now.AddMinutes(-5), "Created", (1m, 0m, 0m, 0m, 0m))]);
        await using var check = fixture.CreateContext();
        Assert.Equal("Pazarama: 1 yeni paket, sipariş PSV-N-3", (await check.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).Message);
    }

    // A successful activation read is the catch-up's end: the next read announces again.
    [PostgreSqlFact]
    public async Task ASuccessfulActivationReadEndsTheCatchUp()
    {
        var (tenant, connection) = await SeedAsync("PAZARAMA");
        await CaughtUpStoreAsync(tenant.Id, connection.Id);
        var jobId = await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PazaramaOrderRecoverySync, $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:3:orders", JobStatus.Leased, DateTimeOffset.UtcNow);
        var now = DateTimeOffset.UtcNow;
        await RunAsync(tenant.Id, connection.Id, bootstrap: false, "{}", [Remote("PSV-S-1", "PSV-NOTICE", now.AddMinutes(-9), "Created", (1m, 0m, 0m, 0m, 0m))]);
        await using (var db = fixture.CreateContext())
        {
            Assert.False(await db.PanelNotifications.AnyAsync(x => x.TenantId == tenant.Id));
            await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Succeeded));
        }
        await RunAsync(tenant.Id, connection.Id, bootstrap: false, "{}", [Remote("PSV-S-2", "PSV-NOTICE", now.AddMinutes(-2), "Created", (1m, 0m, 0m, 0m, 0m))]);
        await using var check = fixture.CreateContext();
        Assert.Equal("Pazarama: 1 yeni paket, sipariş PSV-S-2", (await check.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).Message);
    }

    // Gaps 4 and 5: when the activation's last read ends, one shared bell notice says what was covered, what the pause
    // left out by data kind (stored facts only), and lists the write jobs stopped while passive, linking to İşlem Takibi
    // filtered to them. Nothing is queued again; a second call writes nothing.
    [PostgreSqlFact]
    public async Task TheLastActivationReadLeavesOneNoteWithTheUncoveredPeriodsAndTheStoppedWrites()
    {
        var (tenant, connection) = await SeedAsync("TRENDYOL");
        var activatedAt = DateTimeOffset.UtcNow.AddMinutes(-30);
        var disabledAt = activatedAt.AddDays(-150);
        await using (var db = fixture.CreateContext())
        {
            await db.PlatformConnections.Where(x => x.Id == connection.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.DisabledAt, disabledAt));
            db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = NewOrderNoticePolicy.CaughtUpCursor, LastSuccessAt = disabledAt.AddHours(-2) });
            await db.SaveChangesAsync();
        }
        var prefix = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:4:";
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderRecoverySync, prefix + "orders", JobStatus.Succeeded, activatedAt);
        var questions = await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.QuestionSync, prefix + "questions", JobStatus.Pending, activatedAt);
        var returns = await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, prefix + "returns", JobStatus.Leased, activatedAt);
        // Stopped while passive: two shipment actions (named); a read and a write stopped for another reason are not.
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ShipmentAction, $"psv-ship-1-{Guid.NewGuid():N}", JobStatus.Blocked, disabledAt.AddDays(1), "CONNECTION_INACTIVE", disabledAt.AddDays(2));
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ShipmentAction, $"psv-ship-2-{Guid.NewGuid():N}", JobStatus.Blocked, disabledAt.AddDays(3), "CONNECTION_INACTIVE", disabledAt.AddDays(4));
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.QuestionSync, $"psv-read-{Guid.NewGuid():N}", JobStatus.Blocked, disabledAt.AddDays(1), "CONNECTION_INACTIVE", disabledAt.AddDays(2));
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ShipmentAction, $"psv-ship-3-{Guid.NewGuid():N}", JobStatus.Blocked, disabledAt.AddDays(1), "EXTERNAL_WRITE_POLICY_DISABLED", disabledAt.AddDays(2));

        // The question read still waits: no note yet.
        await RecordNoteAsync(tenant.Id, connection.Id, returns);
        await using (var db = fixture.CreateContext())
        {
            Assert.False(await db.PanelNotifications.AnyAsync(x => x.TenantId == tenant.Id));
            await db.IntegrationJobs.Where(x => x.Id == questions).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Succeeded));
        }
        await RecordNoteAsync(tenant.Id, connection.Id, returns);
        await RecordNoteAsync(tenant.Id, connection.Id, returns);

        await using var check = fixture.CreateContext();
        var note = await check.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
        var pause = Day(disabledAt.AddHours(-2));
        var reach = Day(activatedAt.AddMonths(-3));
        Assert.Equal((ReactivationCatchUpPolicy.ClientKey(connection.Id, 4), "WARNING", "CONNECTION", ReactivationCatchUpPolicy.Title, (Guid?)null), (note.ClientKey, note.Severity, note.Category, note.Title, note.UserId));
        Assert.StartsWith($"Trendyol bağlantısı {pause} tarihinden beri okunmuyordu; etkinleştirmeden sonraki okuma tamamlandı. Aradaki hakedişler okundu. Okunamayan dönem: siparişler {pause}–{reach} arası", note.Message);
        Assert.Contains($"müşteri soruları {pause}–{reach} arası", note.Message);
        Assert.EndsWith("Pasifken durdurulan 2 işlem: Paket Durumu Gönderimi (2); kendiliğinden yeniden gönderilmez, İşlem Takibi'nden elle Tekrar Gönder gerekir.", note.Message);
        Assert.Equal(("/jobs?yon=yazma&statu=BLOCKED&aralik=tum&ara=CONNECTION_INACTIVE&platform=trendyol", ReactivationCatchUpPolicy.ActionLabel, 2), (note.Href, note.ActionLabel, note.Count));
        // Nothing was queued again.
        Assert.Equal(7, await check.IntegrationJobs.CountAsync(x => x.TenantId == tenant.Id));
        // The bell lists it with the other server notices.
        Assert.Contains(await new PanelNotificationService(check, fixture.TimeProvider).NewOrdersAsync(tenant.Id, Guid.CreateVersion7(), CancellationToken.None), x => x.ClientKey == note.ClientKey);
    }

    // Gap 1: the question read after a long pause reads from a day before its last success, in Trendyol's two-week windows,
    // over as many runs as it takes, then goes back to its live window.
    [PostgreSqlFact]
    public async Task TheQuestionReadCatchesUpFromItsLastSuccessInTwoWeekWindows()
    {
        var (tenant, connection) = await SeedAsync("TRENDYOL");
        var now = new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);
        await using (var db = fixture.CreateContext())
        {
            db.MarketplaceQuestionSyncStates.Add(new MarketplaceQuestionSyncState { TenantId = tenant.Id, ConnectionId = connection.Id, HistoryImported = true, HistoryStartedAt = now.AddMonths(-6), ProgressStatus = "IDLE", LastSuccessAt = now.AddDays(-40) });
            await db.SaveChangesAsync();
        }
        var port = new RecordingQuestionPort();
        for (var run = 0; run < 3; run++)
            await SyncQuestionsAsync(tenant.Id, connection.Id, port, now);

        Assert.Equal(15, port.Requests.Count);
        Assert.Equal(now.AddDays(-41), port.Requests.Min(x => x.StartDate));
        Assert.All(port.Requests, x => Assert.True(x.EndDate - x.StartDate <= TimeSpan.FromDays(14)));
        var windows = port.Requests.Select(x => (x.StartDate, x.EndDate)).Distinct().OrderBy(x => x.StartDate).ToList();
        Assert.Equal(3, windows.Count);
        Assert.Equal(now, windows[^1].EndDate);
        Assert.All(windows.Zip(windows.Skip(1)), pair => Assert.Equal(pair.First.EndDate, pair.Second.StartDate));
        await using (var db = fixture.CreateContext())
        {
            var cursor = await db.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ResourceType == MarketplaceQuestionService.CatchUpResource);
            Assert.Null(cursor.LastModifiedWatermark);
            Assert.Equal(now, cursor.LastSuccessAt);
        }

        // Caught up: the next run reads its live window again.
        port.Requests.Clear();
        await SyncQuestionsAsync(tenant.Id, connection.Id, port, now);
        Assert.All(port.Requests, x => Assert.Equal((now.AddDays(-14), now), (x.StartDate!.Value, x.EndDate!.Value)));
    }

    // Gap 2: a Hepsiburada finance read whose last success is older than its 60 days goes back to it (at most 180 days).
    [PostgreSqlFact]
    public async Task AHepsiburadaFinanceReadAfterAGapGoesBackToItsLastSuccess()
    {
        var (tenant, connection) = await SeedAsync("HEPSIBURADA");
        var now = new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);
        await using (var db = fixture.CreateContext())
        {
            db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "FINANCE", LastSuccessAt = now.AddDays(-100) });
            await db.SaveChangesAsync();
        }
        var port = new RecordingFinancePort();
        await using (var db = fixture.CreateContext())
        {
            var handler = new MarketplaceHub.Infrastructure.Jobs.Handlers.HepsiburadaFinanceSyncJobHandler(db, port, new FixedClock(now), new ConfigurationBuilder().Build());
            var outcome = await handler.HandleAsync(new JobRequest(tenant.Id, connection.Id, MarketplaceJobTypes.HepsiburadaFinanceSync, "{}", "psv-finance", null), CancellationToken.None);
            Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorSummary);
        }
        Assert.Equal(now.AddDays(-101), port.Windows.Min(x => x.Start));
        Assert.All(port.Windows, x => Assert.True(x.End - x.Start < TimeSpan.FromDays(30)));
    }

    // Gap 5: an automatic delivery retry stopped because the marketplace connection is passive sends nothing and does not
    // use one of the five automatic attempts. Before, the attempt was counted first and the skip recorded after it.
    [PostgreSqlFact]
    public async Task ADeliveryRetryStoppedByAPassiveConnectionUsesNoAttempt()
    {
        var seed = await SeedInvoiceAsync();
        await using (var db = fixture.CreateContext())
        {
            var processor = new InvoicingJobProcessor(db, null!, null!, null!, fixture.TimeProvider,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true", ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = "true" }).Build(),
                new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
            Assert.True((await processor.ProcessAsync(seed.TenantId, null, InvoicingJobTypes.InvoiceDueScan, "{}", "psv-invoice-scan", CancellationToken.None)).Succeeded);
        }
        await using var check = fixture.CreateContext();
        var invoice = await check.Invoices.AsNoTracking().SingleAsync(x => x.Id == seed.InvoiceId);
        Assert.Equal(InvoiceMarketplaceAutoDeliveryPolicy.ConnectionNotLiveCode, invoice.LastErrorCode);
        Assert.Equal(0, invoice.DeliveryRetryAttempts);
        Assert.Null(invoice.DeliveryRetryNextAt);
        // Only the earlier, dead delivery job: nothing new was queued.
        Assert.Equal(1, await check.IntegrationJobs.CountAsync(x => x.TenantId == seed.TenantId && x.JobType == InvoicingJobTypes.MarketplaceDelivery));
    }

    private async Task<(Guid TenantId, Guid InvoiceId)> SeedInvoiceAsync()
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"psv-inv-{Guid.NewGuid():N}"[..30], DisplayName = "psv-invoice", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var marketplace = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Trendyol", ExternalStoreId = $"s-{Guid.NewGuid():N}", Status = "DISABLED", DisabledAt = now.AddDays(-2), ApiVersion = "V1", SettingsJson = "{\"externalWritesEnabled\":true}" };
        var provider = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL_EFATURAM", Environment = "PRODUCTION", DisplayName = "E-Faturam", ExternalStoreId = $"e-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "1.0.0" };
        var profile = new LegalEntityProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "profile", ProtectedTaxId = "protected", MaskedTaxId = "E-Faturam", AddressSnapshotJson = "{}", ContactSnapshotJson = "{}", Status = "ACTIVE", CreatedAt = now, UpdatedAt = now };
        var policy = new InvoicePolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProviderConnectionId = provider.Id, TriggerState = "MANUAL_CONFIRMED", PackageScope = "SHIPMENT_PACKAGE", DueRule = "IMMEDIATE", RoundingRule = "LINE_HALF_AWAY_FROM_ZERO", AdjustmentRule = "REJECT_OVER_ONE_KURUS", CreatedAt = now, UpdatedAt = now };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = marketplace.Id, ExternalOrderId = "psv-inv-order", OrderNumber = "PSV-INV-1", Currency = "TRY", GrossAmount = 120m, NetAmount = 120m, OrderedAt = now.AddDays(-3), LastRemoteModifiedAt = now.AddDays(-3), CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var package = new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = marketplace.Id, OrderId = order.Id, ExternalPackageId = "psv-inv-package", GrossAmount = 120m, NetAmount = 120m, Status = ShipmentPackageStatus.Delivered, RawStatus = "Delivered", StatusOccurredAt = now.AddDays(-1), MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var invoice = new Invoice { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, OrderFiscalGuarded = true, ProviderConnectionId = provider.Id, LegalEntityProfileId = profile.Id, InvoicePolicyId = policy.Id, InvoiceType = "EARSIVFATURA", SequencePurpose = "SALE", Status = InvoiceStatus.Accepted, Currency = "TRY", TaxExclusiveTotal = 100m, TaxTotal = 20m, PayableTotal = 120m, Note = InvoiceAmounts.TurkishInvoiceNote(120m), IdempotencyKey = $"psv-inv:{Guid.NewGuid():N}", ExternalReference = $"remote-{Guid.NewGuid():N}", InvoiceNumber = $"GIB2026{Random.Shared.NextInt64(100_000_000, 999_999_999)}", IssuedAt = now.AddDays(-3), CreatedAt = now.AddDays(-3), UpdatedAt = now.AddHours(-1), Version = 1 };
        var asset = new FileAsset { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Classification = "INVOICE_DOCUMENT", RelativePath = "psv/invoice.pdf", MimeType = "application/pdf", SizeBytes = 10, Sha256 = new string('B', 64), Status = "ACTIVE", CreatedAt = now };
        var document = new InvoiceDocument { Id = Guid.CreateVersion7(), TenantId = tenant.Id, InvoiceId = invoice.Id, DocumentType = "PDF", FileAssetId = asset.Id, Sha256 = asset.Sha256, PermanentUrl = "https://documents.example.test/psv.pdf", CreatedAt = now };
        // The earlier delivery job used up its retries without sending: the retry needs a delivery.
        var deadDelivery = new IntegrationJob { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = marketplace.Id, JobType = InvoicingJobTypes.MarketplaceDelivery, PayloadJson = JsonSerializer.Serialize(new { invoiceId = invoice.Id }), PayloadVersion = 1, PayloadHash = "psv", JobDedupKey = $"{InvoicingJobTypes.MarketplaceDelivery}:{invoice.Id}:after-document", EffectIdempotencyKey = $"{InvoicingJobTypes.MarketplaceDelivery}:{invoice.Id}:after-document", Status = JobStatus.Dead, AvailableAt = now.AddYears(5), CorrelationId = "psv-dead", CreatedAt = now.AddDays(-2), CompletedAt = now.AddDays(-2), Version = 1 };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.AddRange(marketplace, provider);
        db.LegalEntityProfiles.Add(profile);
        db.InvoicePolicies.Add(policy);
        db.Orders.Add(order);
        db.ShipmentPackages.Add(package);
        db.Invoices.Add(invoice);
        db.FileAssets.Add(asset);
        db.InvoiceDocuments.Add(document);
        db.IntegrationJobs.Add(deadDelivery);
        await db.SaveChangesAsync();
        return (tenant.Id, invoice.Id);
    }

    private async Task RecordNoteAsync(Guid tenantId, Guid connectionId, Guid jobId)
    {
        await using var db = fixture.CreateContext();
        await Processor(db).RecordReactivationCatchUpAsync(tenantId, connectionId, jobId, bootstrapJob: true);
    }

    private async Task SyncQuestionsAsync(Guid tenantId, Guid connectionId, IQuestionPort port, DateTimeOffset now)
    {
        await using var db = fixture.CreateContext();
        var result = await new MarketplaceQuestionService(db, port, new FixedClock(now), Microsoft.Extensions.Logging.Abstractions.NullLogger<MarketplaceQuestionService>.Instance)
            .SyncConnectionAsync(tenantId, connectionId, null, CancellationToken.None);
        Assert.Null(result.Error);
    }

    private async Task<Guid> AddJobAsync(Guid tenantId, Guid connectionId, string jobType, string dedupKey, JobStatus status, DateTimeOffset createdAt, string? errorCode = null, DateTimeOffset? completedAt = null)
    {
        var job = new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            JobType = jobType,
            PayloadJson = JsonSerializer.Serialize(new { connectionId }),
            PayloadVersion = 1,
            PayloadHash = "psv",
            JobDedupKey = dedupKey,
            EffectIdempotencyKey = dedupKey,
            Status = status,
            // Far in the future, so a worker test sharing the database never takes these jobs.
            AvailableAt = createdAt.AddYears(5),
            LeaseExpiresAt = status == JobStatus.Leased ? createdAt.AddYears(5) : null,
            LastErrorCode = errorCode,
            CorrelationId = "psv",
            CreatedAt = createdAt,
            CompletedAt = completedAt,
            Version = 1
        };
        await using var db = fixture.CreateContext();
        db.IntegrationJobs.Add(job);
        await db.SaveChangesAsync();
        return job.Id;
    }

    private static string Day(DateTimeOffset value) => value.ToOffset(TurkeyClock.Offset).ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RecordingQuestionPort : IQuestionPort
    {
        public List<QuestionPollRequest> Requests { get; } = [];

        public Task<AdapterResult<MarketplaceQuestionPage>> ListQuestionsAsync(AdapterContext context, QuestionPollRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(AdapterResult<MarketplaceQuestionPage>.Success(new([], request.Page, 0, 0)));
        }

        public Task<AdapterResult<RemoteMarketplaceQuestion>> GetQuestionAsync(AdapterContext context, string questionId, string kind, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteQuestionAnswerResult>> AnswerQuestionAsync(AdapterContext context, string questionId, string kind, string answer, CancellationToken cancellationToken) => throw new NotSupportedException();
        public QuestionReportCapability ReportCapability(string platformCode) => QuestionReportCapability.Unsupported(platformCode, "test", null);
        public Task<AdapterResult<RemoteQuestionReportResult>> ReportQuestionAsync(AdapterContext context, string questionId, string kind, RemoteQuestionReport report, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class RecordingFinancePort : IHepsiburadaFinancePort
    {
        public List<(DateTimeOffset Start, DateTimeOffset End)> Windows { get; } = [];

        public Task<AdapterResult<RemoteFinanceRecordPage>> GetFinanceRecordsAsync(AdapterContext context, string status, bool byDueDate, DateTimeOffset start, DateTimeOffset end, int offset, CancellationToken cancellationToken)
        {
            Windows.Add((start, end));
            return Task.FromResult(AdapterResult<RemoteFinanceRecordPage>.Success(new RemoteFinanceRecordPage([], 0)));
        }
    }

    private async Task<decimal[]> OnHandAsync(params Guid[] itemIds)
    {
        await using var db = fixture.CreateContext();
        var rows = await db.InventoryItems.AsNoTracking().Where(x => itemIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.OnHand);
        return itemIds.Select(id => rows[id]).ToArray();
    }

    private async Task RunAsync(Guid tenantId, Guid connectionId, bool bootstrap, string payload, IReadOnlyList<RemoteOrder> orders)
    {
        await using var db = fixture.CreateContext();
        var processor = Processor(db);
        processor.BeginNewOrderNotices(bootstrap, payload);
        await processor.UpsertOrders(tenantId, connectionId, orders, CancellationToken.None);
        await processor.RecordNewOrderNoticesAsync(tenantId);
    }

    private MarketplaceJobProcessor Processor(AppDbContext db) =>
        new(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);

    // An invented one-line, one-package order in the package statuses Pazarama's mapper uses.
    private static RemoteOrder Remote(string number, string sku, DateTimeOffset orderedAt, string status, (decimal Allocated, decimal Cancelled, decimal Shipped, decimal Delivered, decimal Returned) allocation, decimal cancelled = 0m, DateTimeOffset? modifiedAt = null)
    {
        var modified = modifiedAt ?? orderedAt;
        return new RemoteOrder(number, number, orderedAt, modified, "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
            [new RemoteOrderLine($"{number}-1", sku, null, "Deneme Ürünü", 1m, 100m, 20m, status, CancelledQuantity: cancelled)],
            [new RemotePackage($"pkg-{number}", null, status, modified, null, null, [new RemotePackageAllocation($"{number}-1", allocation.Allocated, allocation.Cancelled, allocation.Shipped, allocation.Delivered, allocation.Returned)], 100m, 0m, 100m)],
            "{}");
    }

    private async Task<Guid> AddStockedVariantAsync(Guid tenantId, string sku, decimal onHand)
    {
        var now = fixture.Now;
        await using var db = fixture.CreateContext();
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = sku, Description = "", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = product.Id, Sku = sku, SkuNormalized = CatalogKeyNormalizer.Key(sku), OptionSignature = sku, CreatedAt = now, UpdatedAt = now };
        var item = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = onHand, Available = onHand };
        db.Products.Add(product);
        db.ProductVariants.Add(variant);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        return item.Id;
    }

    private async Task SetStatusAsync(Guid connectionId, string status)
    {
        await using var db = fixture.CreateContext();
        var connection = await db.PlatformConnections.SingleAsync(x => x.Id == connectionId);
        if (status == "DISABLED") connection.DisabledAt = fixture.Now;
        connection.Status = status;
        connection.Version++;
        await db.SaveChangesAsync();
    }

    // A store in normal running: an older order, and an order read that has completed (ORDERS_HOT with LastSuccessAt).
    private async Task CaughtUpStoreAsync(Guid tenantId, Guid connectionId)
    {
        var then = fixture.Now.AddDays(-30);
        await using var db = fixture.CreateContext();
        db.Orders.Add(new Order { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ExternalOrderId = $"old-{Guid.NewGuid():N}", OrderNumber = "OLD-0001", Currency = "TRY", OrderedAt = then, LastRemoteModifiedAt = then, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = then, UpdatedAt = then, Version = 1 });
        db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = NewOrderNoticePolicy.CaughtUpCursor, LastAttemptAt = then, LastSliceAt = then, LastSuccessAt = then });
        await db.SaveChangesAsync();
    }

    private async Task<(Tenant Tenant, PlatformConnection Connection)> SeedAsync(string platformCode)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"psv-{Guid.NewGuid():N}", DisplayName = "passive-reactivation", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platformCode, Environment = "PRODUCTION", DisplayName = platformCode, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync();
        return (tenant, connection);
    }
}
