using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 16 Dec 2026: an order read never takes an invoice out of its cancellation. A delivered invoice whose cancellation waited for its next
// try was moved to MarketplaceFailed when the marketplace reported the package "not invoiced", and its link was queued to be sent again;
// the waiting cancellation job, which runs only while the request stands, was then refused. What the read says about the package and the
// delivery is recorded as before.
public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    [PostgreSqlFact]
    public async Task AnOrderReadWithoutTheInvoice_LeavesAWaitingCancellationToItsJob()
    {
        var seed = NewDeliveredSeed("cancel-read-waiting", InvoiceStatus.Completed);
        var delivered = NewDeliveryState(seed, "CONFIRMED");
        await SeedAsync(seed, db => AddDelivered(db, seed, delivered));
        try
        {
            Guid jobId;
            await using (var db = fixture.CreateContext())
            {
                var queued = await NewBillingService(db, OpenWrites).EnqueueCancellationAsync(seed.Tenant.Id, seed.Invoice.Id, seed.Invoice.Version, "cancel-read", "cancel-read", CancellationToken.None);
                Assert.True(queued.Succeeded, queued.Error?.Message);
                jobId = queued.Value;
            }
            var unreachable = new ScriptedProvider { CancelError = new(AdapterErrorClass.TransientNetwork, "EFATURAM_NETWORK_ERROR", "E-Faturam ağına güvenli bağlantı kurulamadı.", null, TimeSpan.FromSeconds(5), null) };
            Assert.Equal((JobCompletionKind.Retry, "EFATURAM_NETWORK_ERROR"), Outcome(await RunLikeTheWorkerAsync(seed, jobId, unreachable)));
            Assert.Equal((InvoiceStatus.CancellationPending, "EFATURAM_NETWORK_ERROR"), await InvoiceStateAsync(seed));

            await ReadOrderWithoutTheInvoiceAsync(seed);

            Assert.Equal((InvoiceStatus.CancellationPending, "EFATURAM_NETWORK_ERROR"), await InvoiceStateAsync(seed));
            await AssertTheReadIsRecordedAndNothingIsSentAgainAsync(seed, delivered.Id);

            // Its next try: the request still stands and is sent, once.
            await using (var db = fixture.CreateContext())
                await db.IntegrationJobs.Where(job => job.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(job => job.AvailableAt, fixture.TimeProvider.GetUtcNow().AddSeconds(-1)));
            var provider = new ScriptedProvider();
            var result = await RunLikeTheWorkerAsync(seed, jobId, provider);
            Assert.True(result.Succeeded, result.ErrorCode);
            Assert.Equal(1, provider.CancelCalls);
            Assert.Equal((InvoiceStatus.CancellationPending, null), await InvoiceStateAsync(seed));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // A waiting cancellation and a cancelled invoice are the cancellation's. A refused one is not: see StillSendsTheInvoiceOfARefusedCancellationAgain.
    [PostgreSqlTheory]
    [InlineData(InvoiceStatus.CancellationPending, null)]
    [InlineData(InvoiceStatus.Cancelled, null)]
    public async Task AnOrderReadWithoutTheInvoice_MovesNoInvoiceOfACancellation(InvoiceStatus status, string? code)
    {
        var seed = NewDeliveredSeed($"cancel-read-{(int)status}", status);
        seed.Invoice.LastErrorCode = code;
        var delivered = NewDeliveryState(seed, "CONFIRMED");
        await SeedAsync(seed, db => AddDelivered(db, seed, delivered));
        try
        {
            await ReadOrderWithoutTheInvoiceAsync(seed);
            await ReadOrderWithoutTheInvoiceAsync(seed);

            Assert.Equal((status, code), await InvoiceStateAsync(seed));
            await AssertTheReadIsRecordedAndNothingIsSentAgainAsync(seed, delivered.Id);
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // The same read of a completed invoice nobody cancels: marked as missing on the marketplace and sent again, as before.
    [PostgreSqlFact]
    public async Task AnOrderReadWithoutTheInvoice_StillSendsACompletedInvoiceAgain()
    {
        var seed = NewDeliveredSeed("cancel-read-none", InvoiceStatus.Completed);
        var delivered = NewDeliveryState(seed, "CONFIRMED");
        await SeedAsync(seed, db => AddDelivered(db, seed, delivered));
        try
        {
            await ReadOrderWithoutTheInvoiceAsync(seed);

            Assert.Equal(InvoiceStatus.MarketplacePending, (await InvoiceStateAsync(seed)).Status);
            await using var verification = fixture.CreateContext();
            Assert.Equal(1, await verification.IntegrationJobs.CountAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // After a REFUSED cancellation the invoice is still valid: a marketplace that reports no invoice leads, as for a completed invoice
    // nobody cancels, to its link being sent again. It must not stay silently without its link.
    [PostgreSqlFact]
    public async Task AnOrderReadWithoutTheInvoice_StillSendsTheInvoiceOfARefusedCancellationAgain()
    {
        var seed = NewDeliveredSeed("cancel-read-refused", InvoiceStatus.CancellationRejected);
        seed.Invoice.LastErrorCode = "EFATURAM_REQUEST_REJECTED";
        var delivered = NewDeliveryState(seed, "CONFIRMED");
        await SeedAsync(seed, db => AddDelivered(db, seed, delivered));
        try
        {
            await ReadOrderWithoutTheInvoiceAsync(seed);

            Assert.Equal(InvoiceStatus.MarketplacePending, (await InvoiceStateAsync(seed)).Status);
            await using var verification = fixture.CreateContext();
            Assert.Equal(1, await verification.IntegrationJobs.CountAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // An invoice whose link the marketplace shows; both connections may write.
    private Seed NewDeliveredSeed(string code, InvoiceStatus status, string platformCode = "TRENDYOL")
    {
        var seed = NewSeed(code, status, platformCode);
        seed.Provider.SettingsJson = seed.Marketplace.SettingsJson = JsonSerializer.Serialize(new { ExternalWritesEnabled = true });
        seed.Package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Invoiced;
        seed.Package.MarketplaceInvoiceRawStatus = "Invoiced";
        seed.Package.MarketplaceInvoiceNumber = seed.Invoice.InvoiceNumber;
        seed.Package.MarketplaceInvoiceUrl = DeliveredLink(seed);
        seed.Package.MarketplaceInvoiceObservedAt = fixture.Now.AddHours(-2);
        return seed;
    }

    private static string DeliveredLink(Seed seed) => $"https://documents.example.test/{seed.Invoice.Id:N}/invoice.pdf";

    private void AddDelivered(AppDbContext db, Seed seed, MarketplaceDeliveryState delivered)
    {
        var asset = new FileAsset
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            Classification = "INVOICE_DOCUMENT",
            RelativePath = $"{seed.Invoice.Id:N}.pdf",
            OriginalNameSafe = "invoice.pdf",
            MimeType = "application/pdf",
            SizeBytes = 1,
            Sha256 = new string('A', 64),
            Status = "ACTIVE",
            CreatedAt = fixture.Now.AddDays(-1)
        };
        db.FileAssets.Add(asset);
        db.InvoiceDocuments.Add(new InvoiceDocument { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, InvoiceId = seed.Invoice.Id, DocumentType = "PDF", FileAssetId = asset.Id, Sha256 = asset.Sha256, PermanentUrl = DeliveredLink(seed), CreatedAt = asset.CreatedAt });
        db.MarketplaceDeliveryStates.Add(delivered);
    }

    // The order as the marketplace answers it once the package holds no invoice, read and saved as an order job does.
    private async Task ReadOrderWithoutTheInvoiceAsync(Seed seed, string line = "line-1", decimal quantity = 1m)
    {
        var readAt = fixture.TimeProvider.GetUtcNow();
        var remote = new RemoteOrder(seed.Order.ExternalOrderId, seed.Order.OrderNumber, seed.Order.OrderedAt, readAt, "TRY", 120m, 0m, 120m, "{}", "{}", "{}",
            [new RemoteOrderLine(line, "SKU-1", "868000000001", "Test ürün", quantity, 120m / quantity, 20m, "Delivered", """{"id":1}""")],
            [new RemotePackage(seed.Package.ExternalPackageId!, null, "Delivered", seed.Package.StatusOccurredAt, "YKMP", null, [new RemotePackageAllocation(line, quantity, 0m, quantity, quantity, 0m)],
                GrossAmount: 120m, NetAmount: 120m, Invoice: new RemotePackageInvoiceObservation("NotInvoiced", null, null, readAt))],
            "{}");
        await using var db = fixture.CreateContext();
        var service = new OrderIngestionService(db, new IssueRecorder(db), new SyncCursorStore(db), fixture.TimeProvider, NewBillingService(db, OpenWrites), new JobRunContext());
        Assert.True(await service.UpsertOrder(seed.Tenant.Id, seed.Marketplace.Id, remote, CancellationToken.None));
    }

    private async Task AssertTheReadIsRecordedAndNothingIsSentAgainAsync(Seed seed, Guid deliveryStateId)
    {
        await using var db = fixture.CreateContext();
        var package = await db.ShipmentPackages.AsNoTracking().SingleAsync(item => item.Id == seed.Package.Id);
        Assert.Equal((MarketplaceInvoiceStatus.NotInvoiced, null, null), (package.MarketplaceInvoiceStatus, package.MarketplaceInvoiceNumber, package.MarketplaceInvoiceUrl));
        Assert.Equal("REVOKED", (await db.MarketplaceDeliveryStates.AsNoTracking().SingleAsync(item => item.Id == deliveryStateId)).Status);
        Assert.Equal(0, await db.IntegrationJobs.CountAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery));
    }

    // The order read adds allocations and status history; they go before the packages, lines and orders DeleteTenantAsync deletes.
    private async Task DeleteReadTenantAsync(Seed seed)
    {
        await using (var db = fixture.CreateContext())
        {
            await db.PackageLineAllocations.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await db.OrderStatusHistory.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
        }
        await DeleteTenantAsync(seed.Tenant.Id);
    }
}
