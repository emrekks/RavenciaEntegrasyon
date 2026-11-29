using System.Text.RegularExpressions;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 29 Nov 2026: "fatura kesilirken ya da platforma iletilirken sorun olursa geri bildirim alıyor muyum, durumu rahat
// görebiliyor muyum?" An invoice that goes wrong in the background reaches the bell once per state, closes when stored data
// proves it settled, and the Faturalar page counts and lists the problem rows with the row status's own rule.
// Invented order numbers only; nothing is sent to a provider or a marketplace.
public sealed class InvoiceProblemNoticeTests
{
    // The server's reasons are the web table's words (invoice-failure-reasons.ts is the one table): any entry the server
    // carries must read exactly as the web's.
    [Fact]
    public void ServerReasonsMatchTheWebTable()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "MarketplaceHub.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var source = File.ReadAllText(Path.Combine(root!.FullName, "src", "MarketplaceHub.Web", "src", "features", "invoicing", "invoice-failure-reasons.ts"));
        var reasonTable = source[..source.IndexOf("export function invoiceFailureGuidance", StringComparison.Ordinal)];
        var web = Regex.Matches(reasonTable, @"^\s*([A-Z0-9_]+):\s*'((?:[^'\\]|\\.)*)'", RegexOptions.Multiline)
            .ToDictionary(match => match.Groups[1].Value, match => match.Groups[2].Value, StringComparer.Ordinal);
        Assert.True(web.Count > 40);
        foreach (var (code, text) in InvoiceProblemNoticePolicy.Reasons)
        {
            Assert.True(web.TryGetValue(code, out var webText), $"{code} is not in the web reasons table.");
            Assert.Equal(webText, text);
        }
        Assert.Equal("Fatura işlemi tamamlanamadı (NEW_CODE).", InvoiceProblemNoticePolicy.Reason("NEW_CODE"));
        Assert.Contains("Fatura işlemi tamamlanamadı (${code})", source, StringComparison.Ordinal);
    }

    [Fact]
    public void TheStateOfAnInvoiceRowIsReadFromItsStoredFieldsOnly()
    {
        static InvoiceProblemNoticePolicy.State? Classify(InvoiceStatus status, string? code = null, string? reference = "remote", int attempts = 0, DateTimeOffset? nextAt = null, bool stopped = false) =>
            InvoiceProblemNoticePolicy.Classify(status, code, reference, attempts, nextAt, stopped);

        Assert.Equal(InvoiceProblemNoticePolicy.State.DeliveryFailed, Classify(InvoiceStatus.MarketplaceFailed, "REMOTE_INVOICE_REJECTED"));
        Assert.Equal(InvoiceProblemNoticePolicy.State.DeliveryFailed, Classify(InvoiceStatus.ManualReview, "PLATFORM_INVOICE_ALREADY_PRESENT"));
        Assert.Equal(InvoiceProblemNoticePolicy.State.RetriesStopped, Classify(InvoiceStatus.ManualReview, "INVOICE_DELIVERY_RECOVERY_EXHAUSTED"));
        Assert.Equal(InvoiceProblemNoticePolicy.State.RetriesStopped, Classify(InvoiceStatus.Accepted, "INVOICE_DOCUMENT_MISSING_NOT_DELIVERED", attempts: 5));
        // Attempts left, or the next one planned: still being tried, nothing to announce.
        Assert.Null(Classify(InvoiceStatus.Accepted, "INVOICE_DOCUMENT_MISSING_NOT_DELIVERED", attempts: 2, nextAt: DateTimeOffset.UnixEpoch));
        Assert.Null(Classify(InvoiceStatus.MarketplacePending));
        // A server-wide switch that is off is a setting, not a problem of the invoice.
        Assert.Null(Classify(InvoiceStatus.Accepted, "INVOICE_AUTO_DELIVERY_WRITES_OFF"));
        Assert.Equal(InvoiceProblemNoticePolicy.State.DeliveryFailed, Classify(InvoiceStatus.Accepted, "INVOICE_AUTO_DELIVERY_CONNECTION_WRITES_OFF"));
        // A lost answer is still being read; only the read that found nothing leaves it unresolved.
        Assert.Null(Classify(InvoiceStatus.UnknownResult, "EFATURAM_SUBMIT_ANSWER_UNREADABLE", null));
        Assert.Equal(InvoiceProblemNoticePolicy.State.ResultUnknown, Classify(InvoiceStatus.UnknownResult, "EFATURAM_INVOICE_NOT_FOUND_BY_UUID", null));
        Assert.Equal(InvoiceProblemNoticePolicy.State.AdjustmentRequired, Classify(InvoiceStatus.AdjustmentRequired));
        Assert.Equal(InvoiceProblemNoticePolicy.State.CreationRefused, Classify(InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", null));
        Assert.Equal(InvoiceProblemNoticePolicy.State.CreationRefused, Classify(InvoiceStatus.Submitting, "EFATURAM_OPERATION_FORBIDDEN", null, stopped: true));
        // Retried by the job itself, and the owner's own "no invoice at the provider" review.
        Assert.Null(Classify(InvoiceStatus.Submitting, "EFATURAM_SIGNIN_UNAVAILABLE", null, stopped: true));
        Assert.Null(Classify(InvoiceStatus.ManualReview, InvoiceProblemNoticePolicy.OperatorConfirmedNoRemoteInvoiceCode, null));
        Assert.Null(Classify(InvoiceStatus.Completed));
    }

    [Fact]
    public void NoticeTextsNameTheOrderTheMarketplaceAndWhatToDoAndNeverTheBareCode()
    {
        var delivery = InvoiceProblemNoticePolicy.Message(InvoiceProblemNoticePolicy.State.DeliveryFailed, "Hepsiburada", "TEST-1001", "HEPSIBURADA_REMOTE_ERROR");
        Assert.Equal("Hepsiburada siparişi TEST-1001: fatura kesildi ama pazaryerine iletilemedi. Neden: Hepsiburada fatura iletimini kabul etmedi. Faturalar sayfasında inceleyin; gerekirse Tekrar Gönder ile yeniden iletebilirsiniz. Yeni fatura kesilmez.", delivery);
        foreach (var state in Enum.GetValues<InvoiceProblemNoticePolicy.State>())
        {
            var text = InvoiceProblemNoticePolicy.Message(state, "Trendyol", "TEST-1002", "EFATURAM_REQUEST_REJECTED");
            Assert.DoesNotContain(" · ", text);
            Assert.DoesNotContain("EFATURAM_REQUEST_REJECTED", text);
            Assert.StartsWith("Trendyol siparişi TEST-1002: ", text);
        }
        Assert.Equal("/invoices?tab=ALL&q=TEST%201003", InvoiceProblemNoticePolicy.Href("TEST 1003"));
        Assert.True(PanelNotificationPolicy.IsServerKey("invoice-problem:abc:delivery-failed:1"));
    }
}

[Collection("postgres-integration")]
public sealed class InvoiceProblemNoticePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task ARefusedDeliveryIsAnnouncedOnceAndClosedWhenDelivered()
    {
        var seed = await SeedAsync("IPN-D", InvoiceStatus.Accepted);
        try
        {
            await UpdateAsync(seed.InvoiceId, invoice => { invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; });
            var row = Assert.Single(await NoticesAsync(seed.TenantId));
            Assert.Equal($"invoice-problem:{seed.InvoiceId:N}:delivery-failed:1", row.ClientKey);
            Assert.Null(row.UserId);
            Assert.Equal(("ERROR", "INVOICE", "Fatura İletilemedi", "Faturaya Git"), (row.Severity, row.Category, row.Title, row.ActionLabel));
            Assert.Equal($"/invoices?tab=ALL&q={seed.OrderNumber}", row.Href);
            Assert.Equal(("TRENDYOL", "Mağaza IPN-D"), (row.PlatformCode, row.StoreName));
            Assert.StartsWith($"Trendyol siparişi {seed.OrderNumber}: fatura kesildi ama pazaryerine iletilemedi. Neden: Pazaryeri faturayı reddetti.", row.Message);

            // Still refused, with another reason: the open notice stands, no second one.
            await UpdateAsync(seed.InvoiceId, invoice => invoice.LastErrorCode = "HEPSIBURADA_REMOTE_ERROR");
            Assert.Single(await NoticesAsync(seed.TenantId));

            // Being sent again proves nothing: the notice stays as it was.
            await UpdateAsync(seed.InvoiceId, invoice => { invoice.Status = InvoiceStatus.MarketplacePending; invoice.LastErrorCode = null; });
            Assert.Equal("ERROR", Assert.Single(await NoticesAsync(seed.TenantId)).Severity);

            // Delivered: the notice no longer claims a problem.
            await UpdateAsync(seed.InvoiceId, invoice => invoice.Status = InvoiceStatus.Completed);
            var closed = Assert.Single(await NoticesAsync(seed.TenantId));
            Assert.Equal(("SUCCESS", "Fatura Sorunu Çözüldü"), (closed.Severity, closed.Title));
            Assert.Equal($"Trendyol siparişi {seed.OrderNumber}: Fatura pazaryerine iletildi. Önceki bildirim (Fatura İletilemedi) artık geçerli değil.", closed.Message);

            // A new refusal after it was settled is a new notice.
            await UpdateAsync(seed.InvoiceId, invoice => { invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; });
            Assert.Equal([$"invoice-problem:{seed.InvoiceId:N}:delivery-failed:1", $"invoice-problem:{seed.InvoiceId:N}:delivery-failed:2"],
                (await NoticesAsync(seed.TenantId)).Select(x => x.ClientKey).Order(StringComparer.Ordinal));

            // The bell's list carries it.
            await using var db = fixture.CreateContext();
            var listed = await new PanelNotificationService(db, TimeProvider.System).NewOrdersAsync(seed.TenantId, Guid.CreateVersion7(), CancellationToken.None);
            Assert.Equal(2, listed.Count(x => x.ClientKey.StartsWith("invoice-problem:", StringComparison.Ordinal)));
        }
        finally { await DeleteAsync(seed.TenantId); }
    }

    // No backfill: an invoice already in trouble before this shipped is not announced by a save that does not move it.
    [PostgreSqlFact]
    public async Task AnInvoiceAlreadyInTroubleIsNotAnnouncedByASaveThatDoesNotMoveIt()
    {
        var seed = await SeedAsync("IPN-O", InvoiceStatus.MarketplaceFailed, "REMOTE_INVOICE_REJECTED");
        try
        {
            await UpdateAsync(seed.InvoiceId, invoice => invoice.InvoiceNumber = "GIB2026000000099");
            await UpdateAsync(seed.InvoiceId, invoice => invoice.LastErrorCode = "HEPSIBURADA_REMOTE_ERROR");
            Assert.Empty(await NoticesAsync(seed.TenantId));
        }
        finally { await DeleteAsync(seed.TenantId); }
    }

    // A save inside a transaction announces only once the transaction commits; a rolled back one announces nothing.
    [PostgreSqlFact]
    public async Task OnlyACommittedSaveIsAnnounced()
    {
        var seed = await SeedAsync("IPN-T", InvoiceStatus.Accepted);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                var invoice = await db.Invoices.SingleAsync(x => x.Id == seed.InvoiceId);
                invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; invoice.Version++;
                await db.SaveChangesAsync();
                await transaction.RollbackAsync();
            }
            Assert.Empty(await NoticesAsync(seed.TenantId));

            await using (var db = fixture.CreateContext())
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                var invoice = await db.Invoices.SingleAsync(x => x.Id == seed.InvoiceId);
                invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; invoice.Version++;
                await db.SaveChangesAsync();
                Assert.Empty(await NoticesAsync(seed.TenantId));
                await transaction.CommitAsync();
            }
            Assert.Single(await NoticesAsync(seed.TenantId));
        }
        finally { await DeleteAsync(seed.TenantId); }
    }

    // A refusal the person waits for on screen (an API request, the dialog's inline run) is shown there; outside it the
    // bell tells. Results and corrections are announced in both.
    [PostgreSqlFact]
    public async Task ACreationRefusalIsAnnouncedOnlyOutsideTheScreenThatWaitsForIt()
    {
        var watched = await SeedAsync("IPN-W", InvoiceStatus.Submitting, reference: null);
        var background = await SeedAsync("IPN-B", InvoiceStatus.Submitting, reference: null);
        try
        {
            using (InvoiceProblemNoticeScope.UserWatching())
                await UpdateAsync(watched.InvoiceId, invoice => { invoice.Status = InvoiceStatus.Rejected; invoice.LastErrorCode = "EFATURAM_REQUEST_REJECTED"; });
            Assert.Empty(await NoticesAsync(watched.TenantId));

            await UpdateAsync(background.InvoiceId, invoice => { invoice.Status = InvoiceStatus.Rejected; invoice.LastErrorCode = "EFATURAM_REQUEST_REJECTED"; });
            var row = Assert.Single(await NoticesAsync(background.TenantId));
            Assert.Equal(("ERROR", "Fatura Oluşturulamadı"), (row.Severity, row.Title));
            Assert.Contains("fatura oluşturulamadı, hiçbir fatura kesilmedi. Neden: E-Faturam isteği reddetti.", row.Message, StringComparison.Ordinal);
        }
        finally { await DeleteAsync(watched.TenantId); await DeleteAsync(background.TenantId); }
    }

    // The save that plans the last automatic attempt is not its outcome; the save that stores that attempt's failure is.
    [PostgreSqlFact]
    public async Task TheAttemptsStoppedNoticeComesWithTheLastAttemptsFailureNotItsPlanning()
    {
        var seed = await SeedAsync("IPN-R", InvoiceStatus.Accepted, "INVOICE_DOCUMENT_MISSING_NOT_DELIVERED", attempts: 4);
        try
        {
            await UpdateAsync(seed.InvoiceId, invoice => InvoiceDeliveryRetryReader.RecordAutomaticAttempt(invoice, DateTimeOffset.UtcNow), bumpVersion: false);
            Assert.Empty(await NoticesAsync(seed.TenantId));

            await UpdateAsync(seed.InvoiceId, invoice => invoice.LastErrorCode = "DOCUMENT_PDF_SIGNATURE_INVALID");
            var row = Assert.Single(await NoticesAsync(seed.TenantId));
            Assert.Equal(($"invoice-problem:{seed.InvoiceId:N}:retries-stopped:1", "Fatura İletim Denemeleri Durdu", "ERROR"), (row.ClientKey, row.Title, row.Severity));
            Assert.Contains("otomatik iletim denemeleri durdu. Son neden: Belge alınamadı: E-Faturam yanıtı geçerli bir PDF değil.", row.Message, StringComparison.Ordinal);
        }
        finally { await DeleteAsync(seed.TenantId); }
    }

    [PostgreSqlFact]
    public async Task AnUnresolvedResultAndACorrectionAreWarnings()
    {
        var unknown = await SeedAsync("IPN-U", InvoiceStatus.UnknownResult, "EFATURAM_SUBMIT_ANSWER_UNREADABLE", reference: null);
        var adjustment = await SeedAsync("IPN-A", InvoiceStatus.Completed);
        try
        {
            await UpdateAsync(unknown.InvoiceId, invoice => invoice.LastErrorCode = "EFATURAM_INVOICE_NOT_FOUND_BY_UUID");
            var row = Assert.Single(await NoticesAsync(unknown.TenantId));
            Assert.Equal(("WARNING", "Fatura Sonucu Belirsiz"), (row.Severity, row.Title));
            // The owner's resend after a portal check settles the result: the notice closes.
            await UpdateAsync(unknown.InvoiceId, invoice => { invoice.Status = InvoiceStatus.ManualReview; invoice.LastErrorCode = InvoiceProblemNoticePolicy.OperatorConfirmedNoRemoteInvoiceCode; });
            Assert.Equal("SUCCESS", Assert.Single(await NoticesAsync(unknown.TenantId)).Severity);

            await UpdateAsync(adjustment.InvoiceId, invoice => { invoice.Status = InvoiceStatus.AdjustmentRequired; invoice.LastErrorCode = "INVOICE_ADJUSTMENT_REQUIRED"; });
            var correction = Assert.Single(await NoticesAsync(adjustment.TenantId));
            Assert.Equal(("WARNING", "Fatura Düzeltme Gerekli"), (correction.Severity, correction.Title));
        }
        finally { await DeleteAsync(unknown.TenantId); await DeleteAsync(adjustment.TenantId); }
    }

    // The Sorunlu Faturalar card's count is the number of rows the PROBLEM tab lists, across the uninvoiced and invoiced
    // lists, under the same filters, and hidden packages are in neither.
    [PostgreSqlFact]
    public async Task TheProblemCardCountsExactlyTheRowsTheProblemTabLists()
    {
        var seed = await SeedAsync("IPN-C", InvoiceStatus.MarketplaceFailed, "REMOTE_INVOICE_REJECTED");
        try
        {
            await AddOrderAsync(seed, "IPN-C-2", InvoiceStatus.AdjustmentRequired, "INVOICE_ADJUSTMENT_REQUIRED", "remote-c2");
            await AddOrderAsync(seed, "IPN-C-3", InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", null);
            await AddOrderAsync(seed, "IPN-C-4", InvoiceStatus.UnknownResult, "EFATURAM_INVOICE_NOT_FOUND_BY_UUID", null);
            await AddOrderAsync(seed, "IPN-C-5", InvoiceStatus.Completed, null, "remote-c5");
            await AddOrderAsync(seed, "IPN-C-6", null, null, null);
            var hidden = await AddOrderAsync(seed, "IPN-C-7", InvoiceStatus.MarketplaceFailed, "REMOTE_INVOICE_REJECTED", "remote-c7");
            await using (var db = fixture.CreateContext())
            {
                db.TenantSettings.Add(new TenantSetting { TenantId = seed.TenantId, Key = "invoice-workspace-hidden-packages", ValueJson = $"[\"{hidden}\"]", UpdatedAt = DateTimeOffset.UtcNow, Version = 1 });
                await db.SaveChangesAsync();
            }

            await using var read = fixture.CreateContext();
            var billing = Billing(read);
            async Task<InvoiceWorkspacePageView> Page(string tab, string? search = null) =>
                await billing.WorkspacePageAsync(seed.TenantId, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 50, Tab: tab, Search: search), CancellationToken.None);

            var all = await Page("ALL");
            var problems = await Page("PROBLEM");
            Assert.Equal(4, all.ProblemCount);
            Assert.Equal(all.ProblemCount, problems.TotalCount);
            Assert.Equal(all.ProblemCount, problems.Items.Count);
            Assert.Equal(problems.ProblemCount, problems.Items.Count);
            Assert.Equal(["FATURA_BELIRSIZ", "FATURA_DUZELTME_GEREKLI", "FATURA_PLATFORMA_AKTARILMADI", "FATURA_REDDEDILDI"], problems.Items.Select(x => x.InvoiceStatus).Order(StringComparer.Ordinal));
            // The problems sit in both lists: the correction among the invoiced, the rest among the uninvoiced.
            Assert.Contains((await Page("INVOICED")).Items, x => x.InvoiceStatus == "FATURA_DUZELTME_GEREKLI");
            Assert.Contains((await Page("UNINVOICED")).Items, x => x.InvoiceStatus == "FATURA_PLATFORMA_AKTARILMADI");
            // A notice's link (its order number) finds its row; the count follows the list's filters.
            var one = await Page("PROBLEM", "IPN-C-3");
            Assert.Equal(1, one.ProblemCount);
            Assert.Equal("IPN-C-3", Assert.Single(one.Items).OrderNumber);
        }
        finally
        {
            await using (var db = fixture.CreateContext()) await db.TenantSettings.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
            await DeleteAsync(seed.TenantId);
        }
    }

    private sealed record Seed(Guid TenantId, Guid MarketplaceId, Guid ProviderId, Guid ProfileId, Guid PolicyId, Guid InvoiceId, string OrderNumber);

    private InvoicingBillingService Billing(AppDbContext db)
    {
        var dataProtection = new EphemeralDataProtectionProvider();
        return new InvoicingBillingService(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, null!);
    }

    private async Task<Seed> SeedAsync(string code, InvoiceStatus status, string? errorCode = null, string? reference = "remote", int attempts = 0)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..30], DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var marketplace = Connection(tenant.Id, "TRENDYOL", $"Mağaza {code}");
        var provider = Connection(tenant.Id, "TRENDYOL_EFATURAM", "E-Faturam");
        var profile = new LegalEntityProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "profile", ProtectedTaxId = "protected", MaskedTaxId = "E-Faturam", AddressSnapshotJson = "{}", ContactSnapshotJson = "{}", Status = "ACTIVE", CreatedAt = now, UpdatedAt = now };
        var policy = new InvoicePolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProviderConnectionId = provider.Id, TriggerState = "MANUAL_CONFIRMED", PackageScope = "SHIPMENT_PACKAGE", DueRule = "IMMEDIATE", RoundingRule = "LINE_HALF_AWAY_FROM_ZERO", AdjustmentRule = "REJECT_OVER_ONE_KURUS", CreatedAt = now, UpdatedAt = now };
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            db.PlatformConnections.AddRange(marketplace, provider);
            db.LegalEntityProfiles.Add(profile);
            db.InvoicePolicies.Add(policy);
            await db.SaveChangesAsync();
        }
        var seed = new Seed(tenant.Id, marketplace.Id, provider.Id, profile.Id, policy.Id, Guid.Empty, code);
        var invoiceId = await AddOrderAsync(seed, code, status, errorCode, reference is null ? null : $"{reference}-{code}", attempts, returnInvoiceId: true);
        return seed with { InvoiceId = invoiceId };
    }

    // An order with a delivered package and, unless status is null, its sale invoice; returns the package id (or the
    // invoice id). Inserted rows are never announced: only a save that moves a stored invoice is.
    private async Task<Guid> AddOrderAsync(Seed seed, string orderNumber, InvoiceStatus? status, string? errorCode, string? reference, int attempts = 0, bool returnInvoiceId = false)
    {
        var now = DateTimeOffset.UtcNow;
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.MarketplaceId, ExternalOrderId = $"{orderNumber}-ext", OrderNumber = orderNumber, Currency = "TRY", GrossAmount = 120m, NetAmount = 120m, OrderedAt = now.AddDays(-3), LastRemoteModifiedAt = now.AddDays(-3), CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var package = new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.MarketplaceId, OrderId = order.Id, ExternalPackageId = $"{orderNumber}-pkg", GrossAmount = 120m, NetAmount = 120m, CargoProviderExternalId = "YKMP", Status = ShipmentPackageStatus.Delivered, RawStatus = "Delivered", StatusOccurredAt = now.AddDays(-1), MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var invoiceId = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        db.Orders.Add(order);
        db.ShipmentPackages.Add(package);
        if (status is { } invoiceStatus)
            db.Invoices.Add(new Invoice
            {
                Id = invoiceId,
                TenantId = seed.TenantId,
                OrderId = order.Id,
                PackageId = package.Id,
                OrderFiscalGuarded = true,
                ProviderConnectionId = seed.ProviderId,
                LegalEntityProfileId = seed.ProfileId,
                InvoicePolicyId = seed.PolicyId,
                InvoiceType = "EARSIVFATURA",
                SequencePurpose = "SALE",
                Status = invoiceStatus,
                Currency = "TRY",
                TaxExclusiveTotal = 100m,
                TaxTotal = 20m,
                PayableTotal = 120m,
                Note = InvoiceAmounts.TurkishInvoiceNote(120m),
                IdempotencyKey = $"ipn:{Guid.NewGuid():N}",
                ExternalReference = reference,
                InvoiceNumber = reference is null ? null : $"GIB2026{Random.Shared.Next(100000000, 999999999)}",
                LastErrorCode = errorCode,
                DeliveryRetryAttempts = attempts,
                IssuedAt = now.AddDays(-1),
                CreatedAt = now.AddDays(-1),
                UpdatedAt = now.AddDays(-1),
                Version = 1
            });
        await db.SaveChangesAsync();
        return returnInvoiceId ? invoiceId : package.Id;
    }

    private static PlatformConnection Connection(Guid tenantId, string platformCode, string displayName) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = displayName,
        ExternalStoreId = $"{platformCode}-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = platformCode == "TRENDYOL_EFATURAM" ? "1.0.0" : "V1",
        SettingsJson = "{}"
    };

    // A save of a stored invoice, as the jobs make them (a new version, the time it changed).
    private async Task UpdateAsync(Guid invoiceId, Action<Invoice> change, bool bumpVersion = true)
    {
        await using var db = fixture.CreateContext();
        var invoice = await db.Invoices.SingleAsync(x => x.Id == invoiceId);
        change(invoice);
        if (bumpVersion) { invoice.Version++; invoice.UpdatedAt = DateTimeOffset.UtcNow; }
        await db.SaveChangesAsync();
    }

    private async Task<List<PanelNotification>> NoticesAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId && x.ClientKey.StartsWith("invoice-problem:")).OrderBy(x => x.ClientKey).ToListAsync();
    }

    private async Task DeleteAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.PanelNotifications.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AuditLogs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Invoices.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoicePolicies.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.LegalEntityProfiles.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
    }
}
