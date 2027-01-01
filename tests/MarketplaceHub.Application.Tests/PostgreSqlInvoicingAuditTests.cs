using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Regression tests for the invoicing findings of the 19 Oct 2026 audit that need a real database.
[Collection("postgres-integration")]
public sealed partial class PostgreSqlInvoicingAuditTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task CreateDraft_RefusesEInvoiceRecipientFromFlatTrendyolSnapshotAndExportOrders()
    {
        var seed = NewSeed("audit-draft-gates");
        seed.Order.CustomerSnapshotJson = "{\"commercial\":true,\"micro\":false}"; seed.Order.Derived();
        seed.Order.InvoiceAddressSnapshotJson = "{\"company\":\"Örnek A.Ş.\",\"taxNumber\":\"1234567890\",\"eInvoiceAvailable\":true}"; seed.Order.Derived();
        var exportOrder = NewOrder(seed.Tenant.Id, seed.Marketplace.Id, "audit-export-order");
        exportOrder.Currency = "EUR";
        var exportPackage = NewPackage(seed.Tenant.Id, seed.Marketplace.Id, exportOrder.Id, "audit-export-package");
        await SeedAsync(seed, db => { db.Orders.Add(exportOrder); db.ShipmentPackages.Add(exportPackage); });

        try
        {
            await using var db = fixture.CreateContext();
            var service = NewBillingService(db);

            var eInvoice = await service.CreateDraftAsync(seed.Tenant.Id,
                new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), "audit-einvoice", CancellationToken.None);
            var export = await service.CreateDraftAsync(seed.Tenant.Id,
                new CreateInvoiceCommand(exportOrder.Id, exportPackage.Id, seed.Provider.Id, null, true), "audit-export", CancellationToken.None);

            // No taxpayer lookup is available to this service: the e-Invoice recipient is stopped, never guessed.
            Assert.Equal(InvoiceIssuePolicy.EInvoiceRecipientReviewCode, eInvoice.Error?.Code);
            Assert.Equal(422, eInvoice.Error?.Status);
            Assert.Equal(InvoiceIssuePolicy.ExportFlowRequiredCode, export.Error?.Code);
            Assert.Equal(422, export.Error?.Status);
            await using var verification = fixture.CreateContext();
            Assert.False(await verification.Invoices.AnyAsync(invoice => invoice.TenantId == seed.Tenant.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task DueScan_FlagsIssuedSaleInvoicesOfCancelledOrdersAndAcceptedReturnsForAdjustment()
    {
        var seed = NewSeed("audit-adjustment");
        var untouched = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Completed);
        var cancelledOrder = NewOrder(seed.Tenant.Id, seed.Marketplace.Id, "audit-cancelled-order");
        cancelledOrder.DerivedStatus = "CANCELLED";
        var cancelledInvoice = NewInvoice(seed, cancelledOrder.Id, InvoiceStatus.Completed);
        var returnedOrder = NewOrder(seed.Tenant.Id, seed.Marketplace.Id, "audit-returned-order");
        var returnedInvoice = NewInvoice(seed, returnedOrder.Id, InvoiceStatus.Accepted);
        var claim = new ReturnClaim
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            ConnectionId = seed.Marketplace.Id,
            OrderId = returnedOrder.Id,
            ExternalClaimId = "audit-claim",
            Status = ReturnClaimStatus.Approved,
            RawStatus = "Accepted",
            LastRemoteModifiedAt = fixture.Now,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now
        };
        // Owner rule 1 (5 Nov 2026): only a return of every invoiced line in full adjusts the invoice; the returned order's
        // one invoiced line comes back whole.
        var returnedLine = NewLine(seed.Tenant.Id, returnedOrder.Id);
        var returnedInvoiceLine = new InvoiceLine
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            InvoiceId = returnedInvoice.Id,
            OrderLineId = returnedLine.Id,
            LineSequence = 1,
            DescriptionSnapshot = returnedLine.TitleSnapshot,
            SkuSnapshot = returnedLine.Sku,
            UnitSnapshot = "ADET",
            Quantity = returnedLine.OrderedQuantity,
            UnitPrice = 100m,
            VatRate = 20m,
            VatAmount = 20m,
            LineTotal = 120m
        };
        var returnLine = new ReturnLine { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ClaimId = claim.Id, OrderLineId = returnedLine.Id, ExternalLineId = returnedLine.ExternalLineId, Quantity = returnedLine.OrderedQuantity, RawStatus = "Accepted" };
        await SeedAsync(seed, db =>
        {
            db.Orders.AddRange(cancelledOrder, returnedOrder);
            db.OrderLines.Add(returnedLine);
            db.Invoices.AddRange(untouched, cancelledInvoice, returnedInvoice);
            db.InvoiceLines.Add(returnedInvoiceLine);
            db.ReturnClaims.Add(claim);
            db.ReturnLines.Add(returnLine);
        });

        try
        {
            await using (var db = fixture.CreateContext())
            {
                var result = await NewProcessor(db, null).ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "audit-adjustment", CancellationToken.None);
                Assert.True(result.Succeeded);
            }

            await using var verification = fixture.CreateContext();
            var statuses = await verification.Invoices.Where(invoice => invoice.TenantId == seed.Tenant.Id).ToDictionaryAsync(invoice => invoice.Id, invoice => invoice.Status);
            Assert.Equal(InvoiceStatus.Completed, statuses[untouched.Id]);
            Assert.Equal(InvoiceStatus.AdjustmentRequired, statuses[cancelledInvoice.Id]);
            Assert.Equal(InvoiceStatus.AdjustmentRequired, statuses[returnedInvoice.Id]);
            var issueKeys = await verification.OperationalIssues.Where(issue => issue.TenantId == seed.Tenant.Id && issue.Code == "INVOICE_ADJUSTMENT_REQUIRED")
                .Select(issue => issue.DedupeKey).ToListAsync();
            Assert.Equal(
                new[] { $"invoice-adjustment:{cancelledInvoice.Id:N}", $"invoice-adjustment:{returnedInvoice.Id:N}" }.Order(),
                issueKeys.Order());
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task DueScan_ReviewsOnlyUnissuedInvoicesPastTheirIssuingDeadline()
    {
        var seed = NewSeed("audit-due");
        var unissued = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Ready);
        unissued.ExternalReference = null;
        unissued.DueAt = fixture.Now.AddDays(-1);
        var issuedOrder = NewOrder(seed.Tenant.Id, seed.Marketplace.Id, "audit-due-issued");
        var issued = NewInvoice(seed, issuedOrder.Id, InvoiceStatus.Completed);
        issued.DueAt = fixture.Now.AddDays(-1);
        await SeedAsync(seed, db => { db.Orders.Add(issuedOrder); db.Invoices.AddRange(unissued, issued); });

        try
        {
            await using (var db = fixture.CreateContext())
                Assert.True((await NewProcessor(db, null).ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "audit-due", CancellationToken.None)).Succeeded);

            await using var verification = fixture.CreateContext();
            var keys = await verification.OperationalIssues.Where(issue => issue.TenantId == seed.Tenant.Id && issue.Code == "INVOICE_DUE_REVIEW").Select(issue => issue.DedupeKey).ToListAsync();
            Assert.Equal([$"invoice-due:{unissued.Id:N}"], keys);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task DueScan_QueuesDeliveryForOrderLevelSaleInvoiceThatWasNeverQueued()
    {
        var seed = NewSeed("audit-never-queued");
        seed.Marketplace.SettingsJson = """{"ExternalWritesEnabled":true}""";
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Accepted);
        invoice.PackageId = null;
        invoice.UpdatedAt = fixture.Now.AddMinutes(-10);
        var asset = NewFileAsset(seed.Tenant.Id);
        var document = new InvoiceDocument
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            InvoiceId = invoice.Id,
            DocumentType = "PDF",
            FileAssetId = asset.Id,
            Sha256 = asset.Sha256,
            PermanentUrl = "https://documents.example.test/invoice.pdf",
            CreatedAt = fixture.Now
        };
        await SeedAsync(seed, db => { db.Invoices.Add(invoice); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); });

        try
        {
            await using (var db = fixture.CreateContext())
            {
                var processor = NewProcessor(db, null, new Dictionary<string, string?>
                {
                    ["FeatureFlags:ExternalWrites"] = "true",
                    ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = "true"
                });
                Assert.True((await processor.ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "audit-never-queued", CancellationToken.None)).Succeeded);
            }

            await using var verification = fixture.CreateContext();
            var job = Assert.Single(await verification.IntegrationJobs.Where(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery).ToListAsync());
            Assert.Equal(seed.Marketplace.Id, job.ConnectionId);
            Assert.Contains(invoice.Id.ToString(), job.PayloadJson, StringComparison.Ordinal);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Live 2 Nov 2026: the n11 invoice DAP2026000000007 got no delivery job because the connection's INVOICE_DELIVER
    // record was "Unknown" after a credential rotation. Every platform with a delivery adapter is now queued alike.
    [PostgreSqlFact]
    public async Task DocumentFetch_QueuesN11DeliveryWithoutAVerifiedCapabilityRecord()
    {
        var seed = NewSeed("audit-n11-after-document");
        seed.Marketplace.PlatformCode = "N11";
        seed.Marketplace.SettingsJson = """{"ExternalWritesEnabled":true}""";
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Accepted);
        invoice.PackageId = null;
        var (asset, document) = NewStoredPdf(seed, invoice);
        var capability = new PlatformCapability
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            ConnectionId = seed.Marketplace.Id,
            Code = InvoicingCapabilities.InvoiceDeliver,
            SupportLevel = CapabilitySupportLevel.Unknown,
            ApiVersion = "V1",
            Environment = "PRODUCTION",
            StoreScope = seed.Marketplace.ExternalStoreId,
            EvidenceNote = "Credential rotasyonu sonrası yeniden doğrulama gerekiyor."
        };
        await SeedAsync(seed, db => { db.Invoices.Add(invoice); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); db.PlatformCapabilities.Add(capability); });

        try
        {
            await using (var db = fixture.CreateContext())
            {
                var result = await NewProcessor(db, new DocumentProvider(), DeliveryWritesOn).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceDocumentFetch,
                    $$"""{"invoiceId":"{{invoice.Id}}"}""", "audit-n11-after-document", CancellationToken.None);
                Assert.True(result.Succeeded);
            }

            await using var verification = fixture.CreateContext();
            var job = Assert.Single(await verification.IntegrationJobs.Where(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery).ToListAsync());
            Assert.Equal(seed.Marketplace.Id, job.ConnectionId);
            Assert.Equal($"{InvoicingJobTypes.MarketplaceDelivery}:{invoice.Id}:after-document", job.JobDedupKey);
            Assert.Null((await verification.Invoices.SingleAsync(item => item.Id == invoice.Id)).LastErrorCode);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // No silent skip: an invoice that is not sent carries the reason the invoice screen shows.
    [PostgreSqlFact]
    public async Task DocumentFetch_RecordsWhyTheInvoiceWasNotSentWhenTheConnectionWritesAreOff()
    {
        var seed = NewSeed("audit-delivery-skip-reason");
        seed.Marketplace.PlatformCode = "PAZARAMA";
        seed.Marketplace.SettingsJson = """{"ExternalWritesEnabled":false}""";
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Accepted);
        invoice.PackageId = null;
        var (asset, document) = NewStoredPdf(seed, invoice);
        await SeedAsync(seed, db => { db.Invoices.Add(invoice); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); });

        try
        {
            await using (var db = fixture.CreateContext())
                Assert.True((await NewProcessor(db, new DocumentProvider(), DeliveryWritesOn).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceDocumentFetch,
                    $$"""{"invoiceId":"{{invoice.Id}}"}""", "audit-delivery-skip-reason", CancellationToken.None)).Succeeded);

            await using var verification = fixture.CreateContext();
            Assert.False(await verification.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery));
            var stored = await verification.Invoices.SingleAsync(item => item.Id == invoice.Id);
            Assert.Equal(InvoiceStatus.Accepted, stored.Status);
            Assert.Equal(InvoiceMarketplaceAutoDeliveryPolicy.ConnectionWritesOffCode, stored.LastErrorCode);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // The recovery sends only invoices issued in the last two weeks that never had a delivery job.
    [PostgreSqlFact]
    public async Task DueScan_DoesNotRecoverOldInvoicesOrOnesWhoseDeliveryJobAlreadyRan()
    {
        var seed = NewSeed("audit-never-queued-window");
        seed.Marketplace.SettingsJson = """{"ExternalWritesEnabled":true}""";
        var old = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Accepted);
        old.PackageId = null;
        old.IssuedAt = fixture.Now.AddDays(-15);
        old.UpdatedAt = fixture.Now.AddMinutes(-10);
        var ranOrder = NewOrder(seed.Tenant.Id, seed.Marketplace.Id, "audit-never-queued-ran");
        var ranPackage = NewPackage(seed.Tenant.Id, seed.Marketplace.Id, ranOrder.Id, "audit-never-queued-ran-package");
        var ran = NewInvoice(seed, ranOrder.Id, InvoiceStatus.Accepted);
        ran.PackageId = null;
        ran.UpdatedAt = fixture.Now.AddMinutes(-10);
        var ranJob = NewDeliveryJob(seed, $"{InvoicingJobTypes.MarketplaceDelivery}:{ran.Id}:after-document", $$"""{"invoiceId":"{{ran.Id}}"}""", JobStatus.Blocked);
        var (oldAsset, oldDocument) = NewStoredPdf(seed, old);
        var (ranAsset, ranDocument) = NewStoredPdf(seed, ran);
        await SeedAsync(seed, db =>
        {
            db.Orders.Add(ranOrder);
            db.ShipmentPackages.Add(ranPackage);
            db.Invoices.AddRange(old, ran);
            db.FileAssets.AddRange(oldAsset, ranAsset);
            db.InvoiceDocuments.AddRange(oldDocument, ranDocument);
            db.IntegrationJobs.Add(ranJob);
        });

        try
        {
            await using (var db = fixture.CreateContext())
                Assert.True((await NewProcessor(db, null, DeliveryWritesOn).ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "audit-never-queued-window", CancellationToken.None)).Succeeded);

            await using var verification = fixture.CreateContext();
            var job = Assert.Single(await verification.IntegrationJobs.Where(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery).ToListAsync());
            Assert.Equal(ranJob.Id, job.Id);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private static readonly Dictionary<string, string?> DeliveryWritesOn = new()
    {
        ["FeatureFlags:ExternalWrites"] = "true",
        ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = "true"
    };

    private static readonly byte[] PdfContent = "%PDF-1.4 audit"u8.ToArray();

    // A PDF already stored with the same content the provider returns, so the document fetch takes the stored one.
    private (FileAsset Asset, InvoiceDocument Document) NewStoredPdf(Seed seed, Invoice invoice)
    {
        var asset = NewFileAsset(seed.Tenant.Id);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(PdfContent));
        asset.Sha256 = hash;
        asset.RelativePath = $"audit/{invoice.Id:N}.pdf";
        return (asset, new InvoiceDocument
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            InvoiceId = invoice.Id,
            DocumentType = "PDF",
            FileAssetId = asset.Id,
            Sha256 = hash,
            PermanentUrl = "https://documents.example.test/invoice.pdf",
            CreatedAt = fixture.Now
        });
    }

    private sealed class DocumentProvider : IInvoiceProviderPort
    {
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<RemoteInvoiceDocument>.Success(new("PDF", "application/pdf", "invoice.pdf", PdfContent, "remote-document", "https://documents.example.test/invoice.pdf")));
        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    // Live 20 Oct 2026: a recovery job was queued beside the retry of an invoice-level delivery job ({"invoiceId"}
    // only), both took the same attempt number and the second stopped for review on the unique key.
    [PostgreSqlFact]
    public async Task DueScan_DoesNotQueueARecoveryBesideAnInvoiceLevelDeliveryJobOfTheSameInvoice()
    {
        var seed = NewSeed("audit-recovery-beside-retry");
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.MarketplacePending);
        var state = NewConfirmedDeliveryState(seed, invoice);
        state.Status = "UNKNOWN";
        state.ExternalReference = null;
        state.CompletedAt = null;
        state.UpdatedAt = fixture.Now.AddMinutes(-3);
        var asset = NewFileAsset(seed.Tenant.Id);
        var document = new InvoiceDocument
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            InvoiceId = invoice.Id,
            DocumentType = "PDF",
            FileAssetId = asset.Id,
            Sha256 = asset.Sha256,
            PermanentUrl = "https://documents.example.test/invoice.pdf",
            CreatedAt = fixture.Now
        };
        var retrying = NewDeliveryJob(seed, $"{InvoicingJobTypes.MarketplaceDelivery}:{invoice.Id}:after-document", $$"""{"invoiceId":"{{invoice.Id}}"}""", JobStatus.RetryScheduled);
        await SeedAsync(seed, db => { db.Invoices.Add(invoice); db.MarketplaceDeliveryStates.Add(state); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); db.IntegrationJobs.Add(retrying); });

        try
        {
            await using (var db = fixture.CreateContext())
            {
                var processor = NewProcessor(db, null, new Dictionary<string, string?>
                {
                    ["FeatureFlags:ExternalWrites"] = "true",
                    ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = "true"
                });
                Assert.True((await processor.ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "audit-recovery-beside-retry", CancellationToken.None)).Succeeded);
            }

            await using var verification = fixture.CreateContext();
            var job = Assert.Single(await verification.IntegrationJobs.Where(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery).ToListAsync());
            Assert.Equal(retrying.Id, job.Id);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task DueScan_ClosesAStoppedDeliveryJobWhoseDeliveryAnotherJobConfirmed()
    {
        var seed = NewSeed("audit-settled-elsewhere");
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Completed);
        var state = NewConfirmedDeliveryState(seed, invoice);
        var otherOrder = NewOrder(seed.Tenant.Id, seed.Marketplace.Id, "audit-settled-elsewhere-other");
        var otherInvoice = NewInvoice(seed, otherOrder.Id, InvoiceStatus.MarketplaceFailed);
        var stopped = NewDeliveryJob(seed, $"{InvoicingJobTypes.MarketplaceDelivery}:{invoice.Id}:{seed.Package.Id}:recovery:3:1", $$"""{"invoiceId":"{{invoice.Id}}","packageId":"{{seed.Package.Id}}"}""", JobStatus.ManualReview);
        var unsettled = NewDeliveryJob(seed, $"{InvoicingJobTypes.MarketplaceDelivery}:{otherInvoice.Id}:after-document", $$"""{"invoiceId":"{{otherInvoice.Id}}"}""", JobStatus.ManualReview);
        // A backlog of older stopped jobs that stay unsettled must not keep the newer settled one open.
        var backlog = Enumerable.Range(0, 250).Select(index =>
        {
            var job = NewDeliveryJob(seed, $"{InvoicingJobTypes.MarketplaceDelivery}:{otherInvoice.Id}:backlog-{index}", $$"""{"invoiceId":"{{otherInvoice.Id}}"}""", JobStatus.Dead);
            job.CreatedAt = fixture.Now.AddDays(-2).AddMinutes(index);
            return job;
        }).ToList();
        await SeedAsync(seed, db => { db.Orders.Add(otherOrder); db.Invoices.AddRange(invoice, otherInvoice); db.MarketplaceDeliveryStates.Add(state); db.IntegrationJobs.AddRange(stopped, unsettled); db.IntegrationJobs.AddRange(backlog); });

        try
        {
            await using (var db = fixture.CreateContext())
                Assert.True((await NewProcessor(db, null).ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "audit-settled-elsewhere", CancellationToken.None)).Succeeded);

            await using var verification = fixture.CreateContext();
            var closed = await verification.IntegrationJobs.SingleAsync(job => job.Id == stopped.Id);
            Assert.Equal(JobStatus.Cancelled, closed.Status);
            Assert.Equal(InvoiceDeliveryRecoveryRules.DeliverySettledElsewhereCode, closed.LastErrorCode);
            Assert.Equal(JobStatus.ManualReview, (await verification.IntegrationJobs.SingleAsync(job => job.Id == unsettled.Id)).Status);
            // The job screens learn that the job closed.
            Assert.True(await verification.IntegrationOutboxEvents.AnyAsync(outbox => outbox.TenantId == seed.Tenant.Id
                && outbox.ResourceType == JobLeaseService.JobEventResource && outbox.AggregateId == stopped.Id && outbox.AggregateVersion == closed.Version));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Live 13 Oct 2026: the recovery queued a delivery job every five minutes (recovery:2:5973044/45/46) next to the one
    // that had stopped for review, each stopping on the same cause. A job in review holds its package.
    [PostgreSqlFact]
    public async Task DueScan_DoesNotQueueARecoveryBesideADeliveryJobStoppedForReview()
    {
        var seed = NewSeed("audit-recovery-beside-review");
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.MarketplacePending);
        var state = NewConfirmedDeliveryState(seed, invoice);
        state.Status = "UNKNOWN";
        state.ExternalReference = null;
        state.CompletedAt = null;
        state.UpdatedAt = fixture.Now.AddMinutes(-3);
        var asset = NewFileAsset(seed.Tenant.Id);
        var document = new InvoiceDocument
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            InvoiceId = invoice.Id,
            DocumentType = "PDF",
            FileAssetId = asset.Id,
            Sha256 = asset.Sha256,
            PermanentUrl = "https://documents.example.test/invoice.pdf",
            CreatedAt = fixture.Now
        };
        var stopped = NewDeliveryJob(seed, $"{InvoicingJobTypes.MarketplaceDelivery}:{invoice.Id}:{seed.Package.Id}:recovery:2:1", $$"""{"invoiceId":"{{invoice.Id}}","packageId":"{{seed.Package.Id}}"}""", JobStatus.ManualReview);
        await SeedAsync(seed, db => { db.Invoices.Add(invoice); db.MarketplaceDeliveryStates.Add(state); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); db.IntegrationJobs.Add(stopped); });

        try
        {
            await using (var db = fixture.CreateContext())
            {
                var processor = NewProcessor(db, null, new Dictionary<string, string?>
                {
                    ["FeatureFlags:ExternalWrites"] = "true",
                    ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = "true"
                });
                Assert.True((await processor.ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "audit-recovery-beside-review", CancellationToken.None)).Succeeded);
            }

            await using var verification = fixture.CreateContext();
            var job = Assert.Single(await verification.IntegrationJobs.Where(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery).ToListAsync());
            Assert.Equal(stopped.Id, job.Id);
            Assert.Equal(JobStatus.ManualReview, job.Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Scan 13 Nov 2026: on Trendyol and Shopify an open delivery (UNKNOWN, RETRYABLE_FAILURE ...) was queued again every
    // five minutes with no end. The recovery now counts as an automatic attempt: it waits for its backoff, and once the
    // attempts are used up the invoice goes to review and no job is queued.
    [PostgreSqlFact]
    public async Task DueScan_RecoveryOfAnOpenDeliveryBacksOffAndGoesToReviewWhenItsAttemptsAreUsedUp()
    {
        var seed = NewSeed("audit-recovery-capped");
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.MarketplacePending);
        var state = NewConfirmedDeliveryState(seed, invoice);
        state.Status = "UNKNOWN";
        state.ExternalReference = null;
        state.CompletedAt = null;
        state.UpdatedAt = fixture.Now.AddMinutes(-3);
        var asset = NewFileAsset(seed.Tenant.Id);
        var document = new InvoiceDocument
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            InvoiceId = invoice.Id,
            DocumentType = "PDF",
            FileAssetId = asset.Id,
            Sha256 = asset.Sha256,
            PermanentUrl = "https://documents.example.test/invoice.pdf",
            CreatedAt = fixture.Now
        };
        await SeedAsync(seed, db => { db.Invoices.Add(invoice); db.MarketplaceDeliveryStates.Add(state); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); });

        async Task ScanAsync(string correlationId)
        {
            await using var db = fixture.CreateContext();
            var processor = NewProcessor(db, null, new Dictionary<string, string?>
            {
                ["FeatureFlags:ExternalWrites"] = "true",
                ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = "true"
            });
            Assert.True((await processor.ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", correlationId, CancellationToken.None)).Succeeded);
        }

        async Task CancelDeliveryJobsAsync()
        {
            await using var db = fixture.CreateContext();
            foreach (var job in await db.IntegrationJobs.Where(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery).ToListAsync())
                job.Status = JobStatus.Cancelled;
            await db.SaveChangesAsync();
        }

        try
        {
            // The first recovery is queued and counted.
            await ScanAsync("audit-recovery-capped-1");
            await using (var verification = fixture.CreateContext())
            {
                Assert.Single(await verification.IntegrationJobs.Where(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery).ToListAsync());
                var counted = await verification.Invoices.SingleAsync(item => item.Id == invoice.Id);
                Assert.Equal(1, counted.DeliveryRetryAttempts);
                // The next one waits for the first backoff (15 minutes) from the scan's own clock.
                Assert.True(counted.DeliveryRetryNextAt > fixture.Now + InvoiceDeliveryAutoRetryPolicy.DelayAfter(1)!.Value - TimeSpan.FromMinutes(1));
            }

            // Before its backoff ends no second recovery is queued.
            await CancelDeliveryJobsAsync();
            await ScanAsync("audit-recovery-capped-2");
            await using (var verification = fixture.CreateContext())
                Assert.Equal(0, await verification.IntegrationJobs.CountAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery && job.Status != JobStatus.Cancelled));

            // Attempts used up: the invoice goes to review, where only the owner's "Tekrar Gönder" sends it.
            await using (var db = fixture.CreateContext())
            {
                var stored = await db.Invoices.SingleAsync(item => item.Id == invoice.Id);
                stored.DeliveryRetryAttempts = InvoiceDeliveryAutoRetryPolicy.MaxAttempts;
                stored.DeliveryRetryNextAt = null;
                await db.SaveChangesAsync();
            }
            await ScanAsync("audit-recovery-capped-3");
            await using (var verification = fixture.CreateContext())
            {
                Assert.Equal(0, await verification.IntegrationJobs.CountAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery && job.Status != JobStatus.Cancelled));
                var reviewed = await verification.Invoices.SingleAsync(item => item.Id == invoice.Id);
                Assert.Equal(InvoiceStatus.ManualReview, reviewed.Status);
                Assert.Equal(InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted, reviewed.LastErrorCode);
                Assert.True(InvoiceMarketplaceRetryPolicy.CanRetryDelivery(reviewed.Status, reviewed.LastErrorCode));
            }
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Scan 2 Dec 2026, SF-6: an uncertain n11 delivery whose automatic resends are used up (or whose invoice is past the
    // 14-day window) was dropped by the recovery before its exhausted check, so the invoice waited with no try left and
    // no bell. It goes to review like every other exhausted recovery, and no job is queued.
    [PostgreSqlFact]
    public async Task DueScan_AnExhaustedUncertainN11DeliveryGoesToReview()
    {
        var seed = NewSeed("audit-uncertain-exhausted");
        seed.Marketplace.SettingsJson = """{"ExternalWritesEnabled":true}""";
        seed.Marketplace.PlatformCode = "N11";
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.MarketplacePending);
        invoice.IssuedAt = fixture.Now.AddDays(-20);
        var state = NewConfirmedDeliveryState(seed, invoice);
        state.Status = "UNKNOWN";
        state.ExternalReference = null;
        state.CompletedAt = null;
        state.UpdatedAt = fixture.Now.AddMinutes(-3);
        // The state of this very delivery (its identity), as the delivery job wrote it.
        state.RequestHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            InvoiceMarketplaceRetryPolicy.DeliveryIdentity(invoice.Id, seed.Package.ExternalPackageId, invoice.InvoiceNumber))));
        var asset = NewFileAsset(seed.Tenant.Id);
        var document = new InvoiceDocument
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            InvoiceId = invoice.Id,
            DocumentType = "PDF",
            FileAssetId = asset.Id,
            Sha256 = asset.Sha256,
            PermanentUrl = "https://documents.example.test/invoice.pdf",
            CreatedAt = fixture.Now
        };
        await SeedAsync(seed, db => { db.Invoices.Add(invoice); db.MarketplaceDeliveryStates.Add(state); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); });
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var processor = NewProcessor(db, null, new Dictionary<string, string?>
                {
                    ["FeatureFlags:ExternalWrites"] = "true",
                    ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = "true"
                });
                Assert.True((await processor.ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "audit-uncertain-exhausted", CancellationToken.None)).Succeeded);
            }
            await using var verification = fixture.CreateContext();
            Assert.Equal(0, await verification.IntegrationJobs.CountAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery));
            var reviewed = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == invoice.Id);
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted), (reviewed.Status, reviewed.LastErrorCode));
            Assert.Equal("UNKNOWN", (await verification.MarketplaceDeliveryStates.AsNoTracking().SingleAsync(item => item.Id == state.Id)).Status);

            // Review of 2 Dec 2026: the owner's "Tekrar Gönder" works from that review. The panel offers it (deliveryRetry),
            // the job sends the link at once as the owner's own action, past the 14-day window, and the invoice leaves review.
            Guid retryJobId;
            await using (var db = fixture.CreateContext())
            {
                var service = NewBillingService(db, null, DeliveryWritesOn);
                var view = (await service.GetAsync(seed.Tenant.Id, invoice.Id, CancellationToken.None)).Value!;
                Assert.NotNull(view.DeliveryRetry);
                Assert.Contains(InvoiceJobCommands.RetryDeliveryAction, view.AllowedActions);
                var retry = await service.RetryDeliveryAsync(seed.Tenant.Id, invoice.Id, "sf6-owner", "sf6-owner", CancellationToken.None);
                Assert.True(retry.Succeeded, retry.Error?.Message);
                retryJobId = retry.Value;
            }
            var marketplace = new SendingMarketplace();
            await using (var db = fixture.CreateContext())
            {
                var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(item => item.Id == retryJobId);
                Assert.Equal(InvoicingJobTypes.MarketplaceDelivery, job.JobType);
                var sent = await NewProcessor(db, null, new Dictionary<string, string?>(DeliveryWritesOn) { ["Marketplace:PublicBaseUrl"] = "https://panel.example.test" }, marketplace).ProcessAsync(seed.Tenant.Id, job.ConnectionId, job.JobType, job.PayloadJson, "sf6-owner-job", CancellationToken.None);
                Assert.True(marketplace.Deliveries == 1, $"{sent.Kind} {sent.ErrorCode} {sent.ErrorSummary}");
            }
            Assert.Equal(1, marketplace.Deliveries);
            await using var after = fixture.CreateContext();
            Assert.NotEqual(InvoiceStatus.ManualReview, (await after.Invoices.AsNoTracking().SingleAsync(item => item.Id == invoice.Id)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Scan of 1 Jan 2027: the first package confirmed, the second never reached because the job was refused there or the 14 days were over. The
    // panel offers the owner's "Tekrar Gönder" and it sends to the second package alone.
    [PostgreSqlTheory]
    [InlineData(InvoiceStatus.MarketplacePending, null)]
    [InlineData(InvoiceStatus.ManualReview, InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted)]
    public async Task TheOwnerSendsAgain_ToThePackageTheDeliveryNeverReached_Alone(InvoiceStatus status, string? errorCode)
    {
        var seed = NewSeed("audit-missed-owner");
        seed.Marketplace.SettingsJson = """{"ExternalWritesEnabled":true}""";
        seed.Marketplace.PlatformCode = "N11";
        var second = NewPackage(seed.Tenant.Id, seed.Marketplace.Id, seed.Order.Id, $"{seed.Package.ExternalPackageId}-2");
        var invoice = NewInvoice(seed, seed.Order.Id, status);
        invoice.LastErrorCode = errorCode;
        invoice.IssuedAt = fixture.Now.AddDays(-20);
        var state = NewConfirmedDeliveryState(seed, invoice);
        var asset = NewFileAsset(seed.Tenant.Id);
        var document = new InvoiceDocument { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, InvoiceId = invoice.Id, DocumentType = "PDF", FileAssetId = asset.Id, Sha256 = asset.Sha256, PermanentUrl = "https://documents.example.test/invoice.pdf", CreatedAt = fixture.Now };
        var refused = NewDeliveryJob(seed, $"{InvoicingJobTypes.MarketplaceDelivery}:{invoice.Id}:after-document", $"{{\"invoiceId\":\"{invoice.Id}\"}}", JobStatus.Blocked);
        await SeedAsync(seed, db => { db.ShipmentPackages.Add(second); db.Invoices.Add(invoice); db.MarketplaceDeliveryStates.Add(state); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); db.IntegrationJobs.Add(refused); });
        try
        {
            Guid retryJobId;
            await using (var db = fixture.CreateContext())
            {
                var service = NewBillingService(db, null, DeliveryWritesOn);
                Assert.Contains(InvoiceJobCommands.RetryDeliveryAction, (await service.GetAsync(seed.Tenant.Id, invoice.Id, CancellationToken.None)).Value!.AllowedActions);
                var retry = await service.RetryDeliveryAsync(seed.Tenant.Id, invoice.Id, "missed-owner", "missed-owner", CancellationToken.None);
                Assert.True(retry.Succeeded, retry.Error?.Message);
                retryJobId = retry.Value;
            }
            var marketplace = new SendingMarketplace();
            await using (var db = fixture.CreateContext())
            {
                var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(item => item.Id == retryJobId);
                var sent = await NewProcessor(db, null, new Dictionary<string, string?>(DeliveryWritesOn) { ["Marketplace:PublicBaseUrl"] = "https://panel.example.test" }, marketplace).ProcessAsync(seed.Tenant.Id, job.ConnectionId, job.JobType, job.PayloadJson, "missed-owner", CancellationToken.None);
                Assert.True(marketplace.Deliveries == 1, $"{sent.Kind} {sent.ErrorCode} {sent.ErrorSummary}");
            }
            await using var after = fixture.CreateContext();
            Assert.Equal([seed.Package.Id, second.Id], await after.MarketplaceDeliveryStates.Where(item => item.InvoiceId == invoice.Id).OrderBy(item => item.CreatedAt).Select(item => item.PackageId!.Value).ToListAsync());
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Owner decision 7 Nov 2026: a delivery job that still waits is closed when its invoice went to review or was
    // cancelled, or its delivery was confirmed, instead of waiting until someone looks. A running one is left alone.
    [PostgreSqlFact]
    public async Task DueScan_ClosesWaitingDeliveryJobsOfAnInvoiceInReviewCancelledOrConfirmed()
    {
        var seed = NewSeed("audit-waiting-closed");
        var review = NewInvoice(seed, seed.Order.Id, InvoiceStatus.ManualReview);
        var cancelledOrder = NewOrder(seed.Tenant.Id, seed.Marketplace.Id, "audit-waiting-closed-cancelled");
        var cancelled = NewInvoice(seed, cancelledOrder.Id, InvoiceStatus.Cancelled);
        var confirmedOrder = NewOrder(seed.Tenant.Id, seed.Marketplace.Id, "audit-waiting-closed-confirmed");
        var confirmed = NewInvoice(seed, confirmedOrder.Id, InvoiceStatus.MarketplacePending);
        var confirmedState = NewConfirmedDeliveryState(seed, confirmed);
        var openOrder = NewOrder(seed.Tenant.Id, seed.Marketplace.Id, "audit-waiting-closed-open");
        var open = NewInvoice(seed, openOrder.Id, InvoiceStatus.MarketplacePending);
        var reviewWaiting = NewDeliveryJob(seed, $"{InvoicingJobTypes.MarketplaceDelivery}:{review.Id}:after-document", $$"""{"invoiceId":"{{review.Id}}"}""", JobStatus.Pending);
        var reviewRunning = NewDeliveryJob(seed, $"{InvoicingJobTypes.MarketplaceDelivery}:{review.Id}:running", $$"""{"invoiceId":"{{review.Id}}"}""", JobStatus.Leased);
        var cancelledWaiting = NewDeliveryJob(seed, $"{InvoicingJobTypes.MarketplaceDelivery}:{cancelled.Id}:after-document", $$"""{"invoiceId":"{{cancelled.Id}}"}""", JobStatus.RetryScheduled);
        var confirmedWaiting = NewDeliveryJob(seed, $"{InvoicingJobTypes.MarketplaceDelivery}:{confirmed.Id}:{seed.Package.Id}:recovery:1:1", $$"""{"invoiceId":"{{confirmed.Id}}","packageId":"{{seed.Package.Id}}"}""", JobStatus.Pending);
        var openWaiting = NewDeliveryJob(seed, $"{InvoicingJobTypes.MarketplaceDelivery}:{open.Id}:after-document", $$"""{"invoiceId":"{{open.Id}}"}""", JobStatus.Pending);
        await SeedAsync(seed, db =>
        {
            db.Orders.AddRange(cancelledOrder, confirmedOrder, openOrder);
            db.Invoices.AddRange(review, cancelled, confirmed, open);
            db.MarketplaceDeliveryStates.Add(confirmedState);
            db.IntegrationJobs.AddRange(reviewWaiting, reviewRunning, cancelledWaiting, confirmedWaiting, openWaiting);
        });

        try
        {
            await using (var db = fixture.CreateContext())
                Assert.True((await NewProcessor(db, null).ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "audit-waiting-closed", CancellationToken.None)).Succeeded);

            await using var verification = fixture.CreateContext();
            async Task<IntegrationJob> Read(Guid id) => await verification.IntegrationJobs.AsNoTracking().SingleAsync(job => job.Id == id);
            var closedReview = await Read(reviewWaiting.Id);
            Assert.Equal(JobStatus.Cancelled, closedReview.Status);
            Assert.Equal(InvoiceDeliveryJobHygiene.ManualReviewClosedCode, closedReview.LastErrorCode);
            Assert.Equal(JobStatus.Leased, (await Read(reviewRunning.Id)).Status);
            var closedCancelled = await Read(cancelledWaiting.Id);
            Assert.Equal(JobStatus.Cancelled, closedCancelled.Status);
            Assert.Equal(InvoiceDeliveryGuardPolicy.CancelledJobCode, closedCancelled.LastErrorCode);
            var closedConfirmed = await Read(confirmedWaiting.Id);
            Assert.Equal(JobStatus.Cancelled, closedConfirmed.Status);
            Assert.Equal(InvoiceDeliveryRecoveryRules.DeliverySettledElsewhereCode, closedConfirmed.LastErrorCode);
            Assert.Equal(JobStatus.Pending, (await Read(openWaiting.Id)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Owner decision 7 Nov 2026 (live: eleven delivery jobs of a cancelled invoice in review since 13 Oct): a stopped
    // delivery job of an invoice cancelled for good closes; one of an invoice whose cancellation is pending, or of a live
    // invoice, stays for the owner.
    [PostgreSqlFact]
    public async Task DueScan_ClosesStoppedDeliveryJobsOfAnInvoiceCancelledForGoodOnly()
    {
        var seed = NewSeed("audit-stopped-cancelled");
        var cancelled = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Cancelled);
        var pendingOrder = NewOrder(seed.Tenant.Id, seed.Marketplace.Id, "audit-stopped-cancelled-pending");
        var pending = NewInvoice(seed, pendingOrder.Id, InvoiceStatus.CancellationPending);
        var liveOrder = NewOrder(seed.Tenant.Id, seed.Marketplace.Id, "audit-stopped-cancelled-live");
        var live = NewInvoice(seed, liveOrder.Id, InvoiceStatus.MarketplaceFailed);
        var review = NewDeliveryJob(seed, $"{InvoicingJobTypes.MarketplaceDelivery}:{cancelled.Id}:{seed.Package.Id}:recovery:2:1", $$"""{"invoiceId":"{{cancelled.Id}}","packageId":"{{seed.Package.Id}}"}""", JobStatus.ManualReview);
        review.LastErrorCode = "DELIVERY_RETRY_PAYLOAD_CHANGED";
        review.CreatedAt = fixture.Now.AddDays(-25);
        var dead = NewDeliveryJob(seed, $"{InvoicingJobTypes.MarketplaceDelivery}:{cancelled.Id}:after-document", $$"""{"invoiceId":"{{cancelled.Id}}"}""", JobStatus.Dead);
        var outsideSeries = NewDeliveryJob(seed, $"hb-exchange-resend:{cancelled.Id}", $$"""{"invoiceId":"{{cancelled.Id}}"}""", JobStatus.ManualReview);
        var pendingStopped = NewDeliveryJob(seed, $"{InvoicingJobTypes.MarketplaceDelivery}:{pending.Id}:after-document", $$"""{"invoiceId":"{{pending.Id}}"}""", JobStatus.ManualReview);
        var liveStopped = NewDeliveryJob(seed, $"{InvoicingJobTypes.MarketplaceDelivery}:{live.Id}:after-document", $$"""{"invoiceId":"{{live.Id}}"}""", JobStatus.Blocked);
        await SeedAsync(seed, db =>
        {
            db.Orders.AddRange(pendingOrder, liveOrder);
            db.Invoices.AddRange(cancelled, pending, live);
            db.IntegrationJobs.AddRange(review, dead, outsideSeries, pendingStopped, liveStopped);
        });

        try
        {
            await using (var db = fixture.CreateContext())
                Assert.True((await NewProcessor(db, null).ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "audit-stopped-cancelled", CancellationToken.None)).Succeeded);
            // A second scan changes nothing.
            await using (var db = fixture.CreateContext())
                Assert.True((await NewProcessor(db, null).ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "audit-stopped-cancelled", CancellationToken.None)).Succeeded);

            await using var verification = fixture.CreateContext();
            async Task<IntegrationJob> Read(Guid id) => await verification.IntegrationJobs.AsNoTracking().SingleAsync(job => job.Id == id);
            foreach (var id in new[] { review.Id, dead.Id })
            {
                var closed = await Read(id);
                Assert.Equal(JobStatus.Cancelled, closed.Status);
                Assert.Equal(InvoiceDeliveryGuardPolicy.CancelledJobCode, closed.LastErrorCode);
                Assert.NotNull(closed.CompletedAt);
                Assert.True(await verification.IntegrationOutboxEvents.AnyAsync(outbox => outbox.TenantId == seed.Tenant.Id
                    && outbox.ResourceType == JobLeaseService.JobEventResource && outbox.AggregateId == id && outbox.AggregateVersion == closed.Version));
            }
            Assert.Equal(JobStatus.ManualReview, (await Read(outsideSeries.Id)).Status);
            Assert.Equal(JobStatus.ManualReview, (await Read(pendingStopped.Id)).Status);
            Assert.Equal(JobStatus.Blocked, (await Read(liveStopped.Id)).Status);
            var audits = await verification.AuditLogs.AsNoTracking()
                .Where(audit => audit.TenantId == seed.Tenant.Id && audit.Action == InvoiceDeliveryJobHygiene.StoppedJobClosedAuditAction).ToListAsync();
            Assert.Equal(2, audits.Count);
            Assert.Contains(audits, audit => audit.TargetId == review.Id.ToString("D") && audit.Reason.Contains("DELIVERY_RETRY_PAYLOAD_CHANGED", StringComparison.Ordinal));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private IntegrationJob NewDeliveryJob(Seed seed, string key, string payload, JobStatus status) => new IntegrationJob
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        ConnectionId = seed.Marketplace.Id,
        JobType = InvoicingJobTypes.MarketplaceDelivery,
        PayloadJson = payload,
        PayloadHash = "audit-hash",
        JobDedupKey = key,
        EffectIdempotencyKey = key,
        Status = status,
        AvailableAt = fixture.Now,
        CorrelationId = key,
        CreatedAt = fixture.Now.AddMinutes(-5),
        Version = 1
    }.Stamped();

    [PostgreSqlFact]
    public async Task ReplaceCancelledInvoice_RequiresTheProviderToReportTheCancellationAndMarksTheLinkForRemoval()
    {
        var seed = NewSeed("audit-replace");
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Completed);
        var state = NewConfirmedDeliveryState(seed, invoice);
        await SeedAsync(seed, db => { db.Invoices.Add(invoice); db.MarketplaceDeliveryStates.Add(state); });

        try
        {
            await using (var db = fixture.CreateContext())
            {
                var refused = await NewBillingService(db, new StatusProvider("ACCEPTED")).ReplaceCancelledInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "audit-replace", CancellationToken.None);
                Assert.Equal("INVOICE_NOT_CANCELLED_AT_PROVIDER", refused.Error?.Code);
                Assert.Equal(409, refused.Error?.Status);
            }
            await using (var db = fixture.CreateContext())
                Assert.Equal(InvoiceStatus.Completed, (await db.Invoices.SingleAsync(item => item.Id == invoice.Id)).Status);

            await using (var db = fixture.CreateContext())
                Assert.True((await NewBillingService(db, new StatusProvider("CANCELLED")).ReplaceCancelledInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "audit-replace", CancellationToken.None)).Succeeded);

            await using var verification = fixture.CreateContext();
            var replaced = await verification.Invoices.SingleAsync(item => item.Id == invoice.Id);
            Assert.Equal("REPLACED", replaced.SequencePurpose);
            Assert.Equal(InvoiceStatus.Cancelled, replaced.Status);
            Assert.Equal("REVOCATION_REQUIRED", (await verification.MarketplaceDeliveryStates.SingleAsync(item => item.Id == state.Id)).Status);
            Assert.True(await verification.OperationalIssues.AnyAsync(issue => issue.TenantId == seed.Tenant.Id && issue.DedupeKey == $"invoice-link-revocation:{invoice.Id:N}"));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // B14A-05 (audit 6 Dec 2026): an invoice E-Faturam refused (Rejected) is set aside for a new one only on the owner's
    // action and only when a status read at that moment says no valid document exists (29 Döküman Hatası, 405 Hatalı).
    // The record keeps its status, code and UUID, leaves the sale slot, its "could not be issued" notice closes, and the
    // next draft is a new record with its own UUID. A read of a cancellation replaces it as cancelled, as before. 105 (the
    // buyer's rejection of an issued commercial invoice), any other status and an unreadable status change nothing; nor
    // does an e-Archive (second review): every documented gibStatus, and a missing one, keeps it (the owner cancels it in
    // the portal and uses "Portalda İptal Ettim").
    [PostgreSqlTheory]
    [InlineData("TEMELFATURA", "REJECTED", "405", true, null)]
    [InlineData("TEMELFATURA", "REJECTED", "29", true, null)]
    [InlineData("EARSIVFATURA", "CANCELLED", "305", true, null)]
    [InlineData("TEMELFATURA", "REJECTED", "105", false, null)]
    [InlineData("TEMELFATURA", "PENDING", "40", false, null)]
    [InlineData("EARSIVFATURA", "REJECTED", "405", false, "REPORTED")]
    [InlineData("EARSIVFATURA", "REJECTED", "405", false, "READY_TO_BE_REPORTED")]
    [InlineData("EARSIVFATURA", "REJECTED", "29", false, null)]
    public async Task B14A05_AProviderRejectedInvoiceIsReplacedOnlyOnAFreshReadOfAFaultyDocument(string invoiceType, string canonical, string raw, bool replaced, string? gibStatus)
    {
        var cancelledRead = canonical == "CANCELLED";
        var seed = NewSeed($"b14a05-{invoiceType[..2]}-{raw}-{gibStatus?.Length}");
        seed.Order.InvoiceAddressSnapshotJson = DomesticIndividualAddress; seed.Order.Derived();
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Rejected);
        invoice.InvoiceType = invoiceType;
        invoice.LastErrorCode = $"REMOTE_STATUS_{raw}";
        var noticeKey = InvoiceProblemNoticePolicy.KeyStem(invoice.Id, InvoiceProblemNoticePolicy.State.CreationRefused) + "1";
        await SeedAsync(seed, db =>
        {
            db.OrderLines.Add(NewLine(seed.Tenant.Id, seed.Order.Id));
            db.Invoices.Add(invoice);
            db.PanelNotifications.Add(new PanelNotification { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ClientKey = noticeKey, Severity = PanelNotificationSeverities.Error, Category = "INVOICE", Title = "Fatura Oluşturulamadı", Message = "x", CreatedAt = fixture.Now, UpdatedAt = fixture.Now });
        });

        try
        {
            ServiceResult<bool> result;
            await using (var db = fixture.CreateContext())
                result = await NewBillingService(db, new StatusProvider(canonical, raw, gibStatus)).ReplaceCancelledInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "b14a05", CancellationToken.None);

            await using var verification = fixture.CreateContext();
            var stored = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == invoice.Id);
            // Never "cancelled" unless the provider says so: a refused invoice keeps its status, code and identity.
            Assert.Equal(cancelledRead ? (InvoiceStatus.Cancelled, "OPERATOR_CONFIRMED_CANCELLED_AT_PROVIDER", invoice.ExternalReference) : (InvoiceStatus.Rejected, $"REMOTE_STATUS_{raw}", invoice.ExternalReference),
                (stored.Status, stored.LastErrorCode, stored.ExternalReference));
            var notice = await verification.PanelNotifications.AsNoTracking().SingleAsync(item => item.TenantId == seed.Tenant.Id && item.ClientKey == noticeKey);
            if (!replaced)
            {
                // 8 Dec 2026: a buyer's rejection (105) is refused by its own code before any read
                // (ACommercialInvoiceTheBuyerRejected_IsNeitherReplacedNorReopenedNorSentAgain).
                Assert.Equal((raw == "105" ? InvoiceProblemNoticePolicy.BuyerRejectedRefusalCode : InvoiceProviderRejectionPolicy.NotReissuableCode, 409), (result.Error?.Code, result.Error?.Status));
                Assert.Equal(("SALE", true), (stored.SequencePurpose, stored.OrderFiscalGuarded));
                Assert.Equal(PanelNotificationSeverities.Error, notice.Severity);
                return;
            }
            Assert.True(result.Succeeded, result.Error?.Message);
            Assert.Equal(("REPLACED", false), (stored.SequencePurpose, stored.OrderFiscalGuarded));
            Assert.Equal(PanelNotificationSeverities.Info, notice.Severity);
            Assert.True(await verification.AuditLogs.AnyAsync(log => log.TenantId == seed.Tenant.Id
                && log.Action == (cancelledRead ? "INVOICE_REPLACED_AFTER_PROVIDER_CANCELLATION" : "INVOICE_REPLACED_AFTER_PROVIDER_REJECTION")));

            // The order takes a new draft: a new record, so a new UUID; the refused one is never sent again.
            var draft = await NewBillingService(verification, new LookupOnlyProvider(EInvoiceTaxpayerLookup.NotRegistered())).CreateDraftAsync(seed.Tenant.Id,
                new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), $"b14a05-new-{invoiceType[..2]}-{raw}", CancellationToken.None);
            Assert.True(draft.Succeeded, draft.Error?.Message);
            Assert.NotEqual(invoice.Id, draft.Value!.Id);
            Assert.NotEqual(InvoiceProviderIdentityPolicy.UuidFor(invoice.Id), InvoiceProviderIdentityPolicy.UuidFor(draft.Value.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // B14A-05: a refused invoice is never replaced without the provider's word: an unreadable status leaves it as it is.
    [PostgreSqlFact]
    public async Task B14A05_AProviderRejectedInvoiceStaysWhenItsStatusCannotBeRead()
    {
        var seed = NewSeed("b14a05-unreadable");
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Rejected);
        invoice.LastErrorCode = "REMOTE_STATUS_405";
        await SeedAsync(seed, db => db.Invoices.Add(invoice));

        try
        {
            await using (var db = fixture.CreateContext())
            {
                var result = await NewBillingService(db, new UnreadableStatusProvider()).ReplaceCancelledInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "b14a05-unreadable", CancellationToken.None);
                Assert.Equal("INVOICE_PROVIDER_STATUS_UNAVAILABLE", result.Error?.Code);
            }
            await using var verification = fixture.CreateContext();
            Assert.Equal("SALE", (await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == invoice.Id)).SequencePurpose);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // 8 Dec 2026: E-Faturam 105, a commercial invoice the buyer rejected. E-Faturam holds it and only an e-Archive is cancelled
    // on its portal, so the server refuses with INVOICE_BUYER_REJECTED, touching nothing and reading nothing: the portal
    // cancellation (before: a provider read, and a CANCELLED read would have replaced it), "no invoice at the provider" and a
    // resend (before: INVOICE_STATE_INVALID). The row's preview says the same.
    [PostgreSqlFact]
    public async Task ACommercialInvoiceTheBuyerRejected_IsNeitherReplacedNorReopenedNorSentAgain()
    {
        var seed = NewSeed("buyer-rejected-105");
        seed.Order.InvoiceAddressSnapshotJson = DomesticIndividualAddress; seed.Order.Derived();
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Rejected);
        invoice.InvoiceType = "TICARIFATURA";
        invoice.LastErrorCode = InvoiceProblemNoticePolicy.BuyerRejectedCode;
        await SeedAsync(seed, db =>
        {
            db.OrderLines.Add(NewLine(seed.Tenant.Id, seed.Order.Id));
            db.Invoices.Add(invoice);
        });

        try
        {
            var provider = new CountingStatusProvider("CANCELLED", "305");
            await using (var db = fixture.CreateContext())
            {
                var service = NewBillingService(db, provider);
                foreach (var result in new[]
                {
                    await service.ReplaceCancelledInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "buyer-rejected", CancellationToken.None),
                    await service.ConfirmNoRemoteInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "buyer-rejected", CancellationToken.None)
                })
                    Assert.Equal((InvoiceProblemNoticePolicy.BuyerRejectedRefusalCode, 409), (result.Error?.Code, result.Error?.Status));
                var submit = await service.EnqueueSubmitAsync(seed.Tenant.Id, invoice.Id, invoice.Version, "buyer-rejected-submit", "buyer-rejected", CancellationToken.None);
                Assert.Equal((InvoiceProblemNoticePolicy.BuyerRejectedRefusalCode, 409), (submit.Error?.Code, submit.Error?.Status));
                Assert.Contains("Manuel Fatura Ekle", submit.Error!.Message, StringComparison.Ordinal);
            }
            Assert.Equal(0, provider.Reads);
            await using var verification = fixture.CreateContext();
            var stored = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == invoice.Id);
            Assert.Equal((InvoiceStatus.Rejected, InvoiceProblemNoticePolicy.BuyerRejectedCode, "SALE", invoice.ExternalReference, invoice.Version),
                (stored.Status, stored.LastErrorCode, stored.SequencePurpose, stored.ExternalReference, stored.Version));
            Assert.False(await verification.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // B14A-05 (second review), through the production entry points (owner's replacement → scheduler → invoice scan job →
    // status read job → processor): a replaced refused invoice is read once a day for 30 days; a read that is no longer a
    // refusal (here 205 accepted) puts it in the owner's review with a notice (two valid invoices may exist). A refused
    // read keeps watching; a record replaced more than 30 days ago is not read any more.
    [PostgreSqlFact]
    public async Task B14A05_AReplacedRefusedInvoiceIsReadDailyAndANowValidDocumentAlertsTheOwner()
    {
        var seed = NewSeed("b14a05-watch");
        var clock = new WatchClock(fixture.Now);
        seed.Order.InvoiceAddressSnapshotJson = DomesticIndividualAddress; seed.Order.Derived();
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Rejected);
        invoice.InvoiceType = "TEMELFATURA";
        invoice.LastErrorCode = "REMOTE_STATUS_405";
        var stale = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Rejected);
        stale.InvoiceType = "TEMELFATURA";
        stale.LastErrorCode = "REMOTE_STATUS_405";
        stale.SequencePurpose = "REPLACED";
        stale.IdempotencyKey = $"replaced:{stale.Id:N}";
        stale.OrderFiscalGuarded = false;
        await SeedAsync(seed, db =>
        {
            db.Invoices.AddRange(invoice, stale);
            db.AuditLogs.Add(new AuditLog { TenantId = seed.Tenant.Id, Action = InvoiceProviderRejectionPolicy.ReplacedAuditAction, TargetType = "Invoice", TargetId = stale.Id.ToString("D"), Reason = "b14a05-stale", CorrelationId = "b14a05-stale", CreatedAt = fixture.Now.AddDays(-31) });
        });

        try
        {
            await using (var db = fixture.CreateContext())
                Assert.True((await NewBillingService(db, new StatusProvider("REJECTED", "405")).ReplaceCancelledInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "b14a05-watch", CancellationToken.None)).Succeeded);

            // Day 1: the read fails (a 5xx that uses up its attempts): nothing known about the record changes and the watch
            // stays (third review).
            Assert.Equal(1, await RunInvoiceScanAndWatchReadsAsync(seed, clock, new UnreadableStatusProvider(), JobCompletionKind.Retry, JobStatus.Dead));
            await using (var db = fixture.CreateContext())
            {
                var afterFailure = await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == invoice.Id);
                Assert.Equal((InvoiceStatus.Rejected, "REMOTE_STATUS_405"), (afterFailure.Status, afterFailure.LastErrorCode));
            }
            // The same day queues no second read.
            Assert.Equal(0, await RunInvoiceScanAndWatchReadsAsync(seed, clock, new StatusProvider("REJECTED", "405")));

            // Day 2: read again; the provider still refuses it, the watch goes on.
            clock.NextDay();
            Assert.Equal(1, await RunInvoiceScanAndWatchReadsAsync(seed, clock, new StatusProvider("REJECTED", "405")));
            await using (var db = fixture.CreateContext())
                Assert.Equal(InvoiceStatus.Rejected, (await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == invoice.Id)).Status);

            // Day 3: the provider now shows the document as valid.
            clock.NextDay();
            Assert.Equal(1, await RunInvoiceScanAndWatchReadsAsync(seed, clock, new StatusProvider("ACCEPTED", "205"), JobCompletionKind.ManualReview));

            await using var verification = fixture.CreateContext();
            var stored = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == invoice.Id);
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceProviderRejectionPolicy.RejectedNowAcceptedCode, "REPLACED"), (stored.Status, stored.LastErrorCode, stored.SequencePurpose));
            var stem = InvoiceProblemNoticePolicy.KeyStem(invoice.Id, InvoiceProblemNoticePolicy.State.ReviewRequired);
            var notice = Assert.Single(await verification.PanelNotifications.AsNoTracking().Where(item => item.TenantId == seed.Tenant.Id && item.ClientKey.StartsWith(stem)).ToListAsync());
            Assert.Contains(notice.Severity, InvoiceProblemNoticePolicy.OpenSeverities);
            // Never written to the provider; the stale record was never read.
            Assert.False(await verification.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id && job.PayloadJson.Contains(stale.Id.ToString())));
            // Once in review the watch stops.
            Assert.Equal(0, await RunInvoiceScanAndWatchReadsAsync(seed, clock, new StatusProvider("ACCEPTED", "205")));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // The scheduler's pass, the tenant's invoice scan job it queued, then every status read job that scan queued, each run
    // by the invoice processor as the worker runs it. Returns the number of watch reads run.
    private async Task<int> RunInvoiceScanAndWatchReadsAsync(Seed seed, WatchClock clock, IInvoiceProviderPort provider, JobCompletionKind expected = JobCompletionKind.Succeeded, JobStatus finalStatus = JobStatus.Succeeded)
    {
        await using (var db = fixture.CreateContext())
        {
            await db.IntegrationJobs.Where(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceDueScan).ExecuteDeleteAsync();
            // The pass works on every tenant of the database: it is rolled back and only this tenant's scan job is kept, so no
            // policy or job reaches another process's test (PostgreSqlSharedDatabaseRaces).
            await using var transaction = await db.Database.BeginTransactionAsync();
            await PostgreSqlSharedDatabaseRaces.HoldTenantsAndConnectionsAsync(db);
            await new ScheduledJobProducer(db, fixture.TimeProvider, new ConfigurationBuilder().Build()).EnqueueDueAsync(CancellationToken.None);
            var queued = await db.IntegrationJobs.AsNoTracking().SingleAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceDueScan);
            await transaction.RollbackAsync();
            db.ChangeTracker.Clear();
            db.IntegrationJobs.Add(queued);
            // Another process's committed pass may have queued the same scan already; one of them is enough.
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation }) { }
        }
        await using (var db = fixture.CreateContext())
        {
            var scan = await db.IntegrationJobs.AsNoTracking().SingleAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceDueScan);
            Assert.True((await NewProcessor(db, provider, clock: clock).ProcessAsync(scan.TenantId, scan.ConnectionId, scan.JobType, scan.PayloadJson, scan.CorrelationId, CancellationToken.None)).Succeeded);
        }
        var reads = 0;
        await using (var db = fixture.CreateContext())
        {
            var watch = await db.IntegrationJobs.AsNoTracking()
                .Where(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceReconcile && job.JobDedupKey.Contains(":rejected-watch:") && job.Status == JobStatus.Pending)
                .ToListAsync();
            foreach (var job in watch)
            {
                Assert.Equal(seed.Provider.Id, job.ConnectionId);
                await using var run = fixture.CreateContext();
                Assert.Equal(expected, (await NewProcessor(run, provider, clock: clock).ProcessAsync(job.TenantId, job.ConnectionId, job.JobType, job.PayloadJson, job.CorrelationId, CancellationToken.None)).Kind);
                await run.IntegrationJobs.Where(item => item.Id == job.Id).ExecuteUpdateAsync(setter => setter.SetProperty(item => item.Status, finalStatus));
                reads++;
            }
        }
        return reads;
    }

    // The scan's and the reads' clock: it stands still, so "the same day" stays one Istanbul day when the test runs over
    // midnight, and moves only by whole days.
    private sealed class WatchClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() => now;

        public void NextDay() => now = now.AddDays(1);
    }

    // B14A-05 (third review): a watch whose reads fail three days in a row tells the owner once (a notice; its operational
    // issue is the marker) and keeps reading; it never ends quietly.
    [PostgreSqlFact]
    public async Task B14A05_AWatchThatCannotReadForThreeDaysTellsTheOwnerOnceAndGoesOn()
    {
        var seed = NewSeed("b14a05-unreadable-watch");
        var clock = new WatchClock(fixture.Now);
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Rejected);
        invoice.InvoiceType = "TEMELFATURA";
        invoice.LastErrorCode = "REMOTE_STATUS_405";
        await SeedAsync(seed, db => db.Invoices.Add(invoice));

        try
        {
            await using (var db = fixture.CreateContext())
                Assert.True((await NewBillingService(db, new StatusProvider("REJECTED", "405")).ReplaceCancelledInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "b14a05-unreadable", CancellationToken.None)).Succeeded);
            var key = $"invoice-rejected-watch-unreadable:{invoice.Id:N}";
            for (var day = 1; day <= 3; day++)
            {
                Assert.Equal(1, await RunInvoiceScanAndWatchReadsAsync(seed, clock, new UnreadableStatusProvider(), JobCompletionKind.Retry, JobStatus.Dead));
                await using (var db = fixture.CreateContext())
                    Assert.False(await db.OperationalIssues.AnyAsync(issue => issue.TenantId == seed.Tenant.Id && issue.DedupeKey == key), $"day {day}");
                clock.NextDay();
            }
            // Day 4: three failed days in a row: the owner is told, and the record is still read.
            Assert.Equal(1, await RunInvoiceScanAndWatchReadsAsync(seed, clock, new UnreadableStatusProvider(), JobCompletionKind.Retry, JobStatus.Dead));
            clock.NextDay();
            // Day 5: not told twice.
            Assert.Equal(1, await RunInvoiceScanAndWatchReadsAsync(seed, clock, new UnreadableStatusProvider(), JobCompletionKind.Retry, JobStatus.Dead));

            await using var verification = fixture.CreateContext();
            Assert.Equal(1, await verification.OperationalIssues.CountAsync(issue => issue.TenantId == seed.Tenant.Id && issue.DedupeKey == key));
            var stem = InvoiceProblemNoticePolicy.KeyStem(invoice.Id, InvoiceProblemNoticePolicy.State.ResultUnknown);
            var notice = Assert.Single(await verification.PanelNotifications.AsNoTracking().Where(item => item.TenantId == seed.Tenant.Id && item.ClientKey.StartsWith(stem)).ToListAsync());
            Assert.Contains("üç gündür", notice.Message, StringComparison.Ordinal);
            var stored = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == invoice.Id);
            Assert.Equal((InvoiceStatus.Rejected, "REMOTE_STATUS_405"), (stored.Status, stored.LastErrorCode));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // B14A-05 (third review): the read queued by the owner's click on the order's one refused invoice fails: the record
    // keeps its provider code, so its "Sağlayıcı Reddetti" action (REMOTE_STATUS_*) stays and it is not stuck.
    [PostgreSqlFact]
    public async Task B14A05_AFailedReadAfterTheOwnersClickKeepsTheRefusedInvoicesCode()
    {
        var seed = NewSeed("b14a05-click-failed-read");
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Rejected);
        invoice.InvoiceType = "TEMELFATURA";
        invoice.LastErrorCode = "REMOTE_STATUS_405";
        await SeedAsync(seed, db => db.Invoices.Add(invoice));

        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Equal(InvoiceProviderRejectionPolicy.RejectedNowAcceptedCode,
                    (await NewBillingService(db, new StatusProvider("ACCEPTED", "205")).ReplaceCancelledInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "b14a05-click", CancellationToken.None)).Error?.Code);
            await using (var db = fixture.CreateContext())
            {
                var read = await db.IntegrationJobs.AsNoTracking().SingleAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceReconcile);
                Assert.Equal(JobCompletionKind.Retry, (await NewProcessor(db, new UnreadableStatusProvider()).ProcessAsync(read.TenantId, read.ConnectionId, read.JobType, read.PayloadJson, read.CorrelationId, CancellationToken.None)).Kind);
            }
            await using var verification = fixture.CreateContext();
            var stored = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == invoice.Id);
            Assert.Equal((InvoiceStatus.Rejected, "REMOTE_STATUS_405", "SALE"), (stored.Status, stored.LastErrorCode, stored.SequencePurpose));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // B14A-05 (third review): the order's one refused invoice reads as accepted, but the order got a manual invoice
    // document or a hand-set "uploaded" meanwhile: it is not delivered over that link; it goes to the owner's review.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task B14A05_ANowAcceptedInvoiceIsNotDeliveredOverAManualDocument(bool document)
    {
        var seed = NewSeed($"b14a05-manual-{document}");
        if (!document) seed.Package.ManualInvoiceStatus = "UPLOADED";
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Rejected);
        invoice.InvoiceType = "TEMELFATURA";
        invoice.LastErrorCode = "REMOTE_STATUS_405";
        await SeedAsync(seed, db =>
        {
            db.Invoices.Add(invoice);
            if (document)
                db.ManualOrderInvoiceDocuments.Add(new ManualOrderInvoiceDocument { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, OrderId = seed.Order.Id, PackageId = seed.Package.Id, ConnectionId = seed.Marketplace.Id, IdempotencyKey = $"b14a05-manual:{Guid.NewGuid():N}", DocumentType = "LINK", DocumentUrl = "https://example.invalid/manual.pdf", Status = "ACTIVE", CreatedAt = fixture.Now, UpdatedAt = fixture.Now });
        });

        try
        {
            await using (var db = fixture.CreateContext())
                Assert.True((await NewProcessor(db, new StatusProvider("ACCEPTED", "205")).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceReconcile,
                    $"{{\"invoiceId\":\"{invoice.Id}\"}}", "b14a05-manual", CancellationToken.None)).Succeeded);

            await using var verification = fixture.CreateContext();
            var stored = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == invoice.Id);
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceDeliveryRecoveryRules.ManualDocumentPresentCode), (stored.Status, stored.LastErrorCode));
            Assert.False(await verification.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id
                && (job.JobType == InvoicingJobTypes.InvoiceDocumentFetch || job.JobType == InvoicingJobTypes.MarketplaceDelivery)));
            Assert.True(await verification.PanelNotifications.AnyAsync(item => item.TenantId == seed.Tenant.Id
                && item.ClientKey.StartsWith(InvoiceProblemNoticePolicy.KeyStem(invoice.Id, InvoiceProblemNoticePolicy.State.ReviewRequired))));

            // (Fourth review) the owner cancels the surplus invoice on the portal: "Portalda İptal Ettim" replaces it only
            // on a fresh cancelled read, never on a valid one.
            Assert.Equal("INVOICE_NOT_CANCELLED_AT_PROVIDER",
                (await NewBillingService(verification, new StatusProvider("ACCEPTED", "205")).ReplaceCancelledInvoiceAsync(seed.Tenant.Id, seed.Order.Id, $"b14a05-manual-keep-{document}", CancellationToken.None)).Error?.Code);
            Assert.True((await NewBillingService(verification, new StatusProvider("CANCELLED", "305")).ReplaceCancelledInvoiceAsync(seed.Tenant.Id, seed.Order.Id, $"b14a05-manual-cancel-{document}", CancellationToken.None)).Succeeded);
            await using var after = fixture.CreateContext();
            var replaced = await after.Invoices.AsNoTracking().SingleAsync(item => item.Id == invoice.Id);
            Assert.Equal((InvoiceStatus.Cancelled, "REPLACED"), (replaced.Status, replaced.SequencePurpose));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // B14A-05 (second review): the owner's "Sağlayıcı Reddetti" on the order's one refused invoice that the provider now
    // reads as accepted opens no second invoice; a status read is queued, and its job takes the invoice on the accepted
    // path (document, then delivery): one invoice, no "two invoices" alarm.
    [PostgreSqlFact]
    public async Task B14A05_TheOrdersOneRefusedInvoiceNowAcceptedContinuesAsAccepted()
    {
        var seed = NewSeed("b14a05-sale-accepted");
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Rejected);
        invoice.InvoiceType = "TEMELFATURA";
        invoice.LastErrorCode = "REMOTE_STATUS_405";
        await SeedAsync(seed, db => db.Invoices.Add(invoice));

        try
        {
            await using (var db = fixture.CreateContext())
            {
                var refused = await NewBillingService(db, new StatusProvider("ACCEPTED", "205")).ReplaceCancelledInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "b14a05-sale", CancellationToken.None);
                Assert.Equal((InvoiceProviderRejectionPolicy.RejectedNowAcceptedCode, 409), (refused.Error?.Code, refused.Error?.Status));
            }
            await using (var db = fixture.CreateContext())
            {
                var read = await db.IntegrationJobs.AsNoTracking().SingleAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceReconcile);
                Assert.True((await NewProcessor(db, new StatusProvider("ACCEPTED", "205")).ProcessAsync(read.TenantId, read.ConnectionId, read.JobType, read.PayloadJson, read.CorrelationId, CancellationToken.None)).Succeeded);
            }

            await using var verification = fixture.CreateContext();
            var stored = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == invoice.Id);
            Assert.Equal((InvoiceStatus.Accepted, (string?)null, "SALE"), (stored.Status, stored.LastErrorCode, stored.SequencePurpose));
            Assert.True(await verification.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceDocumentFetch));
            Assert.False(await verification.PanelNotifications.AnyAsync(item => item.TenantId == seed.Tenant.Id
                && item.ClientKey.StartsWith(InvoiceProblemNoticePolicy.KeyStem(invoice.Id, InvoiceProblemNoticePolicy.State.ReviewRequired))));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // B14A-05 (after review): the replaced refused invoice's link on an n11 package is set aside like a cancelled one's when
    // the seller reopens the package ("Fatura Bekliyor"), so the package takes the new invoice.
    [PostgreSqlFact]
    public async Task B14A05_AReplacedRefusedInvoicesLinkIsSetAsideWhenThePackageIsReopened()
    {
        var seed = NewSeed("b14a05-reopen");
        seed.Marketplace.PlatformCode = "N11";
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Rejected);
        invoice.InvoiceType = "TEMELFATURA";
        invoice.LastErrorCode = "REMOTE_STATUS_405";
        var state = NewConfirmedDeliveryState(seed, invoice);
        await SeedAsync(seed, db => { db.Invoices.Add(invoice); db.MarketplaceDeliveryStates.Add(state); });

        try
        {
            await using (var db = fixture.CreateContext())
                Assert.True((await NewBillingService(db, new StatusProvider("REJECTED", "405")).ReplaceCancelledInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "b14a05-reopen", CancellationToken.None)).Succeeded);
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(MarketplaceInvoiceLinkRevocationPolicy.Required, (await db.MarketplaceDeliveryStates.AsNoTracking().SingleAsync(item => item.Id == state.Id)).Status);
                var package = await db.ShipmentPackages.SingleAsync(item => item.Id == seed.Package.Id);
                Assert.Equal(1, await MarketplaceInvoiceReopen.ReopenAsync(db, seed.Tenant.Id, [(package, "N11")], null, "b14a05-reopen", fixture.Now, CancellationToken.None));
                await db.SaveChangesAsync();
            }
            await using var verification = fixture.CreateContext();
            Assert.Equal(MarketplaceInvoiceLinkRevocationPolicy.Removed, (await verification.MarketplaceDeliveryStates.AsNoTracking().SingleAsync(item => item.Id == state.Id)).Status);
            Assert.Equal(MarketplaceInvoiceStatus.NotInvoiced, (await verification.ShipmentPackages.AsNoTracking().SingleAsync(item => item.Id == seed.Package.Id)).MarketplaceInvoiceStatus);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // B14A-07 (audit 6 Dec 2026): the "provider is not SHOPIFY" exception of the zero-total check never applied (the
    // provider is always E-Faturam) and is gone. The behaviour it stood beside stays: an order whose total is not positive
    // is refused at the draft on every marketplace, Shopify included; nothing is created.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", """{"vatRate":20}""")]
    [InlineData("SHOPIFY", """{"id":"gid://shopify/LineItem/1","sku":"AUDIT-SKU","quantity":1,"taxLines":[{"rate":0.2}]}""")]
    public async Task B14A07_AnOrderWithoutAPositiveTotalGetsNoDraftOnAnyMarketplace(string platformCode, string lineSnapshot)
    {
        var seed = NewSeed($"b14a07-{platformCode.ToLowerInvariant()}");
        seed.Marketplace.PlatformCode = platformCode;
        // A Shopify connection invoices only once the seller turned its switch on.
        seed.Marketplace.SettingsJson = """{"InvoiceCreationEnabled":true}""";
        seed.Order.InvoiceAddressSnapshotJson = DomesticIndividualAddress; seed.Order.Derived();
        seed.Order.GrossAmount = 0m;
        seed.Order.NetAmount = 0m;
        seed.Package.GrossAmount = 0m;
        seed.Package.NetAmount = 0m;
        var line = NewLine(seed.Tenant.Id, seed.Order.Id);
        line.SourceSnapshotJson = lineSnapshot;
        await SeedAsync(seed, db => db.OrderLines.Add(line));

        try
        {
            await using var db = fixture.CreateContext();
            var draft = await NewBillingService(db, new LookupOnlyProvider(EInvoiceTaxpayerLookup.NotRegistered())).CreateDraftAsync(seed.Tenant.Id,
                new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), $"b14a07-{platformCode}", CancellationToken.None);
            Assert.False(draft.Succeeded);
            Assert.Contains("Sipariş toplamı ve paket toplamları doğrulanamadı", draft.Error?.Message, StringComparison.Ordinal);
            await using var verification = fixture.CreateContext();
            Assert.False(await verification.Invoices.AnyAsync(invoice => invoice.TenantId == seed.Tenant.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // B14A-09 (audit 6 Dec 2026, after review): invoicing before shipment stays allowed. The preview shows exactly the sent
    // date the draft freezes (deliveryInfo.sentAt): the first recorded "shipped" status, else the package's latest status
    // time, and says so in plain words when it is the latter, so nothing is hidden.
    [PostgreSqlTheory]
    [InlineData(ShipmentPackageStatus.ReadyToShip, false, "Paket henüz kargoya verilmedi")]
    [InlineData(ShipmentPackageStatus.New, false, "Paket henüz kargoya verilmedi")]
    [InlineData(ShipmentPackageStatus.Delivered, false, "Paketin kargoya veriliş kaydı yok")]
    [InlineData(ShipmentPackageStatus.Delivered, true, null)]
    public async Task B14A09_ThePreviewShowsTheSentDateTheDraftFreezesAndSaysWhereItComesFrom(ShipmentPackageStatus packageStatus, bool shippedRecord, string? note)
    {
        var seed = NewSeed($"b14a09-{packageStatus.ToString().ToLowerInvariant()}-{shippedRecord}");
        seed.Order.InvoiceAddressSnapshotJson = DomesticIndividualAddress; seed.Order.Derived();
        seed.Package.Status = packageStatus;
        var shippedAt = fixture.Now.AddDays(-3);
        await SeedAsync(seed, db =>
        {
            db.OrderLines.Add(NewLine(seed.Tenant.Id, seed.Order.Id));
            if (shippedRecord)
                db.OrderStatusHistory.Add(new OrderStatusHistory { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, OrderId = seed.Order.Id, PackageId = seed.Package.Id, CanonicalStatus = "SHIPPED", RawStatus = "Shipped", SourceEventId = $"b14a09:{Guid.NewGuid():N}", OccurredAt = shippedAt, RecordedAt = shippedAt });
        });

        try
        {
            await using var db = fixture.CreateContext();
            var service = NewBillingService(db, new LookupOnlyProvider(EInvoiceTaxpayerLookup.NotRegistered()));
            var preview = await service.PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None);
            var draft = await service.CreateDraftAsync(seed.Tenant.Id,
                new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), $"b14a09-{packageStatus}-{shippedRecord}", CancellationToken.None);

            var item = Assert.Single(preview.Value ?? []);
            // The date never blocks the preview (its confirmability here depends on the test connection's credential only).
            Assert.DoesNotContain("gönderim", item.BlockedReason ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.True(draft.Succeeded, draft.Error?.Message);
            var frozen = await InvoiceDeliveryPolicies.FiscalSentAtAsync(db, seed.Tenant.Id, seed.Package.Id, seed.Package.StatusOccurredAt, CancellationToken.None);
            var expected = shippedRecord ? shippedAt : seed.Package.StatusOccurredAt;
            Assert.True(Math.Abs((frozen - expected).TotalMilliseconds) < 1, $"frozen {frozen:O}");
            Assert.True(Math.Abs((item.DeliverySentAt!.Value - frozen).TotalMilliseconds) < 1, $"preview {item.DeliverySentAt:O}");
            if (note is null) Assert.Null(item.DeliverySentAtNote);
            else
            {
                Assert.StartsWith(note, item.DeliverySentAtNote, StringComparison.Ordinal);
                Assert.Contains(EfaturamTurkeyTime.Day(frozen).ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture), item.DeliverySentAtNote, StringComparison.Ordinal);
            }
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task Reconcile_InvoiceCancelledAtProvider_MarksTheDeliveredLinkForRemoval()
    {
        var seed = NewSeed("audit-provider-cancel");
        var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.CancellationPending);
        var state = NewConfirmedDeliveryState(seed, invoice);
        await SeedAsync(seed, db => { db.Invoices.Add(invoice); db.MarketplaceDeliveryStates.Add(state); });

        try
        {
            await using (var db = fixture.CreateContext())
            {
                var result = await NewProcessor(db, new StatusProvider("CANCELLED")).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceReconcile,
                    $"{{\"invoiceId\":\"{invoice.Id}\"}}", "audit-provider-cancel", CancellationToken.None);
                Assert.True(result.Succeeded);
            }

            await using var verification = fixture.CreateContext();
            Assert.Equal(InvoiceStatus.Cancelled, (await verification.Invoices.SingleAsync(item => item.Id == invoice.Id)).Status);
            Assert.Equal("REVOCATION_REQUIRED", (await verification.MarketplaceDeliveryStates.SingleAsync(item => item.Id == state.Id)).Status);
            Assert.True(await verification.MarketplaceDeliveries.AnyAsync(entry => entry.InvoiceId == invoice.Id && entry.Status == "REVOCATION_REQUIRED"));
            Assert.True(await verification.OperationalIssues.AnyAsync(issue => issue.TenantId == seed.Tenant.Id && issue.Code == "INVOICE_MARKETPLACE_LINK_REVOCATION_REQUIRED"));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ConfirmWorkspace_ContinuesWithTheNextOrderAfterAnItemFailsToSave()
    {
        var seed = NewSeed("audit-confirm-batch");
        seed.Marketplace.Environment = "STAGE";
        seed.Provider.Environment = "STAGE";
        // A test environment meets the write switches like a live one (owner decision, 10 Dec 2026): both connections have theirs on.
        seed.Marketplace.SettingsJson = seed.Provider.SettingsJson = "{\"ExternalWritesEnabled\":true}";
        var secondOrder = NewOrder(seed.Tenant.Id, seed.Marketplace.Id, "audit-confirm-second");
        var secondPackage = NewPackage(seed.Tenant.Id, seed.Marketplace.Id, secondOrder.Id, "audit-confirm-second-package");
        var credential = new PlatformCredential
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            ConnectionId = seed.Provider.Id,
            CredentialType = "EMAIL_PASSWORD",
            ProtectedPayload = "test-only",
            MaskedHint = "f***@example.test",
            CreatedAt = fixture.Now
        };
        await SeedAsync(seed, db =>
        {
            db.Orders.Add(secondOrder);
            db.ShipmentPackages.Add(secondPackage);
            db.OrderLines.AddRange(NewLine(seed.Tenant.Id, seed.Order.Id), NewLine(seed.Tenant.Id, secondOrder.Id));
            db.PlatformCredentials.Add(credential);
        });

        try
        {
            var configuration = new Dictionary<string, string?> { ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = "true", ["FeatureFlags:ExternalWrites"] = "true" };
            IReadOnlyList<InvoiceWorkspacePreviewItem> preview;
            await using (var db = fixture.CreateContext())
            {
                var previewed = await NewBillingService(db, null, configuration).PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                    new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id), new(secondOrder.Id, secondPackage.Id, seed.Provider.Id)], true),
                    CancellationToken.None);
                Assert.True(previewed.Succeeded, previewed.Error?.Message);
                preview = previewed.Value!;
                Assert.All(preview, item => Assert.True(item.CanConfirm, item.BlockedReason));
            }

            var failFirstInvoice = new FailFirstInvoiceSave();
            var connectionString = Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!;
            await using (var db = TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).AddInterceptors(failFirstInvoice).Options))
            {
                var confirmed = await NewBillingService(db, null, configuration).ConfirmWorkspaceInvoicesAsync(seed.Tenant.Id,
                    new InvoiceWorkspacePreviewConfirmRequest(preview.Select(item => new InvoiceWorkspacePreviewConfirmation(item.OrderId, item.PackageId, item.ProviderConnectionId, item.PreviewDigest)).ToArray(), true),
                    "audit-confirm", "audit-confirm", CancellationToken.None);
                Assert.True(confirmed.Succeeded);
                Assert.Equal(["CONFLICT", "QUEUED"], confirmed.Value!.Items.Select(item => item.Status));
            }

            await using var verification = fixture.CreateContext();
            Assert.False(await verification.Invoices.AnyAsync(invoice => invoice.TenantId == seed.Tenant.Id && invoice.OrderId == seed.Order.Id));
            Assert.Equal(1, await verification.Invoices.CountAsync(invoice => invoice.TenantId == seed.Tenant.Id && invoice.OrderId == secondOrder.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // 16 Nov 2026 (Hepsiburada 4470000001): a Hepsiburada order with 11111111111 next to a valid VKN and a tax office is a
    // company: the order is stored Corporate, the preview shows the company and its VKN, and the taxpayer lookup decides
    // the type. Synthetic values only.
    [PostgreSqlFact]
    public async Task AHepsiburadaCompanyWithThePlaceholderIdentityIsPreviewedAsTheCompany()
    {
        var seed = NewSeed("audit-hb-corporate");
        seed.Marketplace.PlatformCode = "HEPSIBURADA";
        seed.Order.CustomerSnapshotJson = HepsiburadaCorporateBuyerTests.CorporateCustomer; seed.Order.Derived();
        seed.Order.InvoiceAddressSnapshotJson = HepsiburadaCorporateBuyerTests.CorporateInvoiceAddress; seed.Order.Derived();
        await SeedAsync(seed, db => db.OrderLines.Add(NewLine(seed.Tenant.Id, seed.Order.Id)));

        try
        {
            await using (var stored = fixture.CreateContext())
                Assert.Equal(OrderBuyerTypeView.Corporate, await stored.Orders.Where(row => row.Id == seed.Order.Id).Select(row => row.BuyerType).SingleAsync());

            foreach (var (lookup, invoiceType) in new[]
            {
                (EInvoiceTaxpayerLookup.NotRegistered(), "EARSIVFATURA"),
                (new EInvoiceTaxpayerLookup(EInvoiceTaxpayerState.Registered, "ÖRNEK TİCARET", [new("urn:mail:defaultpk@example.test", "PK")]), "TEMELFATURA")
            })
            {
                var provider = new LookupOnlyProvider(lookup);
                await using var db = fixture.CreateContext();
                var preview = await NewBillingService(db, provider).PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                    new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None);

                Assert.True(preview.Succeeded, preview.Error?.Message);
                var item = Assert.Single(preview.Value!);
                Assert.Equal(("Kurumsal", HepsiburadaCorporateBuyerTests.Vkn, "ÖRNEK TİCARET LİMİTED ŞİRKETİ", invoiceType),
                    (item.CustomerType, item.TaxIdentityNumber, item.CustomerName, item.InvoiceType));
                Assert.Equal(HepsiburadaCorporateBuyerTests.Vkn, Assert.Single(provider.TaxIds));
            }
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // The guard of 16 Nov 2026 for every marketplace: an order holding a company's VKN whose invoice would go to
    // 11111111111 is blocked at the preview and refused at the draft; nothing is created.
    [PostgreSqlFact]
    public async Task AnOrderWithACompanyVknIsNeverPreviewedOrDraftedTo11111111111()
    {
        var seed = NewSeed("audit-placeholder-guard");
        seed.Order.CustomerSnapshotJson = """{"commercial":false,"micro":false}"""; seed.Order.Derived();
        seed.Order.InvoiceAddressSnapshotJson = $$"""{"address":"Örnek Cadde No:1","firstName":"Ayşe","lastName":"Örnek","city":"Konya","district":"Selçuklu","taxNumber":"{{HepsiburadaCorporateBuyerTests.Vkn}}"}"""; seed.Order.Derived();
        await SeedAsync(seed, db => db.OrderLines.Add(NewLine(seed.Tenant.Id, seed.Order.Id)));

        try
        {
            await using var db = fixture.CreateContext();
            var service = NewBillingService(db, new LookupOnlyProvider(EInvoiceTaxpayerLookup.NotRegistered()));
            var preview = await service.PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None);
            var draft = await service.CreateDraftAsync(seed.Tenant.Id,
                new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), "audit-placeholder-guard", CancellationToken.None);

            var item = Assert.Single(preview.Value ?? []);
            Assert.False(item.CanConfirm);
            Assert.Equal(InvoiceIssuePolicy.RecipientPlaceholderForCorporate.Message, item.BlockedReason);
            Assert.Equal(InvoiceIssuePolicy.RecipientPlaceholderForCorporateCode, draft.Error?.Code);
            await using var verification = fixture.CreateContext();
            Assert.False(await verification.Invoices.AnyAsync(invoice => invoice.TenantId == seed.Tenant.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // C-11.9 (owner, 27 Nov 2026): a Trendyol order the one micro-export rule cannot call micro export or domestic (no
    // micro flag, a nested flag against the top-level one, a domestic flag read under a micro-export storefront) gets no
    // invoice type by guess: the preview cannot confirm it, the draft is refused with the reason, nothing is created.
    [PostgreSqlTheory]
    [InlineData(null, """{"commercial":false}""", "micro) yok")]
    [InlineData("TR", """{"commercial":false,"micro":false,"lines":[{"micro":true}]}""", "üst düzeyi dışında")]
    [InlineData("SA", """{"commercial":false,"micro":false,"3pByTrendyol":false}""", "(SA)")]
    public async Task AnOrderWhoseMicroExportKindIsUnknownIsNeverPreviewedForConfirmationOrDrafted(string? storefront, string customer, string reason)
    {
        var seed = NewSeed($"audit-micro-unknown-{storefront ?? "none"}");
        seed.Order.StoreFrontCode = storefront;
        seed.Order.CustomerSnapshotJson = customer; seed.Order.Derived();
        seed.Order.InvoiceAddressSnapshotJson = DomesticIndividualAddress; seed.Order.Derived();
        await SeedAsync(seed, db => db.OrderLines.Add(NewLine(seed.Tenant.Id, seed.Order.Id)));

        try
        {
            await using var db = fixture.CreateContext();
            var service = NewBillingService(db, new LookupOnlyProvider(EInvoiceTaxpayerLookup.NotRegistered()));
            var preview = await service.PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None);
            var draft = await service.CreateDraftAsync(seed.Tenant.Id,
                new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), $"audit-micro-unknown-{storefront}", CancellationToken.None);

            var item = Assert.Single(preview.Value ?? []);
            Assert.False(item.CanConfirm);
            Assert.Contains(reason, item.BlockedReason, StringComparison.Ordinal);
            Assert.Contains("tahmin edilmedi", item.BlockedReason, StringComparison.Ordinal);
            Assert.Equal(InvoiceIssuePolicy.MicroExportUnknownCode, draft.Error?.Code);
            Assert.Equal(422, draft.Error?.Status);
            Assert.Contains(reason, draft.Error!.Message, StringComparison.Ordinal);
            await using var verification = fixture.CreateContext();
            Assert.False(await verification.Invoices.AnyAsync(invoice => invoice.TenantId == seed.Tenant.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // The same orders when the rule is clear behave as before the one rule: a domestic order is previewed and drafted as
    // an e-Arşiv invoice, a micro-export order is refused for the export flow.
    [PostgreSqlTheory]
    [InlineData("TR", """{"commercial":false,"micro":false,"3pByTrendyol":false}""", null)]
    [InlineData("SA", """{"commercial":false,"micro":true,"3pByTrendyol":false}""", InvoiceIssuePolicy.ExportFlowRequiredCode)]
    [InlineData("RO", """{"commercial":false,"micro":false,"3pByTrendyol":true}""", InvoiceIssuePolicy.ExportFlowRequiredCode)]
    public async Task AClearDomesticOrMicroExportOrderIsTreatedAsBefore(string storefront, string customer, string? refusalCode)
    {
        var seed = NewSeed($"audit-micro-clear-{storefront}");
        seed.Order.StoreFrontCode = storefront;
        seed.Order.CustomerSnapshotJson = customer; seed.Order.Derived();
        seed.Order.InvoiceAddressSnapshotJson = DomesticIndividualAddress; seed.Order.Derived();
        await SeedAsync(seed, db => db.OrderLines.Add(NewLine(seed.Tenant.Id, seed.Order.Id)));

        try
        {
            await using var db = fixture.CreateContext();
            var service = NewBillingService(db, new LookupOnlyProvider(EInvoiceTaxpayerLookup.NotRegistered()));
            var preview = await service.PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None);
            var draft = await service.CreateDraftAsync(seed.Tenant.Id,
                new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), $"audit-micro-clear-{storefront}", CancellationToken.None);

            var item = Assert.Single(preview.Value ?? []);
            Assert.Equal("EARSIVFATURA", item.InvoiceType);
            if (refusalCode is null)
            {
                // The draft is made as an e-Arşiv invoice. The preview passes every fiscal gate and stops only at sending
                // readiness: this test's provider connection holds no credentials (no provider is ever called here).
                Assert.Equal("Seçilen E-Faturam bağlantısında etkin kimlik bilgisi yok.", item.BlockedReason);
                Assert.True(draft.Succeeded, draft.Error?.Message);
                Assert.Equal("EARSIVFATURA", draft.Value!.InvoiceType);
            }
            else
            {
                Assert.False(item.CanConfirm);
                Assert.Equal(InvoiceIssuePolicy.ExportFlowRequired.Message, item.BlockedReason);
                Assert.Equal(refusalCode, draft.Error?.Code);
            }
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // A draft made while the order read as domestic, whose order now reads as unknown: validating stops it with the reason
    // kept on the invoice (Doğrulama Başarısız, for the owner to review) and the submission is refused; nothing is sent,
    // the invoice is not cancelled or deleted.
    [PostgreSqlFact]
    public async Task AnExistingDraftWhoseOrderTurnedUnknownWaitsForTheOwner()
    {
        var seed = NewSeed("audit-micro-draft");
        seed.Order.StoreFrontCode = "TR";
        seed.Order.CustomerSnapshotJson = """{"commercial":false}"""; seed.Order.Derived();
        seed.Order.InvoiceAddressSnapshotJson = DomesticIndividualAddress; seed.Order.Derived();
        var draft = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Draft);
        draft.PackageId = seed.Package.Id;
        draft.ExternalReference = null;
        draft.InvoiceNumber = null;
        draft.IssuedAt = null;
        var readyOrder = NewOrder(seed.Tenant.Id, seed.Marketplace.Id, "audit-micro-draft-ready");
        readyOrder.StoreFrontCode = "TR";
        readyOrder.CustomerSnapshotJson = """{"commercial":false}"""; readyOrder.Derived();
        readyOrder.InvoiceAddressSnapshotJson = DomesticIndividualAddress; readyOrder.Derived();
        var readyPackage = NewPackage(seed.Tenant.Id, seed.Marketplace.Id, readyOrder.Id, "audit-micro-draft-ready-package");
        var ready = NewInvoice(seed, readyOrder.Id, InvoiceStatus.Ready);
        ready.PackageId = readyPackage.Id;
        ready.ExternalReference = null;
        ready.InvoiceNumber = null;
        ready.IssuedAt = null;
        await SeedAsync(seed, db =>
        {
            db.Orders.Add(readyOrder);
            db.ShipmentPackages.Add(readyPackage);
            db.OrderLines.AddRange(NewLine(seed.Tenant.Id, seed.Order.Id), NewLine(seed.Tenant.Id, readyOrder.Id));
            db.Invoices.AddRange(draft, ready);
        });

        try
        {
            await using (var db = fixture.CreateContext())
            {
                var service = NewBillingService(db, new LookupOnlyProvider(EInvoiceTaxpayerLookup.NotRegistered()));
                var validated = await service.ValidateAsync(seed.Tenant.Id, draft.Id, draft.Version, CancellationToken.None);
                Assert.Equal(InvoiceIssuePolicy.MicroExportUnknownCode, validated.Error?.Code);
                Assert.Contains("micro) yok", validated.Error!.Message, StringComparison.Ordinal);
                var submitted = await service.EnqueueSubmitAsync(seed.Tenant.Id, ready.Id, ready.Version, "audit-micro-submit", "audit-micro-submit", CancellationToken.None);
                Assert.Equal(InvoiceIssuePolicy.MicroExportUnknownCode, submitted.Error?.Code);
            }

            await using var verification = fixture.CreateContext();
            var stopped = await verification.Invoices.AsNoTracking().SingleAsync(invoice => invoice.Id == draft.Id);
            Assert.Equal((InvoiceStatus.ValidationFailed, InvoiceIssuePolicy.MicroExportUnknownCode), (stopped.Status, stopped.LastErrorCode));
            Assert.Equal(InvoiceStatus.Ready, (await verification.Invoices.AsNoTracking().SingleAsync(invoice => invoice.Id == ready.Id)).Status);
            Assert.False(await verification.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceSubmit));
            Assert.Equal(InvoiceIssuePolicy.MicroExportUnknown.Message, InvoiceIssuePolicy.DescribeValidationCode(stopped.LastErrorCode));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private const string DomesticIndividualAddress = """{"address":"Örnek Cadde No:1","firstName":"Ayşe","lastName":"Örnek","city":"Konya","district":"Selçuklu"}""";

    [PostgreSqlFact]
    public async Task ALineWhoseVatRateTrendyolDidNotReportBlocksThePreviewAndTheDraft()
    {
        var seed = NewSeed("audit-vat-unknown");
        var line = NewLine(seed.Tenant.Id, seed.Order.Id);
        line.VatRate = 0m;
        line.SourceSnapshotJson = "{\"lineId\":\"1\",\"stockCode\":\"AUDIT-SKU\",\"quantity\":1,\"lineItemPrice\":120}";
        await SeedAsync(seed, db => db.OrderLines.Add(line));

        try
        {
            await using var db = fixture.CreateContext();
            var service = NewBillingService(db);
            var preview = await service.PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None);
            var draft = await service.CreateDraftAsync(seed.Tenant.Id,
                new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), "audit-vat-unknown", CancellationToken.None);

            var item = Assert.Single(preview.Value ?? []);
            Assert.False(item.CanConfirm);
            Assert.Equal(InvoiceIssuePolicy.LineVatRateUnknownFor("TRENDYOL").Message, item.BlockedReason);
            Assert.Equal(InvoiceIssuePolicy.LineVatRateUnknownCode, draft.Error?.Code);
            await using var verification = fixture.CreateContext();
            Assert.False(await verification.Invoices.AnyAsync(invoice => invoice.TenantId == seed.Tenant.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // T-2b: every marketplace's line without a reported VAT rate stops the invoice, not only Trendyol's.
    [PostgreSqlFact]
    public async Task ALineWhoseVatRateAnotherMarketplaceDidNotReportBlocksThePreviewAndTheDraft()
    {
        foreach (var (platformCode, snapshot) in new[]
        {
            ("HEPSIBURADA", """{"lineItemId":"1","merchantSku":"AUDIT-SKU","quantity":1}"""),
            ("N11", """{"orderLineId":"1","stockCode":"AUDIT-SKU","quantity":1,"price":120}"""),
            ("PAZARAMA", """{"orderItemId":"1","quantity":1,"product":{"stockCode":"AUDIT-SKU"}}"""),
            ("SHOPIFY", """{"id":"gid://shopify/LineItem/1","sku":"AUDIT-SKU","quantity":1,"taxLines":[]}""")
        })
        {
            var seed = NewSeed($"audit-vat-unknown-{platformCode.ToLowerInvariant()}");
            seed.Marketplace.PlatformCode = platformCode;
            // Shopify's invoicing switch is off unless turned on (MarketplaceInvoiceCreationPolicy).
            if (platformCode == "SHOPIFY") seed.Marketplace.SettingsJson = """{"InvoiceCreationEnabled":true}""";
            var line = NewLine(seed.Tenant.Id, seed.Order.Id);
            line.VatRate = 0m;
            line.SourceSnapshotJson = snapshot;
            await SeedAsync(seed, db => db.OrderLines.Add(line));

            try
            {
                await using var db = fixture.CreateContext();
                var service = NewBillingService(db);
                var preview = await service.PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                    new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None);
                var draft = await service.CreateDraftAsync(seed.Tenant.Id,
                    new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), $"audit-vat-unknown-{platformCode}", CancellationToken.None);

                var item = Assert.Single(preview.Value ?? []);
                Assert.False(item.CanConfirm);
                Assert.Equal(InvoiceIssuePolicy.LineVatRateUnknownFor(platformCode).Message, item.BlockedReason);
                Assert.Equal(InvoiceIssuePolicy.LineVatRateUnknownCode, draft.Error?.Code);
                Assert.Equal(InvoiceIssuePolicy.LineVatRateUnknownFor(platformCode).Message, draft.Error?.Message);
                await using var verification = fixture.CreateContext();
                Assert.False(await verification.Invoices.AnyAsync(invoice => invoice.TenantId == seed.Tenant.Id));
            }
            finally
            {
                await DeleteTenantAsync(seed.Tenant.Id);
            }
        }
    }

    // Audit 29 Oct 2026 (G-1): a draft the provider refused before creating anything was queued again with the lines and
    // total it froze on its first day, while the preview showed the order as it is now (a line cancelled since).
    [PostgreSqlFact]
    public async Task ConfirmWorkspace_RetryOfARefusedDraftIsRedraftedFromTheOrderAfterALineWasCancelled()
    {
        var protection = new EphemeralDataProtectionProvider();
        var seed = NewRetrySeed("audit-retry-cancelled-line", out var kept, out var cancelled, out var invoice);
        kept.UnitPrice = 100m;
        cancelled.UnitPrice = 50m;
        cancelled.CancelledQuantity = 1;
        seed.Order.GrossAmount = seed.Order.NetAmount = 100m;
        seed.Package.GrossAmount = seed.Package.NetAmount = 100m;
        invoice.TaxExclusiveTotal = 125m;
        invoice.TaxTotal = 25m;
        invoice.PayableTotal = 150m;
        invoice.Note = InvoiceAmounts.TurkishInvoiceNote(150m);
        var waitingJob = NewSubmitJob(seed, invoice, JobStatus.RetryScheduled);
        await SeedRetryAsync(seed, kept, cancelled, invoice, protection, frozenLines: [(kept, 100m), (cancelled, 50m)],
            attemptOutcome: "FAILED", extra: db => db.IntegrationJobs.Add(waitingJob));

        try
        {
            var item = await PreviewAndConfirmRetryAsync(seed, invoice, protection, expectedPayable: 100m);
            Assert.Equal(("QUEUED", "SUBMIT_RETRY"), (item.Status, item.Action));
            Assert.NotEqual(invoice.Id, item.InvoiceId);

            await using var verification = fixture.CreateContext();
            // The refused draft keeps its frozen lines for audit but leaves the order's sale slot and is never sent.
            var retired = await verification.Invoices.SingleAsync(row => row.Id == invoice.Id);
            Assert.Equal(("REPLACED", InvoiceStatus.CancelledLocal, false), (retired.SequencePurpose, retired.Status, retired.OrderFiscalGuarded));
            Assert.Equal(InvoiceWorkspaceWorkflow.RedraftedFromOrderCode, retired.LastErrorCode);
            Assert.Equal(150m, await verification.InvoiceLines.Where(row => row.InvoiceId == invoice.Id).SumAsync(row => row.LineTotal));
            Assert.Equal(JobStatus.Cancelled, (await verification.IntegrationJobs.SingleAsync(row => row.Id == waitingJob.Id)).Status);
            // K2: the job screens hear that the old draft's send was stopped.
            Assert.Equal(1, await verification.IntegrationOutboxEvents.CountAsync(row => row.ResourceType == "jobs" && row.AggregateId == waitingJob.Id));
            Assert.True(await verification.AuditLogs.AnyAsync(log => log.TenantId == seed.Tenant.Id && log.Action == "INVOICE_UNSENT_DRAFT_REDRAFTED"
                && log.TargetId == invoice.Id.ToString("D")));

            // The one sale invoice of the order carries what the preview showed, and it is the one queued.
            var sale = await verification.Invoices.SingleAsync(row => row.TenantId == seed.Tenant.Id && row.OrderId == seed.Order.Id && row.SequencePurpose == "SALE");
            Assert.Equal(item.InvoiceId, sale.Id);
            Assert.Equal((InvoiceStatus.Submitting, 100m), (sale.Status, sale.PayableTotal));
            var line = Assert.Single(await verification.InvoiceLines.Where(row => row.InvoiceId == sale.Id).ToListAsync());
            Assert.Equal((kept.Id, 1m, 100m), (line.OrderLineId!.Value, line.Quantity, line.LineTotal));
            Assert.True(await verification.InvoicePartySnapshots.AnyAsync(row => row.InvoiceId == sale.Id && row.Role == "RECEIVER"));
            var job = await verification.IntegrationJobs.SingleAsync(row => row.Id == item.JobId);
            Assert.Equal((InvoicingJobTypes.InvoiceSubmit, JobStatus.Pending), (job.JobType, job.Status));
            Assert.Contains(sale.Id.ToString(), job.PayloadJson, StringComparison.Ordinal);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // A refusal for the recipient's data (a missing district, a wrong tax number) is fixed on the marketplace and synced;
    // the retry must carry the corrected receiver, not the one frozen with the refused draft.
    [PostgreSqlFact]
    public async Task ConfirmWorkspace_RetryOfARefusedDraftTakesTheReceiverCorrectedSince()
    {
        var protection = new EphemeralDataProtectionProvider();
        var seed = NewRetrySeed("audit-retry-receiver", out var first, out var second, out var invoice);
        invoice.Status = InvoiceStatus.Rejected;
        invoice.LastErrorCode = "EFATURAM_FISCAL_PAYLOAD_INVALID";
        await SeedRetryAsync(seed, first, second, invoice, protection, frozenLines: [(first, 60m), (second, 60m)], attemptOutcome: "FAILED");
        await using (var db = fixture.CreateContext())
            await db.Orders.Where(order => order.Id == seed.Order.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(order => order.InvoiceAddressSnapshotJson, "{\"city\":\"Istanbul\",\"district\":\"Kadikoy\"}"));

        try
        {
            var item = await PreviewAndConfirmRetryAsync(seed, invoice, protection, expectedPayable: 120m);
            Assert.Equal(("QUEUED", "SUBMIT_RETRY"), (item.Status, item.Action));
            Assert.NotEqual(invoice.Id, item.InvoiceId);

            await using var verification = fixture.CreateContext();
            Assert.Equal(InvoiceStatus.CancelledLocal, (await verification.Invoices.SingleAsync(row => row.Id == invoice.Id)).Status);
            var sale = await verification.Invoices.SingleAsync(row => row.TenantId == seed.Tenant.Id && row.SequencePurpose == "SALE");
            Assert.Equal((item.InvoiceId, InvoiceStatus.Submitting, 120m), ((Guid?)sale.Id, sale.Status, sale.PayableTotal));
            var receiver = await verification.InvoicePartySnapshots.SingleAsync(row => row.InvoiceId == sale.Id && row.Role == "RECEIVER");
            Assert.Contains("Kadikoy", protection.CreateProtector("MarketplaceHub.InvoicePartySnapshot.v1").Unprotect(receiver.ProtectedContent), StringComparison.Ordinal);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // After an unknown result, without the owner's "Sağlayıcıda Fatura Yok" (InvoiceReplacedDraftRead), such a draft is not
    // redrafted under a new local reference, and its old amount is not sent either.
    [PostgreSqlFact]
    public async Task ConfirmWorkspace_RetryAfterAnUnknownResultStopsWhenTheAmountsNoLongerMatchThePreview()
    {
        var protection = new EphemeralDataProtectionProvider();
        var seed = NewRetrySeed("audit-retry-uncertain", out var kept, out var cancelled, out var invoice);
        cancelled.CancelledQuantity = 1;
        seed.Order.GrossAmount = seed.Order.NetAmount = 60m;
        seed.Package.GrossAmount = seed.Package.NetAmount = 60m;
        invoice.Status = InvoiceStatus.ManualReview;
        invoice.LastErrorCode = "MARKETPLACE_INVOICE_PRECHECK_FAILED";
        await SeedRetryAsync(seed, kept, cancelled, invoice, protection, frozenLines: [(kept, 60m), (cancelled, 60m)], attemptOutcome: "UNKNOWN");

        try
        {
            var item = await PreviewAndConfirmRetryAsync(seed, invoice, protection, expectedPayable: 60m);
            Assert.Equal(("BLOCKED", "REVIEW"), (item.Status, item.Action));

            await using var verification = fixture.CreateContext();
            var untouched = await verification.Invoices.SingleAsync(row => row.TenantId == seed.Tenant.Id);
            Assert.Equal((invoice.Id, InvoiceStatus.ManualReview, invoice.Version, 120m), (untouched.Id, untouched.Status, untouched.Version, untouched.PayableTotal));
            Assert.False(await verification.IntegrationJobs.AnyAsync(row => row.TenantId == seed.Tenant.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ConfirmWorkspace_RetryOfARefusedDraftWhoseOrderDidNotChangeIsQueuedAsItIs()
    {
        var protection = new EphemeralDataProtectionProvider();
        var seed = NewRetrySeed("audit-retry-unchanged", out var first, out var second, out var invoice);
        await SeedRetryAsync(seed, first, second, invoice, protection, frozenLines: [(first, 60m), (second, 60m)], attemptOutcome: "FAILED");

        try
        {
            var item = await PreviewAndConfirmRetryAsync(seed, invoice, protection, expectedPayable: 120m);
            Assert.Equal(("QUEUED", "SUBMIT_RETRY", invoice.Id), (item.Status, item.Action, item.InvoiceId));

            await using var verification = fixture.CreateContext();
            var queued = await verification.Invoices.SingleAsync(row => row.TenantId == seed.Tenant.Id);
            Assert.Equal((invoice.Id, "SALE", InvoiceStatus.Submitting, 120m), (queued.Id, queued.SequencePurpose, queued.Status, queued.PayableTotal));
            Assert.Null(queued.LastErrorCode);
            Assert.Equal([60m, 60m], await verification.InvoiceLines.Where(row => row.InvoiceId == invoice.Id).OrderBy(row => row.LineSequence).Select(row => row.LineTotal).ToListAsync());
            var job = Assert.Single(await verification.IntegrationJobs.Where(row => row.TenantId == seed.Tenant.Id).ToListAsync());
            Assert.Equal(item.JobId, job.Id);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ConfirmWorkspace_RetryNeverResendsADraftThatCarriesAProviderNumber()
    {
        var protection = new EphemeralDataProtectionProvider();
        var seed = NewRetrySeed("audit-retry-numbered", out var first, out var second, out var invoice);
        invoice.InvoiceNumber = "GIB2026000000009";
        await SeedRetryAsync(seed, first, second, invoice, protection, frozenLines: [(first, 60m), (second, 60m)], attemptOutcome: "FAILED");

        try
        {
            var item = await PreviewAndConfirmRetryAsync(seed, invoice, protection, expectedPayable: 120m);
            Assert.Equal(("BLOCKED", "REVIEW"), (item.Status, item.Action));

            await using var verification = fixture.CreateContext();
            var untouched = await verification.Invoices.SingleAsync(row => row.TenantId == seed.Tenant.Id);
            Assert.Equal((invoice.Id, InvoiceStatus.Submitting, "EFATURAM_RATE_LIMITED", invoice.Version), (untouched.Id, untouched.Status, untouched.LastErrorCode, untouched.Version));
            Assert.False(await verification.IntegrationJobs.AnyAsync(row => row.TenantId == seed.Tenant.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // A Stage order of two lines at 60 TL (120 TL) whose order-level draft the provider refused before creating
    // anything (rate limit): Submitting with a pre-provider code and no provider reference.
    private Seed NewRetrySeed(string code, out OrderLine first, out OrderLine second, out Invoice invoice)
    {
        var seed = NewSeed(code);
        seed.Marketplace.Environment = "STAGE";
        seed.Provider.Environment = "STAGE";
        // A test environment meets the write switches like a live one (owner decision, 10 Dec 2026): both connections have theirs on.
        seed.Marketplace.SettingsJson = seed.Provider.SettingsJson = "{\"ExternalWritesEnabled\":true}";
        first = NewLine(seed.Tenant.Id, seed.Order.Id);
        first.ExternalLineId = $"{code}-line-1";
        first.UnitPrice = 60m;
        second = NewLine(seed.Tenant.Id, seed.Order.Id);
        second.ExternalLineId = $"{code}-line-2";
        second.UnitPrice = 60m;
        invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Submitting);
        invoice.LastErrorCode = "EFATURAM_RATE_LIMITED";
        invoice.ExternalReference = null;
        invoice.InvoiceNumber = null;
        invoice.IdempotencyKey = $"invoice-workspace-order:{seed.Order.Id:N}";
        invoice.Version = 3;
        return seed;
    }

    // The draft as CreateDraftAsync froze it: lines, one submission attempt and the receiver read from the order.
    private async Task SeedRetryAsync(Seed seed, OrderLine first, OrderLine second, Invoice invoice, IDataProtectionProvider protection,
        (OrderLine Line, decimal Total)[] frozenLines, string attemptOutcome, Action<AppDbContext>? extra = null)
    {
        var credential = new PlatformCredential
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            ConnectionId = seed.Provider.Id,
            CredentialType = "EMAIL_PASSWORD",
            ProtectedPayload = "test-only",
            MaskedHint = "f***@example.test",
            CreatedAt = fixture.Now
        };
        var lines = frozenLines.Select((frozen, index) => new InvoiceLine
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            InvoiceId = invoice.Id,
            OrderLineId = frozen.Line.Id,
            LineSequence = index + 1,
            DescriptionSnapshot = frozen.Line.TitleSnapshot,
            SkuSnapshot = frozen.Line.Sku,
            UnitSnapshot = "ADET",
            Quantity = 1,
            UnitPrice = frozen.Total / 1.2m,
            VatRate = 20m,
            VatAmount = frozen.Total - frozen.Total / 1.2m,
            LineTotal = frozen.Total
        }).ToArray();
        var receiverJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            seed.Order.OrderNumber,
            seed.Order.CustomerSnapshotJson,
            seed.Order.InvoiceAddressSnapshotJson,
            seed.Order.ShipmentAddressSnapshotJson
        });
        var receiver = new InvoicePartySnapshot
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            InvoiceId = invoice.Id,
            Role = "RECEIVER",
            ProtectedContent = protection.CreateProtector("MarketplaceHub.InvoicePartySnapshot.v1").Protect(receiverJson),
            ContentHash = "frozen-receiver",
            CreatedAt = fixture.Now.AddDays(-1)
        };
        var attempt = new InvoiceSubmissionAttempt
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            InvoiceId = invoice.Id,
            AttemptNumber = 1,
            RequestHash = "frozen-request",
            Outcome = attemptOutcome,
            ErrorCode = attemptOutcome == "FAILED" ? "EFATURAM_RATE_LIMITED" : "INVOICE_SUBMISSION_OUTCOME_UNKNOWN",
            StartedAt = fixture.Now.AddDays(-1),
            CompletedAt = fixture.Now.AddDays(-1)
        };
        await SeedAsync(seed, db =>
        {
            db.OrderLines.AddRange(first, second);
            db.PlatformCredentials.Add(credential);
            db.Invoices.Add(invoice);
            db.InvoiceLines.AddRange(lines);
            db.InvoicePartySnapshots.Add(receiver);
            db.InvoiceSubmissionAttempts.Add(attempt);
            extra?.Invoke(db);
        });
    }

    private IntegrationJob NewSubmitJob(Seed seed, Invoice invoice, JobStatus status) => new IntegrationJob
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        ConnectionId = seed.Provider.Id,
        JobType = InvoicingJobTypes.InvoiceSubmit,
        PayloadJson = $$"""{"invoiceId":"{{invoice.Id}}"}""",
        PayloadHash = "audit-hash",
        JobDedupKey = $"{InvoicingJobTypes.InvoiceSubmit}:{invoice.Id}:frozen",
        EffectIdempotencyKey = $"{InvoicingJobTypes.InvoiceSubmit}:{invoice.Id}:frozen",
        Status = status,
        AvailableAt = fixture.Now.AddMinutes(5),
        CorrelationId = "audit-retry-frozen",
        CreatedAt = fixture.Now.AddDays(-1),
        Version = 1
    }.Stamped();

    private async Task<InvoiceWorkspaceConfirmItemResult> PreviewAndConfirmRetryAsync(Seed seed, Invoice invoice, IDataProtectionProvider protection, decimal expectedPayable)
    {
        var configuration = new Dictionary<string, string?> { ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = "true", ["FeatureFlags:ExternalWrites"] = "true" };
        InvoiceWorkspacePreviewItem preview;
        await using (var db = fixture.CreateContext())
        {
            var previewed = await NewBillingService(db, null, configuration, protection).PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None);
            Assert.True(previewed.Succeeded, previewed.Error?.Message);
            preview = Assert.Single(previewed.Value!);
            Assert.Equal(invoice.Id, preview.ExistingInvoiceId);
            Assert.Equal("SUBMIT_RETRY", preview.NextAction);
            Assert.True(preview.CanConfirm, preview.BlockedReason);
            Assert.Equal(expectedPayable, preview.PayableTotal);
        }

        await using (var db = fixture.CreateContext())
        {
            var confirmed = await NewBillingService(db, null, configuration, protection).ConfirmWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewConfirmRequest([new(preview.OrderId, preview.PackageId, preview.ProviderConnectionId, preview.PreviewDigest)], true),
                "audit-retry", "audit-retry", CancellationToken.None);
            Assert.True(confirmed.Succeeded);
            return Assert.Single(confirmed.Value!.Items);
        }
    }

    // ARC-006 (audit 6 Dec 2026): each refusal at the entry of an invoice job names itself (still Blocked, nothing sent);
    // a refusal of a step whose answer its caller ignores (the stage probe) does not name the caller's later refusal.
    [PostgreSqlFact]
    public async Task InvoiceJobs_NameTheirEntryRefusals_AndAnIgnoredStepsRefusalDoesNotLeak()
    {
        var seed = NewSeed("audit-reject-codes");
        var missing = Guid.CreateVersion7();
        var bareOrder = NewOrder(seed.Tenant.Id, seed.Marketplace.Id, "audit-reject-bare-order");
        var noPackage = NewInvoice(seed, bareOrder.Id, InvoiceStatus.Completed);
        noPackage.PackageId = null;
        var stage = NewConnection(seed.Tenant.Id, "TRENDYOL_EFATURAM", "Ravencia - Ravencia");
        stage.Environment = "STAGE";
        var probed = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Submitted);
        probed.ProviderConnectionId = stage.Id;
        probed.ExternalReference = null;
        await SeedAsync(seed, db => { db.Orders.Add(bareOrder); db.Invoices.AddRange(noPackage, probed); db.PlatformConnections.Add(stage); });
        try
        {
            async Task<JobExecutionResult> Run(Guid connectionId, string jobType, string payload)
            {
                await using var db = fixture.CreateContext();
                return await NewProcessor(db, null).ProcessAsync(seed.Tenant.Id, connectionId, jobType, payload, "audit-reject", CancellationToken.None);
            }
            var invoicePayload = $$"""{"invoiceId":"{{missing}}"}""";
            var expected = new (Guid Connection, string JobType, string Payload, string Code)[]
            {
                (seed.Marketplace.Id, InvoicingJobTypes.ConnectionTest, "{}", "INVOICE_PROVIDER_CONNECTION_NOT_FOUND"),
                (seed.Provider.Id, InvoicingJobTypes.InvoiceReconcile, invoicePayload, "INVOICE_NOT_AT_PROVIDER"),
                (seed.Provider.Id, InvoicingJobTypes.InvoiceDocumentFetch, invoicePayload, "INVOICE_NOT_AT_PROVIDER"),
                (seed.Provider.Id, InvoicingJobTypes.InvoiceCancellation, invoicePayload, "INVOICE_NOT_CANCELLABLE"),
                (seed.Marketplace.Id, InvoicingJobTypes.MarketplaceDelivery, "{not json", "INVOICE_DELIVERY_PAYLOAD_INVALID"),
                (seed.Marketplace.Id, InvoicingJobTypes.MarketplaceDelivery, invoicePayload, "INVOICE_DELIVERY_INVOICE_NOT_FOUND"),
                (seed.Marketplace.Id, InvoicingJobTypes.MarketplaceDelivery, $$"""{"invoiceId":"{{noPackage.Id}}"}""", "INVOICE_DELIVERY_NO_PACKAGE"),
            };
            foreach (var (connection, jobType, payload, code) in expected)
            {
                var result = await Run(connection, jobType, payload);
                Assert.True((JobCompletionKind.Blocked, code) == (result.Kind, result.ErrorCode), $"{jobType}: {result.Kind} {result.ErrorCode}");
                Assert.True(JobErrorMessages.Messages.ContainsKey(code), code);
            }

            // The stage probe's reconcile refuses (no provider reference) and its answer is not used; the probe then stops
            // on the invoice not being accepted: its own generic refusal, not the reconcile's code.
            var probe = await Run(stage.Id, InvoicingJobTypes.StageCapabilityProbe, $$"""{"invoiceId":"{{probed.Id}}"}""");
            Assert.Equal((JobCompletionKind.Blocked, "F4_JOB_REJECTED"), (probe.Kind, probe.ErrorCode));
            Assert.Contains(InvoicingJobTypes.StageCapabilityProbe, probe.ErrorSummary);
            // An unknown type dies as the worker's router would.
            var unknown = await Run(seed.Provider.Id, "NOT_AN_INVOICE_JOB", "{}");
            Assert.Equal((JobCompletionKind.Dead, "UNSUPPORTED_JOB_TYPE"), (unknown.Kind, unknown.ErrorCode));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private InvoicingBillingService NewBillingService(AppDbContext db, IInvoiceProviderPort? provider = null, IDictionary<string, string?>? configuration = null, IDataProtectionProvider? protection = null)
    {
        var dataProtection = protection ?? new EphemeralDataProtectionProvider();
        return InvoicingBillingServiceGraph.Create(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, null!,
            new ConfigurationBuilder().AddInMemoryCollection(configuration ?? new Dictionary<string, string?>()).Build(), fixture.TimeProvider, provider!);
    }

    private InvoicingJobProcessor NewProcessor(AppDbContext db, IInvoiceProviderPort? provider, IDictionary<string, string?>? configuration = null, IInvoiceMarketplacePort? marketplace = null, TimeProvider? clock = null) =>
        InvoicingJobProcessorGraph.Create(db, provider!, marketplace!, null!, clock ?? fixture.TimeProvider,
            new ConfigurationBuilder().AddInMemoryCollection(configuration ?? new Dictionary<string, string?>()).Build(), new EphemeralDataProtectionProvider());

    // Accepts every link it is sent; a read says nothing is there yet.
    private sealed class SendingMarketplace : IInvoiceMarketplacePort
    {
        public int Deliveries { get; private set; }

        public Task<AdapterResult<InvoiceDeliveryResult>> DeliverAsync(AdapterContext context, InvoiceDeliveryCommand command, CancellationToken cancellationToken)
        {
            Deliveries++;
            return Task.FromResult(AdapterResult<InvoiceDeliveryResult>.Success(new(command.ExternalPackageId, "Accepted"), null));
        }

        public Task<AdapterResult<InvoiceDeliveryStatus>> QueryDeliveryAsync(AdapterContext context, ExternalInvoiceDeliveryReference reference, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<InvoiceDeliveryStatus>.Success(new(reference.ExternalReference, "NotInvoiced", true)));
    }

    private sealed record Seed(Tenant Tenant, PlatformConnection Marketplace, PlatformConnection Provider, Order Order, ShipmentPackage Package, LegalEntityProfile Profile, InvoicePolicy Policy);

    private Seed NewSeed(string code)
    {
        var tenant = new Tenant
        {
            Id = Guid.CreateVersion7(),
            Code = $"{code}-{Guid.NewGuid():N}",
            DisplayName = code,
            Status = RecordStatus.Active,
            Timezone = "Europe/Istanbul",
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        var marketplace = NewConnection(tenant.Id, "TRENDYOL", "seller-audit");
        var provider = NewConnection(tenant.Id, "TRENDYOL_EFATURAM", "efaturam-audit");
        var order = NewOrder(tenant.Id, marketplace.Id, $"{code}-order");
        var profile = new LegalEntityProfile
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            Title = "audit-profile",
            ProtectedTaxId = "protected",
            MaskedTaxId = "E-Faturam",
            AddressSnapshotJson = "{}",
            ContactSnapshotJson = "{}",
            Status = "ACTIVE",
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now
        };
        var policy = new InvoicePolicy
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ProviderConnectionId = provider.Id,
            TriggerState = "MANUAL_CONFIRMED",
            PackageScope = "SHIPMENT_PACKAGE",
            DueRule = "IMMEDIATE",
            RoundingRule = "LINE_HALF_AWAY_FROM_ZERO",
            AdjustmentRule = "REJECT_OVER_ONE_KURUS",
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now
        };
        return new(tenant, marketplace, provider, order, NewPackage(tenant.Id, marketplace.Id, order.Id, $"{code}-package"), profile, policy);
    }

    private static PlatformConnection NewConnection(Guid tenantId, string platformCode, string storeId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = $"{platformCode} denetim testi",
        ExternalStoreId = storeId,
        Status = "ACTIVE",
        ApiVersion = platformCode == "TRENDYOL_EFATURAM" ? "1.0.0" : "V1"
    };

    private Order NewOrder(Guid tenantId, Guid connectionId, string externalId) => new Order
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        ExternalOrderId = externalId,
        OrderNumber = externalId,
        Currency = "TRY",
        GrossAmount = 120m,
        NetAmount = 120m,
        OrderedAt = fixture.Now.AddDays(-3),
        LastRemoteModifiedAt = fixture.Now.AddDays(-3),
        CustomerSnapshotJson = "{\"customerFirstName\":\"Test\",\"customerLastName\":\"Müşteri\",\"micro\":false}",
        ShipmentAddressSnapshotJson = "{}",
        InvoiceAddressSnapshotJson = "{}",
        DerivedStatus = "DELIVERED",
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    }.Derived();

    private ShipmentPackage NewPackage(Guid tenantId, Guid connectionId, Guid orderId, string externalId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        OrderId = orderId,
        ExternalPackageId = externalId,
        GrossAmount = 120m,
        NetAmount = 120m,
        CargoProviderExternalId = "YKMP",
        Status = ShipmentPackageStatus.Delivered,
        RawStatus = "Delivered",
        StatusOccurredAt = fixture.Now.AddDays(-1),
        MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced,
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    };

    private static OrderLine NewLine(Guid tenantId, Guid orderId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        OrderId = orderId,
        ExternalLineId = $"line-{orderId:N}",
        Sku = "AUDIT-SKU",
        TitleSnapshot = "Denetim ürünü",
        OrderedQuantity = 1,
        UnitPrice = 120m,
        VatRate = 20m,
        // Trendyol reported the rate (owner rule 7, 5 Nov 2026: a line without a reported rate is unknown).
        SourceSnapshotJson = """{"vatRate":20}""",
        RawStatus = "Delivered"
    };

    // Each issued invoice gets its own number: one issuer's numbers are unique (UX_invoices_TenantId_LegalEntityProfileId_InvoiceNumber).
    private static long invoiceNumberSeed = 100_000_000;

    private static string NextInvoiceNumber() => $"GIB2026{Interlocked.Increment(ref invoiceNumberSeed):D9}";

    private Invoice NewInvoice(Seed seed, Guid orderId, InvoiceStatus status) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        OrderId = orderId,
        OrderFiscalGuarded = true,
        ProviderConnectionId = seed.Provider.Id,
        LegalEntityProfileId = seed.Profile.Id,
        InvoicePolicyId = seed.Policy.Id,
        InvoiceType = "EARSIVFATURA",
        SequencePurpose = "SALE",
        Status = status,
        Currency = "TRY",
        TaxExclusiveTotal = 100m,
        TaxTotal = 20m,
        PayableTotal = 120m,
        Note = InvoiceAmounts.TurkishInvoiceNote(120m),
        IdempotencyKey = $"audit-invoice:{Guid.NewGuid():N}",
        ExternalReference = $"remote-{Guid.NewGuid():N}",
        InvoiceNumber = NextInvoiceNumber(),
        IssuedAt = fixture.Now.AddDays(-1),
        CreatedAt = fixture.Now.AddDays(-1),
        UpdatedAt = fixture.Now.AddDays(-1)
    };

    private MarketplaceDeliveryState NewConfirmedDeliveryState(Seed seed, Invoice invoice) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        InvoiceId = invoice.Id,
        ConnectionId = seed.Marketplace.Id,
        PackageId = seed.Package.Id,
        AttemptNumber = 1,
        ExternalIdempotencyKey = $"delivery:{invoice.Id:N}:{seed.Package.Id:N}",
        RequestHash = "audit-hash",
        DeliveryType = "LINK",
        Status = "CONFIRMED",
        ExternalReference = seed.Package.ExternalPackageId,
        CreatedAt = fixture.Now.AddDays(-1),
        UpdatedAt = fixture.Now.AddDays(-1),
        CompletedAt = fixture.Now.AddDays(-1)
    };

    private FileAsset NewFileAsset(Guid tenantId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        Classification = "INVOICE_DOCUMENT",
        RelativePath = "audit/invoice.pdf",
        MimeType = "application/pdf",
        SizeBytes = 10,
        Sha256 = new string('A', 64),
        Status = "ACTIVE",
        CreatedAt = fixture.Now
    };

    private async Task SeedAsync(Seed seed, Action<AppDbContext>? extra = null)
    {
        await using var db = fixture.CreateContext();
        db.Tenants.Add(seed.Tenant);
        db.PlatformConnections.AddRange(seed.Marketplace, seed.Provider);
        db.Orders.Add(seed.Order);
        db.ShipmentPackages.Add(seed.Package);
        db.LegalEntityProfiles.Add(seed.Profile);
        db.InvoicePolicies.Add(seed.Policy);
        extra?.Invoke(db);
        await db.SaveChangesAsync();
    }

    private async Task DeleteTenantAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AuditLogs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceDeliveries.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceDeliveryStates.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoiceDocuments.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.FileAssets.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoiceSubmissionAttempts.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoicePartySnapshots.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoiceLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Invoices.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoicePolicies.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.LegalEntityProfiles.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformCredentials.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformCapabilities.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ManualOrderInvoiceDocuments.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceInvoiceReferenceHistories.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderStatusHistory.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.SyncCursors.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        // The invoice problem notices its invoices raised (InvoiceProblemNotices) hold the tenant row.
        await db.PanelNotifications.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await PostgreSqlSharedDatabaseRaces.DeleteConnectionsAndTenantAsync(db, tenantId);
    }

    // Simulates a concurrent fiscal write: the first save that inserts an invoice fails.
    private sealed class FailFirstInvoiceSave : SaveChangesInterceptor
    {
        private bool fired;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!fired && eventData.Context!.ChangeTracker.Entries<Invoice>().Any(entry => entry.State == EntityState.Added))
            {
                fired = true;
                throw new DbUpdateException("Simulated concurrent fiscal write.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    // A status read that fails (a 5xx): nothing is known about the invoice.
    private sealed class UnreadableStatusProvider : IInvoiceProviderPort
    {
        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<InvoiceRemoteStatus>.Failure(new(AdapterErrorClass.Remote5xx, "EFATURAM_SERVER_ERROR", "E-Faturam geçici sunucu hatası verdi.", 503, null, null)));
        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    // rawStatus: the provider's own status code (E-Faturam 29, 105, 405...); the canonical status when not given.
    // A status read that counts its calls.
    private sealed class CountingStatusProvider(string canonicalStatus, string rawStatus) : IInvoiceProviderPort
    {
        public int Reads { get; private set; }
        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(AdapterResult<InvoiceRemoteStatus>.Success(new(reference.ExternalReference, rawStatus, canonicalStatus, null, null, true, null)));
        }
        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class StatusProvider(string canonicalStatus, string? rawStatus = null, string? gibStatus = null) : IInvoiceProviderPort
    {
        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<InvoiceRemoteStatus>.Success(new(reference.ExternalReference, rawStatus ?? canonicalStatus, canonicalStatus, null, null, true, gibStatus)));
        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
