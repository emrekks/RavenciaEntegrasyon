using System.Data.Common;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner decision (6 Nov 2026): a Hepsiburada claim closed as an exchange sends the order's already delivered invoice link
// to Hepsiburada again (same document, no new invoice, no cancellation). The rules that need no database.
public sealed class ExchangeInvoiceResendPolicyTests
{
    [Theory]
    [InlineData(ReturnClaimStatus.Approved, "Accepted", "CHANGE", null, true)]
    [InlineData(ReturnClaimStatus.Completed, "Accepted", "CHANGE", null, true)]
    // The claim does not say; the panel's own approval Hepsiburada confirmed was sent as Change.
    [InlineData(ReturnClaimStatus.Approved, "Accepted", null, "Change", true)]
    // An exchange request closed with a refund is a return, never a re-send.
    [InlineData(ReturnClaimStatus.Completed, "Refunded", "CHANGE", null, false)]
    [InlineData(ReturnClaimStatus.Approved, "Accepted", "REFUND", null, false)]
    [InlineData(ReturnClaimStatus.Approved, "Accepted", null, "Refund", false)]
    // Open claims and unknown outcomes send nothing.
    [InlineData(ReturnClaimStatus.ActionRequired, "AwaitingAction", "CHANGE", null, false)]
    [InlineData(ReturnClaimStatus.Requested, "NewRequest", null, null, false)]
    [InlineData(ReturnClaimStatus.Approved, "Accepted", null, null, false)]
    [InlineData(ReturnClaimStatus.Unknown, "Whatever", "CHANGE", null, false)]
    public void OnlyAKnownExchangeOutcomeCounts(ReturnClaimStatus status, string raw, string? resolvedWith, string? panelApprovedWith, bool expected) =>
        Assert.Equal(expected, ExchangeInvoiceResendPolicy.ClosedAsExchange(status, raw, resolvedWith, panelApprovedWith));

    [Fact]
    public void TheTargetIsTheDeliveredPackageOnlyWhenItIsCertain()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        Assert.Equal(a, ExchangeInvoiceResendPolicy.TargetPackage([a], []));
        Assert.Equal(a, ExchangeInvoiceResendPolicy.TargetPackage([a, b], [a]));
        Assert.Null(ExchangeInvoiceResendPolicy.TargetPackage([a, b], []));
        Assert.Null(ExchangeInvoiceResendPolicy.TargetPackage([a], [b]));
        Assert.Null(ExchangeInvoiceResendPolicy.TargetPackage([], []));
    }

    [Fact]
    public void AHepsiburadaClaimCarriesHowItWasClosed()
    {
        const string claim = """
        {
          "claimNumber": "356189794", "type": "Return", "quantity": 1, "status": "Accepted", "finalizedWith": "Change",
          "orderNumber": "2152988946", "claimDate": "2021-10-14T11:03:17.676Z", "orderDate": "2021-10-14T11:00:20Z",
          "line": { "lineItemId": "61680dc6", "productName": "Gömlek", "merchantSku": "KIVIRCIK20", "price": { "currency": "TRY", "amount": 56.0 } }
        }
        """;
        using var change = JsonDocument.Parse(claim);
        Assert.Equal(ReturnCustomerRequestPolicy.Change, HepsiburadaJsonMapper.ReturnClaim(change.RootElement).ResolvedWith);
        using var refund = JsonDocument.Parse(claim.Replace("\"Change\"", "\"Refund\"", StringComparison.Ordinal));
        Assert.Equal(ReturnCustomerRequestPolicy.Refund, HepsiburadaJsonMapper.ReturnClaim(refund.RootElement).ResolvedWith);
        using var missing = JsonDocument.Parse(claim.Replace("\"finalizedWith\": \"Change\",", "", StringComparison.Ordinal));
        Assert.Null(HepsiburadaJsonMapper.ReturnClaim(missing.RootElement).ResolvedWith);
    }
}

// The queue and the re-send on a real database, with a fake marketplace (no Hepsiburada call).
[Collection("postgres-integration")]
public sealed class HepsiburadaExchangeInvoiceResendPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string DocumentUrl = "https://documents.example.test/exchange/invoice.pdf";
    private static readonly DateTimeOffset IssuedAt = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);

    [PostgreSqlFact]
    public async Task AnApprovedExchangeOfAnInvoicedOrderSendsTheSameLinkOnceToTheSamePackage()
    {
        var seed = NewSeed("exch-ok", ReturnClaimStatus.Approved, "Accepted", ReturnCustomerRequestPolicy.Change);
        await SeedAsync(seed);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var claim = await db.ReturnClaims.SingleAsync(x => x.Id == seed.Claim.Id);
                Assert.True(await HepsiburadaExchangeInvoiceResend.QueueAsync(db, seed.Tenant.Id, claim, true, true, fixture.Now, CancellationToken.None));
                await db.SaveChangesAsync();
            }
            // The next claim sync queues nothing more.
            await using (var db = fixture.CreateContext())
            {
                var claim = await db.ReturnClaims.SingleAsync(x => x.Id == seed.Claim.Id);
                Assert.False(await HepsiburadaExchangeInvoiceResend.QueueAsync(db, seed.Tenant.Id, claim, true, true, fixture.Now, CancellationToken.None));
            }

            IntegrationJob job;
            await using (var db = fixture.CreateContext())
                job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id);
            Assert.Equal(InvoicingJobTypes.MarketplaceDelivery, job.JobType);
            Assert.Equal(ExchangeInvoiceResendPolicy.JobKey(seed.Claim.Id), job.JobDedupKey);
            Assert.Equal(seed.Marketplace.Id, job.ConnectionId);

            var marketplace = new FakeMarketplace();
            JobExecutionResult result;
            await using (var db = fixture.CreateContext())
                result = await NewProcessor(db, marketplace, writes: true).ProcessAsync(seed.Tenant.Id, job.ConnectionId, job.JobType, job.PayloadJson, "exch-ok", CancellationToken.None);

            Assert.Equal(JobCompletionKind.Succeeded, result.Kind);
            Assert.Equal(ExchangeInvoiceResendPolicy.ResentCode, result.ErrorCode);
            var (context, command) = Assert.Single(marketplace.Deliveries);
            Assert.True(context.IsExchangeInvoiceResend);
            Assert.True(context.IsAutomaticInvoiceMarketplaceDelivery);
            Assert.Equal(seed.Package.ExternalPackageId, command.ExternalPackageId);
            using (var payload = JsonDocument.Parse(command.PayloadJson))
            {
                Assert.Equal(DocumentUrl, payload.RootElement.GetProperty("invoiceLink").GetString());
                Assert.Equal(seed.Invoice.InvoiceNumber, payload.RootElement.GetProperty("invoiceNumber").GetString());
                Assert.Equal(seed.Order.OrderNumber, payload.RootElement.GetProperty("orderNumber").GetString());
            }

            await using var verification = fixture.CreateContext();
            // The invoice and its delivery record stay as they were: no new invoice, no cancellation.
            var invoice = await verification.Invoices.AsNoTracking().SingleAsync(x => x.Id == seed.Invoice.Id);
            Assert.Equal(InvoiceStatus.Completed, invoice.Status);
            Assert.Equal(1, await verification.Invoices.CountAsync(x => x.TenantId == seed.Tenant.Id));
            Assert.Equal("CONFIRMED", (await verification.MarketplaceDeliveryStates.AsNoTracking().SingleAsync(x => x.InvoiceId == seed.Invoice.Id)).Status);
            var note = await verification.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id);
            Assert.Equal(ExchangeInvoiceResendPolicy.ResentCode, note.Code);
            Assert.Contains("Değişim onaylandı; mevcut fatura Hepsiburada'ya yeniden gönderildi", note.Summary);
            Assert.Contains(seed.Order.OrderNumber, note.Summary);
            Assert.Contains(seed.Invoice.InvoiceNumber!, note.Summary);
            Assert.Contains(seed.Package.ExternalPackageId, note.Summary);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // MarketplaceInvoiceLinkPolicy (17 Nov 2026): the SAME link is the one the package's delivery carried, whichever kind it
    // was and whatever the setting chooses today: the link the delivery recorded, else (a delivery recorded before) the
    // invoice's latest document link, here the panel link made for it.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheExchangeResendSendsTheLinkTheDeliveryCarriedNotTheOneTheSettingWouldChoose(bool recordedOnTheDelivery)
    {
        var seed = NewSeed(recordedOnTheDelivery ? "exch-own" : "exch-old", ReturnClaimStatus.Approved, "Accepted", ReturnCustomerRequestPolicy.Change);
        const string panelLink = "https://hub.example.test/api/v1/public/invoice-documents/earlier-token/content";
        await SeedAsync(seed, extra: db =>
        {
            if (recordedOnTheDelivery)
                db.ChangeTracker.Entries<MarketplaceDeliveryState>().Single().Entity.InvoiceLink = panelLink;
            else
                db.InvoiceDocuments.Add(new InvoiceDocument { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, InvoiceId = seed.Invoice.Id, DocumentType = InvoiceDeliveredLinks.MarketplaceDeliveryDocumentType, FileAssetId = seed.Asset.Id, Sha256 = seed.Asset.Sha256, PermanentUrl = panelLink, CreatedAt = fixture.Now.AddMinutes(1) });
        });
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var claim = await db.ReturnClaims.SingleAsync(x => x.Id == seed.Claim.Id);
                Assert.True(await HepsiburadaExchangeInvoiceResend.QueueAsync(db, seed.Tenant.Id, claim, true, true, fixture.Now, CancellationToken.None));
                await db.SaveChangesAsync();
            }
            IntegrationJob job;
            await using (var db = fixture.CreateContext())
                job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id);

            var marketplace = new FakeMarketplace();
            await using (var db = fixture.CreateContext())
                Assert.Equal(JobCompletionKind.Succeeded, (await NewProcessor(db, marketplace, writes: true).ProcessAsync(seed.Tenant.Id, job.ConnectionId, job.JobType, job.PayloadJson, "exch-link", CancellationToken.None)).Kind);

            var (_, command) = Assert.Single(marketplace.Deliveries);
            using var payload = JsonDocument.Parse(command.PayloadJson);
            Assert.Equal(panelLink, payload.RootElement.GetProperty("invoiceLink").GetString());
            Assert.NotEqual(DocumentUrl, payload.RootElement.GetProperty("invoiceLink").GetString());
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlTheory]
    // An exchange request closed with a refund.
    [InlineData(ReturnClaimStatus.Completed, "Refunded", ReturnCustomerRequestPolicy.Refund)]
    // Still open.
    [InlineData(ReturnClaimStatus.ActionRequired, "AwaitingAction", null)]
    // Approved, but how it was closed is unknown.
    [InlineData(ReturnClaimStatus.Approved, "Accepted", null)]
    public async Task NoExchangeOutcomeQueuesNothing(ReturnClaimStatus status, string rawStatus, string? resolvedWith)
    {
        var seed = NewSeed($"exch-no-{status}", status, rawStatus, resolvedWith);
        await SeedAsync(seed);
        try
        {
            await using var db = fixture.CreateContext();
            var claim = await db.ReturnClaims.SingleAsync(x => x.Id == seed.Claim.Id);
            Assert.False(await HepsiburadaExchangeInvoiceResend.QueueAsync(db, seed.Tenant.Id, claim, true, true, fixture.Now, CancellationToken.None));
            Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.Tenant.Id));
            Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == seed.Tenant.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task AnExchangeWithoutAnInvoiceQueuesNothing()
    {
        var seed = NewSeed("exch-noinv", ReturnClaimStatus.Approved, "Accepted", ReturnCustomerRequestPolicy.Change);
        await SeedAsync(seed, withInvoice: false);
        try
        {
            await using var db = fixture.CreateContext();
            var claim = await db.ReturnClaims.SingleAsync(x => x.Id == seed.Claim.Id);
            Assert.False(await HepsiburadaExchangeInvoiceResend.QueueAsync(db, seed.Tenant.Id, claim, true, true, fixture.Now, CancellationToken.None));
            Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.Tenant.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Two packages hold the delivered invoice and the claim's line is not tied to either: no send, a note asks the owner.
    [PostgreSqlFact]
    public async Task AnUnknownPackageRaisesANoteAndSendsNothing()
    {
        var seed = NewSeed("exch-unknown", ReturnClaimStatus.Approved, "Accepted", ReturnCustomerRequestPolicy.Change);
        var second = NewPackage(seed, $"{seed.Package.ExternalPackageId}-2");
        await SeedAsync(seed, allocate: false, extra: db =>
        {
            db.ShipmentPackages.Add(second);
            db.MarketplaceDeliveryStates.Add(NewState(seed, second));
        });
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var claim = await db.ReturnClaims.SingleAsync(x => x.Id == seed.Claim.Id);
                Assert.True(await HepsiburadaExchangeInvoiceResend.QueueAsync(db, seed.Tenant.Id, claim, true, true, fixture.Now, CancellationToken.None));
                await db.SaveChangesAsync();
            }
            await using var verification = fixture.CreateContext();
            Assert.False(await verification.IntegrationJobs.AnyAsync(x => x.TenantId == seed.Tenant.Id));
            var note = await verification.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id);
            Assert.Equal((ExchangeInvoiceResendPolicy.PackageUnknownCode, IssueStatus.Open), (note.Code, note.Status));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Invoice delivery to the marketplace switched off: nothing is queued, the owner gets a note.
    [PostgreSqlFact]
    public async Task AClosedDeliverySwitchRaisesANoteAndSendsNothing()
    {
        var seed = NewSeed("exch-off", ReturnClaimStatus.Approved, "Accepted", ReturnCustomerRequestPolicy.Change);
        await SeedAsync(seed);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var claim = await db.ReturnClaims.SingleAsync(x => x.Id == seed.Claim.Id);
                Assert.True(await HepsiburadaExchangeInvoiceResend.QueueAsync(db, seed.Tenant.Id, claim, true, false, fixture.Now, CancellationToken.None));
                await db.SaveChangesAsync();
            }
            await using var verification = fixture.CreateContext();
            Assert.False(await verification.IntegrationJobs.AnyAsync(x => x.TenantId == seed.Tenant.Id));
            Assert.Equal(ExchangeInvoiceResendPolicy.DeliveryDisabledCode, (await verification.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id)).Code);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // A refused re-send fails the job (İşler) and leaves a note.
    [PostgreSqlFact]
    public async Task ARefusedResendLeavesANote()
    {
        var seed = NewSeed("exch-fail", ReturnClaimStatus.Approved, "Accepted", ReturnCustomerRequestPolicy.Change);
        await SeedAsync(seed);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var claim = await db.ReturnClaims.SingleAsync(x => x.Id == seed.Claim.Id);
                await HepsiburadaExchangeInvoiceResend.QueueAsync(db, seed.Tenant.Id, claim, true, true, fixture.Now, CancellationToken.None);
                await db.SaveChangesAsync();
            }
            IntegrationJob job;
            await using (var db = fixture.CreateContext())
                job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id);
            var marketplace = new FakeMarketplace { Error = new AdapterError(AdapterErrorClass.BusinessConflict, "HEPSIBURADA_CONFLICT", "refused", 409, null, null) };
            JobExecutionResult result;
            await using (var db = fixture.CreateContext())
                result = await NewProcessor(db, marketplace, writes: true).ProcessAsync(seed.Tenant.Id, job.ConnectionId, job.JobType, job.PayloadJson, "exch-fail", CancellationToken.None);
            Assert.False(result.Succeeded);
            await using var verification = fixture.CreateContext();
            var note = await verification.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id);
            Assert.Equal((ExchangeInvoiceResendPolicy.FailedCode, IssueStatus.Open), (note.Code, note.Status));
            Assert.Equal(InvoiceStatus.Completed, (await verification.Invoices.AsNoTracking().SingleAsync(x => x.Id == seed.Invoice.Id)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // 16 Dec 2026: a re-send whose answer was lost is sent again by the job's own retry, without a STARTED record in front of it. It is
    // the very same request (package, link, number, hash), so Hepsiburada gets nothing new; the invoice and its delivery stay as they
    // are, and the note ends resolved. A refusal is final (ARefusedResendLeavesANote).
    [PostgreSqlTheory]
    [InlineData("http-500")]
    [InlineData("timeout")]
    [InlineData("worker-killed")]
    public async Task AResendWithoutAnAnswerIsRetriedWithTheSameRequest(string lost)
    {
        var seed = NewSeed($"exch-{lost}", ReturnClaimStatus.Approved, "Accepted", ReturnCustomerRequestPolicy.Change);
        await SeedAsync(seed);
        try
        {
            var jobId = await QueueResendAsync(seed);
            using var killed = new CancellationTokenSource();
            var first = new FakeMarketplace
            {
                Error = lost == "http-500"
                    ? new AdapterError(AdapterErrorClass.Remote5xx, "HEPSIBURADA_REMOTE_ERROR", "Hepsiburada 500", 500, null, null)
                    : HepsiburadaHttpClient.Transport.Timeout(),
                Killed = lost == "worker-killed" ? killed : null
            };
            await RunLikeTheWorkerAsync(seed, jobId, first, killed.Token);
            await using (var db = fixture.CreateContext())
                Assert.Equal(JobStatus.RetryScheduled, (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId)).Status);

            var second = new FakeMarketplace();
            await RunLikeTheWorkerAsync(seed, jobId, second, CancellationToken.None);

            var before = Assert.Single(first.Deliveries).Command;
            Assert.Equal(before, Assert.Single(second.Deliveries).Command);
            await using var verification = fixture.CreateContext();
            Assert.Equal(JobStatus.Succeeded, (await verification.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id)).Status);
            var invoice = await verification.Invoices.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id);
            var delivery = await verification.MarketplaceDeliveryStates.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id);
            Assert.Equal((InvoiceStatus.Completed, 1L, "CONFIRMED", 1L), (invoice.Status, invoice.Version, delivery.Status, delivery.Version));
            var note = await verification.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.DedupeKey == ExchangeInvoiceResendPolicy.IssueKey(seed.Claim.Id));
            Assert.Equal((ExchangeInvoiceResendPolicy.ResentCode, IssueStatus.Resolved), (note.Code, note.Status));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // 16 Dec 2026: the invoice scan closed a re-send Hepsiburada refused (or never answered) as "Fatura pazaryerine başka bir işle iletildi
    // ve doğrulandı": the package is CONFIRMED before the re-send exists, so that says nothing about it. The stopped job and its note
    // stay until the owner acts: no scan closes it, no claim read queues another, the bell rings once, and his retry settles both.
    [PostgreSqlTheory]
    [InlineData(JobStatus.Blocked)]
    [InlineData(JobStatus.Dead)]
    public async Task AFailedResendStaysOpenUntilItIsSentAgain(JobStatus stopped)
    {
        var seed = NewSeed($"exch-open-{stopped}", ReturnClaimStatus.Approved, "Accepted", ReturnCustomerRequestPolicy.Change);
        await SeedAsync(seed);
        try
        {
            var jobId = await QueueResendAsync(seed);
            if (stopped == JobStatus.Dead)
                await using (var db = fixture.CreateContext())
                    await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.MaxAttempts, 1));
            var error = stopped == JobStatus.Dead
                ? new AdapterError(AdapterErrorClass.Remote5xx, "HEPSIBURADA_REMOTE_ERROR", "Hepsiburada 500", 500, null, null)
                : new AdapterError(AdapterErrorClass.BusinessConflict, "HEPSIBURADA_CONFLICT", "Hepsiburada isteği reddetti.", 409, null, null);
            await RunLikeTheWorkerAsync(seed, jobId, new FakeMarketplace { Error = error }, CancellationToken.None);
            var (job, note) = await StoredAsync(seed, jobId);
            Assert.Equal((stopped, error.Code), (job.Status, job.LastErrorCode));
            Assert.Equal((ExchangeInvoiceResendPolicy.FailedCode, IssueStatus.Open, 1), (note.Code, note.Status, note.OccurrenceCount));

            for (var pass = 0; pass < 2; pass++)
            {
                await ScanAsync(seed);
                await using var db = fixture.CreateContext();
                var claim = await db.ReturnClaims.SingleAsync(x => x.Id == seed.Claim.Id);
                Assert.False(await HepsiburadaExchangeInvoiceResend.QueueAsync(db, seed.Tenant.Id, claim, true, true, fixture.Now, CancellationToken.None));
                // A block rings once it stood for a day, a given-up job at once.
                await JobFailureAlerts.RaiseAsync(db, fixture.TimeProvider.GetUtcNow() + JobFailureAlertPolicy.BlockedFor + TimeSpan.FromMinutes(5 + pass), TimeSpan.FromDays(2), CancellationToken.None);
            }
            var (jobAfter, noteAfter) = await StoredAsync(seed, jobId);
            Assert.Equal((stopped, job.LastErrorCode, job.LastErrorSummary, job.Version), (jobAfter.Status, jobAfter.LastErrorCode, jobAfter.LastErrorSummary, jobAfter.Version));
            Assert.Equal((note.Code, note.Status, note.Summary, note.OccurrenceCount), (noteAfter.Code, noteAfter.Status, noteAfter.Summary, noteAfter.OccurrenceCount));
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal([jobId], await OpenJobFailures.Query(db, seed.Tenant.Id).Select(x => x.Id).ToArrayAsync());
                Assert.Equal(1, await db.PanelNotifications.CountAsync(x => x.TenantId == seed.Tenant.Id));
                Assert.True((await new JobOperationsService(db, fixture.TimeProvider).RetryAsync(seed.Tenant.Id, jobId, CancellationToken.None)).Succeeded);
            }

            await RunLikeTheWorkerAsync(seed, jobId, new FakeMarketplace(), CancellationToken.None);
            await ScanAsync(seed);
            (job, note) = await StoredAsync(seed, jobId);
            Assert.Equal((JobStatus.Succeeded, ExchangeInvoiceResendPolicy.ResentCode, IssueStatus.Resolved), (job.Status, note.Code, note.Status));
            await using (var db = fixture.CreateContext())
                Assert.Empty(await OpenJobFailures.Query(db, seed.Tenant.Id).ToListAsync());
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Owner, 25 Dec 2026: a re-send that could not be made is a counted problem of its own kind and rings the bell once, whatever is seen
    // again (the owner's failed retry, the job alerts, the 30-day pass, the bell's row cleaned up); the delivered retry closes both.
    [PostgreSqlFact]
    public async Task AFailedResendIsACountedProblemThatRingsOnceAndClosesWhenItIsSent()
    {
        var seed = NewSeed("exch-ring", ReturnClaimStatus.Approved, "Accepted", ReturnCustomerRequestPolicy.Change);
        await SeedAsync(seed);
        try
        {
            var jobId = await QueueResendAsync(seed);
            var refused = new AdapterError(AdapterErrorClass.BusinessConflict, "HEPSIBURADA_CONFLICT", "Hepsiburada isteği reddetti.", 409, null, null);
            await RunLikeTheWorkerAsync(seed, jobId, new FakeMarketplace { Error = refused }, CancellationToken.None);

            var problem = Assert.Single((await ProblemsAsync(seed)).Items);
            Assert.Equal(("INVOICE_RESEND_FAILED", seed.Marketplace.Id, seed.Order.OrderNumber), (problem.Kind, problem.ConnectionId, problem.Subject));
            Assert.Equal(1, (await ProblemsAsync(seed)).Counts.Open);
            var notice = Assert.Single(await NoticesAsync(seed));
            Assert.StartsWith($"invoice-problem:{seed.Invoice.Id:N}:exchange-resend:{seed.Claim.Id:N}:", notice.ClientKey, StringComparison.Ordinal);
            Assert.Equal((PanelNotificationSeverities.Error, "Değişim Faturası Yeniden Gönderilemedi"), (notice.Severity, notice.Title));
            Assert.True(PushKinds.Qualifies(PushKinds.Of(notice.ClientKey)!, notice.Severity, notice.ClientKey));

            for (var again = 0; again < 2; again++)
            {
                await using (var db = fixture.CreateContext())
                {
                    Assert.True((await new JobOperationsService(db, fixture.TimeProvider).RetryAsync(seed.Tenant.Id, jobId, CancellationToken.None)).Succeeded);
                    // The second time the bell's row is gone (kept for a week): the record is still the one that rang.
                    if (again == 1) await db.PanelNotifications.Where(x => x.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
                }
                await RunLikeTheWorkerAsync(seed, jobId, new FakeMarketplace { Error = refused }, CancellationToken.None);
                Assert.Equal(again == 0 ? [notice.ClientKey] : [], (await NoticesAsync(seed)).Select(x => x.ClientKey));
            }
            await using (var db = fixture.CreateContext())
            {
                db.PanelNotifications.Add(Copy(notice));
                await db.OperationalIssues.Where(x => x.TenantId == seed.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastSeenAt, fixture.Now.AddDays(-90)));
                await db.SaveChangesAsync();
                await new OperationalIssueRetentionService(db, fixture.TimeProvider).ResolveStaleAsync(TimeSpan.FromDays(30), CancellationToken.None);
            }
            Assert.Equal(1, (await ProblemsAsync(seed)).Counts.Open);

            await using (var db = fixture.CreateContext())
                Assert.True((await new JobOperationsService(db, fixture.TimeProvider).RetryAsync(seed.Tenant.Id, jobId, CancellationToken.None)).Succeeded);
            await RunLikeTheWorkerAsync(seed, jobId, new FakeMarketplace(), CancellationToken.None);
            Assert.Equal((0, 1), ((await ProblemsAsync(seed)).Counts.Open, (await ProblemsAsync(seed)).Counts.History));
            var closed = Assert.Single(await NoticesAsync(seed));
            Assert.Equal((notice.ClientKey, PanelNotificationSeverities.Success, "Fatura Sorunu Çözüldü"), (closed.ClientKey, closed.Severity, closed.Title));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // A lost answer the job retries by itself is no news for the bell (InvoiceProblemNoticePolicy); the last attempt's failure is.
    [PostgreSqlFact]
    public async Task AResendTheJobRetriesByItselfRingsOnlyWhenItsAttemptsAreUsedUp()
    {
        var seed = NewSeed("exch-last", ReturnClaimStatus.Approved, "Accepted", ReturnCustomerRequestPolicy.Change);
        await SeedAsync(seed);
        try
        {
            var jobId = await QueueResendAsync(seed);
            await using (var db = fixture.CreateContext())
                await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.MaxAttempts, 2));
            var lost = new AdapterError(AdapterErrorClass.Remote5xx, "HEPSIBURADA_REMOTE_ERROR", "Hepsiburada 500", 500, null, null);
            await RunLikeTheWorkerAsync(seed, jobId, new FakeMarketplace { Error = lost }, CancellationToken.None);
            Assert.Empty(await NoticesAsync(seed));

            await RunLikeTheWorkerAsync(seed, jobId, new FakeMarketplace { Error = lost }, CancellationToken.None);
            Assert.Equal(JobStatus.Dead, (await StoredAsync(seed, jobId)).Job.Status);
            Assert.Single(await NoticesAsync(seed));
            // The job alert of the same stop does not ring beside it.
            await using (var db = fixture.CreateContext())
                await JobFailureAlerts.RaiseAsync(db, fixture.TimeProvider.GetUtcNow().AddMinutes(5), TimeSpan.FromDays(2), CancellationToken.None);
            Assert.Single(await NoticesAsync(seed));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // The package is not known: the claim read rings once, as a warning (nothing was refused); the read that queues the re-send closes it.
    [PostgreSqlFact]
    public async Task AReadThatDoesNotKnowThePackageRingsOnceAndClosesWhenTheResendIsQueued()
    {
        var (seed, second) = await SeedUnknownPackageAsync("exch-read");
        try
        {
            for (var read = 0; read < 2; read++)
            {
                await ReadClaimAsync(seed, deliveryWrites: true);
                var warning = Assert.Single(await NoticesAsync(seed));
                Assert.Equal(PanelNotificationSeverities.Warning, warning.Severity);
                Assert.False(PushKinds.Qualifies(PushKinds.Of(warning.ClientKey)!, warning.Severity, warning.ClientKey));
                Assert.Equal(1, (await ProblemsAsync(seed)).Counts.Open);
            }
            await using (var db = fixture.CreateContext())
                await db.MarketplaceDeliveryStates.Where(x => x.PackageId == second.Id).ExecuteDeleteAsync();
            await ReadClaimAsync(seed, deliveryWrites: true);
            Assert.Equal(PanelNotificationSeverities.Info, Assert.Single(await NoticesAsync(seed)).Severity);
            Assert.Equal(0, (await ProblemsAsync(seed)).Counts.Open);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Owner, 25 Dec 2026: the delivery switch is his own setting (OpenJobFailures.SettingBlockCodes), no problem and no bell, whether the
    // claim read or the queued job meets it. A refusal that already stands stays the problem it is.
    [PostgreSqlFact]
    public async Task AClosedDeliverySwitchIsNoProblemAndDoesNotRing()
    {
        var seed = NewSeed("exch-switch", ReturnClaimStatus.Approved, "Accepted", ReturnCustomerRequestPolicy.Change);
        await SeedAsync(seed);
        try
        {
            await ReadClaimAsync(seed, deliveryWrites: false);
            await AssertUncountedAsync();
            await ReadClaimAsync(seed, deliveryWrites: true);
            Guid jobId;
            await using (var db = fixture.CreateContext())
                jobId = await db.IntegrationJobs.Where(x => x.TenantId == seed.Tenant.Id).Select(x => x.Id).SingleAsync();
            await RunLikeTheWorkerAsync(seed, jobId, new FakeMarketplace(), CancellationToken.None, writes: false);
            await AssertUncountedAsync();

            await RetryAsync(seed, jobId, new FakeMarketplace { Error = Refused });
            Assert.Equal(1, (await ProblemsAsync(seed)).Counts.Open);
            await RetryAsync(seed, jobId, new FakeMarketplace(), writes: false);
            Assert.Equal((ExchangeInvoiceResendPolicy.FailedCode, OperationalIssueKinds.InvoiceResendFailed), ((await StoredAsync(seed, jobId)).Note.Code, (await StoredAsync(seed, jobId)).Note.Kind));
            Assert.Equal(PanelNotificationSeverities.Error, Assert.Single(await NoticesAsync(seed)).Severity);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }

        async Task AssertUncountedAsync()
        {
            await using var db = fixture.CreateContext();
            Assert.Null((await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id)).Kind);
            Assert.Equal(0, (await ProblemsAsync(seed)).Counts.Open);
            Assert.Empty(await NoticesAsync(seed));
        }
    }

    // The re-send is not needed any more: the record and its notice close, never as sent.
    [PostgreSqlTheory]
    [InlineData("claim")]
    [InlineData("invoice")]
    [InlineData("order")]
    public async Task AStopThatNeedsNoResendAnyMoreClosesTheProblem(string stop)
    {
        var seed = NewSeed($"exch-gone-{stop}", ReturnClaimStatus.Approved, "Accepted", ReturnCustomerRequestPolicy.Change);
        await SeedAsync(seed);
        try
        {
            var jobId = await QueueResendAsync(seed);
            await RunLikeTheWorkerAsync(seed, jobId, new FakeMarketplace { Error = Refused }, CancellationToken.None);
            Assert.Equal(1, (await ProblemsAsync(seed)).Counts.Open);
            await using (var db = fixture.CreateContext())
            {
                if (stop == "claim") await db.ReturnClaims.Where(x => x.Id == seed.Claim.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ResolvedWith, ReturnCustomerRequestPolicy.Refund));
                if (stop == "invoice") await db.Invoices.Where(x => x.Id == seed.Invoice.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, InvoiceStatus.CancellationPending));
                if (stop == "order")
                {
                    await db.ShipmentPackages.Where(x => x.OrderId == seed.Order.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, ShipmentPackageStatus.Cancelled));
                    await db.Orders.Where(x => x.Id == seed.Order.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.DerivedStatus, "CANCELLED"));
                }
            }
            var marketplace = new FakeMarketplace();
            await RetryAsync(seed, jobId, marketplace);

            Assert.Empty(marketplace.Deliveries);
            var note = (await StoredAsync(seed, jobId)).Note;
            Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (note.Status, note.ResolutionKind));
            Assert.StartsWith("Artık gerekmiyor: ", note.Summary, StringComparison.Ordinal);
            Assert.Equal(0, (await ProblemsAsync(seed)).Counts.Open);
            var notice = Assert.Single(await NoticesAsync(seed));
            Assert.Equal((PanelNotificationSeverities.Info, "Fatura Gönderimi Artık Gerekmiyor"), (notice.Severity, notice.Title));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // The issue sync's own record of the stopped job (JOB_FAILED, JOB_PARTIAL) is an invoice job's, which Sorunlar neither lists nor counts
    // (OperationalProblems.Records): the refusal counts once.
    [PostgreSqlTheory]
    [InlineData(AdapterErrorClass.BusinessConflict, OperationalIssueKinds.JobFailed)]
    [InlineData(AdapterErrorClass.ContractViolation, OperationalIssueKinds.JobPartial)]
    public async Task AFailedResendCountsOnceAfterTheIssueSync(AdapterErrorClass error, string jobKind)
    {
        var seed = NewSeed($"exch-sync-{jobKind}", ReturnClaimStatus.Approved, "Accepted", ReturnCustomerRequestPolicy.Change);
        await SeedAsync(seed);
        try
        {
            var jobId = await QueueResendAsync(seed);
            await RunLikeTheWorkerAsync(seed, jobId, new FakeMarketplace { Error = new AdapterError(error, "HEPSIBURADA_CONFLICT", "Hepsiburada isteği reddetti.", 409, null, null) }, CancellationToken.None);
            await using (var db = fixture.CreateContext())
                await new OperationalIssueSync(db, fixture.TimeProvider).RunAsync(CancellationToken.None);

            await using (var db = fixture.CreateContext())
                Assert.True(await db.OperationalIssues.AnyAsync(x => x.TenantId == seed.Tenant.Id && x.Kind == jobKind && x.Status == IssueStatus.Open));
            var problems = await ProblemsAsync(seed);
            Assert.Equal(OperationalIssueKinds.InvoiceResendFailed, Assert.Single(problems.Items).Kind);
            Assert.Equal(1, problems.Counts.Open);
            Assert.Equal(1, Assert.Single(problems.Counts.Connections).Open);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // A notice that could not be written is not taken for announced: the next read rings, once.
    [PostgreSqlFact]
    public async Task ANoticeThatCouldNotBeWrittenRingsOnTheNextRead()
    {
        var (seed, _) = await SeedUnknownPackageAsync("exch-lost");
        try
        {
            await ReadClaimAsync(seed, deliveryWrites: true, new RefuseNotices());
            Assert.Empty(await NoticesAsync(seed));
            Assert.Equal(1, (await ProblemsAsync(seed)).Counts.Open);

            await ReadClaimAsync(seed, deliveryWrites: true);
            await ReadClaimAsync(seed, deliveryWrites: true);
            Assert.Single(await NoticesAsync(seed));
            Assert.Equal(1, Assert.Single((await ProblemsAsync(seed)).Items).OccurrenceCount);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // A note of before the kind keeps the age rule; the counted problem has none.
    [PostgreSqlFact]
    public async Task OnlyACountedProblemIsKeptFromTheAgeRule()
    {
        var seed = NewSeed("exch-age", ReturnClaimStatus.Approved, "Accepted", ReturnCustomerRequestPolicy.Change);
        await SeedAsync(seed);
        try
        {
            var jobId = await QueueResendAsync(seed);
            await RunLikeTheWorkerAsync(seed, jobId, new FakeMarketplace { Error = Refused }, CancellationToken.None);
            foreach (var (kind, status) in new[] { (OperationalIssueKinds.InvoiceResendFailed, IssueStatus.Open), ((string?)null, IssueStatus.Resolved) })
            {
                await using var db = fixture.CreateContext();
                await db.OperationalIssues.Where(x => x.TenantId == seed.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastSeenAt, fixture.Now.AddDays(-90)).SetProperty(x => x.Kind, kind));
                await new OperationalIssueRetentionService(db, fixture.TimeProvider).ResolveStaleAsync(TimeSpan.FromDays(30), CancellationToken.None);
                Assert.Equal(status, (await StoredAsync(seed, jobId)).Note.Status);
            }
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private static AdapterError Refused => new(AdapterErrorClass.BusinessConflict, "HEPSIBURADA_CONFLICT", "Hepsiburada isteği reddetti.", 409, null, null);

    // Two packages hold the delivered invoice and the claim's line is tied to neither.
    private async Task<(Seed Seed, ShipmentPackage Second)> SeedUnknownPackageAsync(string code)
    {
        var seed = NewSeed(code, ReturnClaimStatus.Approved, "Accepted", ReturnCustomerRequestPolicy.Change);
        var second = NewPackage(seed, $"{seed.Package.ExternalPackageId}-2");
        await SeedAsync(seed, allocate: false, extra: db =>
        {
            db.ShipmentPackages.Add(second);
            db.MarketplaceDeliveryStates.Add(NewState(seed, second));
        });
        return (seed, second);
    }

    // The owner's "Manuel Yeniden Dene" and the run it starts.
    private async Task RetryAsync(Seed seed, Guid jobId, FakeMarketplace marketplace, bool writes = true)
    {
        await using (var db = fixture.CreateContext())
            Assert.True((await new JobOperationsService(db, fixture.TimeProvider).RetryAsync(seed.Tenant.Id, jobId, CancellationToken.None)).Succeeded);
        await RunLikeTheWorkerAsync(seed, jobId, marketplace, CancellationToken.None, writes);
    }

    // The database refuses every new row of the bell.
    private sealed class RefuseNotices : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("INSERT INTO ops.panel_notifications", StringComparison.Ordinal)
                ? throw new InvalidOperationException("the test refuses the notice")
                : base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    // What the claim's read does (ReturnIngestionService.SettleClaimReadAsync).
    private async Task ReadClaimAsync(Seed seed, bool deliveryWrites, IInterceptor? interceptor = null)
    {
        await using var db = interceptor is null ? fixture.CreateContext() : fixture.CreateContextWith(interceptor);
        var claim = await db.ReturnClaims.SingleAsync(x => x.Id == seed.Claim.Id);
        if (await HepsiburadaExchangeInvoiceResend.QueueAsync(db, seed.Tenant.Id, claim, true, deliveryWrites, fixture.Now, CancellationToken.None))
            await ExchangeInvoiceResendNotices.SaveAsync(db, claim, CancellationToken.None);
    }

    private async Task<OperationalProblemsView> ProblemsAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await new OperationalProblemService(db).ListAsync(seed.Tenant.Id, new OperationalProblemQuery("open", null, null, null, 1, 50), CancellationToken.None);
    }

    private async Task<List<PanelNotification>> NoticesAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id).OrderBy(x => x.CreatedAt).ToListAsync();
    }

    private static PanelNotification Copy(PanelNotification row) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = row.TenantId,
        ClientKey = row.ClientKey,
        Severity = row.Severity,
        Category = row.Category,
        Title = row.Title,
        Message = row.Message,
        Count = row.Count,
        CreatedAt = row.CreatedAt,
        UpdatedAt = row.UpdatedAt
    };

    // Only the re-send is left out: a stopped delivery job of the same invoice and package, whatever its key, closes as before.
    [PostgreSqlTheory]
    [InlineData("INVOICE_MARKETPLACE_DELIVERY:{0}:{1}:recovery:3:1", JobStatus.Blocked)]
    [InlineData("INVOICE_MARKETPLACE_DELIVERY:{0}:{1}:recovery:3:1", JobStatus.Dead)]
    [InlineData("one-time-invoice-delivery:{0}:{1}", JobStatus.ManualReview)]
    public async Task AStoppedDeliveryJobOfTheConfirmedPackageIsStillClosed(string key, JobStatus stopped)
    {
        var seed = NewSeed($"exch-real-{stopped}", ReturnClaimStatus.Approved, "Accepted", ReturnCustomerRequestPolicy.Change);
        await SeedAsync(seed);
        try
        {
            var jobId = await QueueResendAsync(seed);
            await using (var db = fixture.CreateContext())
                await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(set => set
                    .SetProperty(x => x.JobDedupKey, string.Format(System.Globalization.CultureInfo.InvariantCulture, key, seed.Invoice.Id, seed.Package.Id))
                    .SetProperty(x => x.PayloadJson, JsonSerializer.Serialize(new { invoiceId = seed.Invoice.Id, packageId = seed.Package.Id }))
                    .SetProperty(x => x.Status, stopped)
                    .SetProperty(x => x.LastErrorCode, "DELIVERY_RESULT_UNKNOWN")
                    .SetProperty(x => x.CompletedAt, fixture.Now));

            await ScanAsync(seed);

            await using var verification = fixture.CreateContext();
            var job = await verification.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
            Assert.Equal((JobStatus.Cancelled, InvoiceDeliveryRecoveryRules.DeliverySettledElsewhereCode), (job.Status, job.LastErrorCode));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private async Task<Guid> QueueResendAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var claim = await db.ReturnClaims.SingleAsync(x => x.Id == seed.Claim.Id);
        Assert.True(await HepsiburadaExchangeInvoiceResend.QueueAsync(db, seed.Tenant.Id, claim, true, true, fixture.Now.AddMinutes(-1), CancellationToken.None));
        await db.SaveChangesAsync();
        return (await db.IntegrationJobs.SingleAsync(x => x.TenantId == seed.Tenant.Id)).Id;
    }

    private async Task ScanAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        Assert.True((await NewProcessor(db, new FakeMarketplace(), writes: true).ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "exch-scan", CancellationToken.None)).Succeeded);
    }

    private async Task<(IntegrationJob Job, OperationalIssue Note)> StoredAsync(Seed seed, Guid jobId)
    {
        await using var db = fixture.CreateContext();
        return (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId),
            await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.DedupeKey == ExchangeInvoiceResendPolicy.IssueKey(seed.Claim.Id)));
    }

    // One leased run, its outcome recorded; a killed worker records none and its lease runs out.
    private async Task RunLikeTheWorkerAsync(Seed seed, Guid jobId, FakeMarketplace marketplace, CancellationToken cancellationToken, bool writes = true)
    {
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.AvailableAt, fixture.TimeProvider.GetUtcNow().AddSeconds(-1)));
        LeasedJob leased;
        await using (var db = fixture.CreateContext())
            leased = await JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider).TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, onlyJobId: jobId)
                ?? throw new InvalidOperationException("The re-send was not leased.");
        try
        {
            JobExecutionResult result;
            await using (var db = fixture.CreateContext())
                result = await NewProcessor(db, marketplace, writes).ProcessAsync(seed.Tenant.Id, leased.ConnectionId, leased.JobType, leased.PayloadJson, leased.CorrelationId, cancellationToken);
            await using (var db = fixture.CreateContext())
                Assert.True(await JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider).CompleteAsync(jobId, leased.LeaseToken, result, CancellationToken.None));
        }
        catch (OperationCanceledException)
        {
            await using var db = fixture.CreateContext();
            await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.LeaseExpiresAt, fixture.TimeProvider.GetUtcNow().AddSeconds(-1)));
            await JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider).ReapExpiredAsync(CancellationToken.None);
        }
    }

    private InvoicingJobProcessor NewProcessor(AppDbContext db, IInvoiceMarketplacePort marketplace, bool writes) =>
        InvoicingJobProcessorGraph.Create(db, null!, marketplace, null!, fixture.TimeProvider,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FeatureFlags:ExternalWrites"] = writes ? "true" : "false",
                ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = writes ? "true" : "false"
            }).Build(),
            new EphemeralDataProtectionProvider());

    private sealed record Seed(Tenant Tenant, PlatformConnection Marketplace, PlatformConnection Provider, Order Order, ShipmentPackage Package,
        OrderLine Line, ReturnClaim Claim, LegalEntityProfile Profile, InvoicePolicy Policy, Invoice Invoice, FileAsset Asset, InvoiceDocument Document);

    private Seed NewSeed(string code, ReturnClaimStatus status, string rawStatus, string? resolvedWith)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..40], DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var marketplace = NewConnection(tenant.Id, "HEPSIBURADA", $"{code}-store");
        var provider = NewConnection(tenant.Id, "TRENDYOL_EFATURAM", $"{code}-efaturam");
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = marketplace.Id,
            ExternalOrderId = $"{code}-order",
            OrderNumber = $"{code}-order",
            Currency = "TRY",
            GrossAmount = 120m,
            NetAmount = 120m,
            OrderedAt = now.AddDays(-6),
            LastRemoteModifiedAt = now.AddDays(-6),
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "DELIVERED",
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        }.Derived();
        var partial = new Seed(tenant, marketplace, provider, order, null!, null!, null!, null!, null!, null!, null!, null!);
        var package = NewPackage(partial, $"{code}-package");
        var line = new OrderLine
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            OrderId = order.Id,
            ExternalLineId = $"line-{Guid.NewGuid():N}",
            Sku = $"SKU-{Guid.NewGuid():N}"[..12],
            TitleSnapshot = "Gömlek",
            OrderedQuantity = 1m,
            UnitPrice = 120m,
            VatRate = 20m,
            SourceSnapshotJson = """{"vatRate":20}""",
            RawStatus = "Delivered"
        };
        var claim = new ReturnClaim
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = marketplace.Id,
            OrderId = order.Id,
            ExternalClaimId = $"claim-{Guid.NewGuid():N}"[..20],
            Status = status,
            RawStatus = rawStatus,
            CustomerRequest = ReturnCustomerRequestPolicy.Change,
            ResolvedWith = resolvedWith,
            LastRemoteModifiedAt = now.AddDays(-1),
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        };
        var profile = new LegalEntityProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "profile", ProtectedTaxId = "protected", MaskedTaxId = "E-Faturam", AddressSnapshotJson = "{}", ContactSnapshotJson = "{}", Status = "ACTIVE", CreatedAt = now, UpdatedAt = now };
        var policy = new InvoicePolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProviderConnectionId = provider.Id, TriggerState = "MANUAL_CONFIRMED", PackageScope = "SHIPMENT_PACKAGE", DueRule = "IMMEDIATE", RoundingRule = "LINE_HALF_AWAY_FROM_ZERO", AdjustmentRule = "REJECT_OVER_ONE_KURUS", CreatedAt = now, UpdatedAt = now };
        var invoice = new Invoice
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            OrderId = order.Id,
            OrderFiscalGuarded = true,
            ProviderConnectionId = provider.Id,
            LegalEntityProfileId = profile.Id,
            InvoicePolicyId = policy.Id,
            InvoiceType = "EARSIVFATURA",
            SequencePurpose = "SALE",
            Status = InvoiceStatus.Completed,
            Currency = "TRY",
            TaxExclusiveTotal = 100m,
            TaxTotal = 20m,
            PayableTotal = 120m,
            Note = InvoiceAmounts.TurkishInvoiceNote(120m),
            IdempotencyKey = $"exchange:{Guid.NewGuid():N}",
            ExternalReference = $"remote-{Guid.NewGuid():N}",
            InvoiceNumber = "DAP2026000000777",
            IssuedAt = IssuedAt,
            CreatedAt = now.AddDays(-4),
            UpdatedAt = now.AddDays(-4),
            Version = 1
        };
        var asset = new FileAsset { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Classification = "INVOICE_DOCUMENT", RelativePath = "exchange/invoice.pdf", MimeType = "application/pdf", SizeBytes = 10, Sha256 = new string('C', 64), Status = "ACTIVE", CreatedAt = now };
        var document = new InvoiceDocument { Id = Guid.CreateVersion7(), TenantId = tenant.Id, InvoiceId = invoice.Id, DocumentType = "PDF", FileAssetId = asset.Id, Sha256 = asset.Sha256, PermanentUrl = DocumentUrl, CreatedAt = now };
        return new(tenant, marketplace, provider, order, package, line, claim, profile, policy, invoice, asset, document);
    }

    private static PlatformConnection NewConnection(Guid tenantId, string platformCode, string storeId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = $"{platformCode} değişim testi",
        ExternalStoreId = storeId,
        Status = "ACTIVE",
        ApiVersion = platformCode == "TRENDYOL_EFATURAM" ? "1.0.0" : "V1"
    };

    private ShipmentPackage NewPackage(Seed seed, string externalId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        ConnectionId = seed.Marketplace.Id,
        OrderId = seed.Order.Id,
        ExternalPackageId = externalId,
        GrossAmount = 120m,
        NetAmount = 120m,
        CargoProviderExternalId = "HBJ",
        Status = ShipmentPackageStatus.Delivered,
        RawStatus = "Delivered",
        StatusOccurredAt = fixture.Now.AddDays(-3),
        MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Invoiced,
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    };

    private MarketplaceDeliveryState NewState(Seed seed, ShipmentPackage package) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        InvoiceId = seed.Invoice.Id,
        ConnectionId = seed.Marketplace.Id,
        PackageId = package.Id,
        AttemptNumber = 1,
        ExternalIdempotencyKey = $"delivery:{seed.Invoice.Id:N}:{package.Id:N}",
        RequestHash = "hash",
        DeliveryType = "LINK",
        Status = "CONFIRMED",
        ExternalReference = package.ExternalPackageId,
        CreatedAt = fixture.Now.AddDays(-3),
        UpdatedAt = fixture.Now.AddDays(-3),
        CompletedAt = fixture.Now.AddDays(-3),
        Version = 1
    };

    private async Task SeedAsync(Seed seed, bool withInvoice = true, bool allocate = true, Action<AppDbContext>? extra = null)
    {
        await using var db = fixture.CreateContext();
        db.Tenants.Add(seed.Tenant);
        db.PlatformConnections.AddRange(seed.Marketplace, seed.Provider);
        db.Orders.Add(seed.Order);
        db.ShipmentPackages.Add(seed.Package);
        db.OrderLines.Add(seed.Line);
        if (allocate)
            db.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, PackageId = seed.Package.Id, OrderLineId = seed.Line.Id, AllocatedQuantity = 1m, SourceEventId = $"exchange:{seed.Package.Id:N}:1" });
        db.ReturnClaims.Add(seed.Claim);
        db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ClaimId = seed.Claim.Id, OrderLineId = seed.Line.Id, ExternalLineId = $"claim-line-{Guid.NewGuid():N}", Quantity = 1m, RawStatus = seed.Claim.RawStatus });
        if (withInvoice)
        {
            db.LegalEntityProfiles.Add(seed.Profile);
            db.InvoicePolicies.Add(seed.Policy);
            db.Invoices.Add(seed.Invoice);
            db.FileAssets.Add(seed.Asset);
            db.InvoiceDocuments.Add(seed.Document);
            db.MarketplaceDeliveryStates.Add(NewState(seed, seed.Package));
        }
        extra?.Invoke(db);
        await db.SaveChangesAsync();
    }

    private async Task DeleteTenantAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        var jobIds = await db.IntegrationJobs.Where(row => row.TenantId == tenantId).Select(row => row.Id).ToListAsync();
        await db.JobAttempts.Where(row => row.TenantId == tenantId || jobIds.Contains(row.JobId)).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AuditLogs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceInvoiceReferenceHistories.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceDeliveries.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceDeliveryStates.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoiceDocuments.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.FileAssets.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Invoices.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoicePolicies.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.LegalEntityProfiles.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnDecisions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PackageLineAllocations.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        // The invoice problem notices its invoices raised (InvoiceProblemNotices) hold the tenant row.
        await db.PanelNotifications.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    // Answers every re-send with success (or the scripted error) and keeps each request; never reads.
    private sealed class FakeMarketplace : IInvoiceMarketplacePort
    {
        public List<(AdapterContext Context, InvoiceDeliveryCommand Command)> Deliveries { get; } = [];
        public AdapterError? Error { get; init; }
        // The worker dies once the request left.
        public CancellationTokenSource? Killed { get; init; }

        public Task<AdapterResult<InvoiceDeliveryResult>> DeliverAsync(AdapterContext context, InvoiceDeliveryCommand command, CancellationToken cancellationToken)
        {
            Deliveries.Add((context, command));
            Killed?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Error is null
                ? AdapterResult<InvoiceDeliveryResult>.Success(new(command.ExternalPackageId, "INVOICED"))
                : AdapterResult<InvoiceDeliveryResult>.Failure(Error));
        }

        public Task<AdapterResult<InvoiceDeliveryStatus>> QueryDeliveryAsync(AdapterContext context, ExternalInvoiceDeliveryReference reference, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The exchange re-send must not read the package first.");
    }
}
