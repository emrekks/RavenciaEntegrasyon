using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The classes InvoicingBillingService was split into, each built here on its own (not through the facade) on the same
// characterization world. Every provider or marketplace call goes to a fake that refuses a write: nothing here can send,
// cancel or deliver an invoice. Each test pins a decision the facade tests do not reach.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    private InvoiceLineResolver LineResolver(AppDbContext db, World world, IInvoiceProviderPort? provider = null) =>
        new(db, fixture.TimeProvider, provider ?? new FakeProvider(), world.Protection.CreateProtector("MarketplaceHub.InvoiceTaxIdentity.v1"));

    private InvoiceJobCommands JobCommands(AppDbContext db, World world, IDictionary<string, string?>? configuration = null) =>
        new(db, null!, new ConfigurationBuilder().AddInMemoryCollection(configuration ?? OpenWrites).Build(), fixture.TimeProvider, LineResolver(db, world));

    private MarketplaceDeliveryState DeliveryState(World world, ShipmentPackage package, Guid invoiceId, string status, int minutesAgo) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = world.Tenant.Id,
        InvoiceId = invoiceId,
        ConnectionId = world.Marketplace.Id,
        PackageId = package.Id,
        ExternalIdempotencyKey = $"direct:{Guid.NewGuid():N}",
        RequestHash = "direct",
        DeliveryType = "LINK",
        Status = status,
        ExternalReference = package.ExternalPackageId,
        CreatedAt = fixture.Now.AddMinutes(-minutesAgo),
        UpdatedAt = fixture.Now.AddDays(-1)
    };

    [PostgreSqlFact]
    public async Task InvoiceJobCommands_RefusesAReconcileACancellationAndAStageProbeItCannotRun_AndQueuesNothing()
    {
        var world = NewWorld("direct-job-commands");
        var draft = NewInvoice(world, InvoiceStatus.Draft, issued: false);
        var submittedWithoutReference = NewInvoice(world, InvoiceStatus.Submitted, issued: false);
        var eInvoice = NewInvoice(world, InvoiceStatus.Accepted, invoiceType: "TEMELFATURA");
        var ready = NewInvoice(world, InvoiceStatus.Ready, issued: false);
        // One order may hold one guarded sale invoice: the other three are unguarded records of the same order.
        foreach (var other in new[] { draft, submittedWithoutReference, eInvoice }) other.OrderFiscalGuarded = false;
        await WithWorldAsync(world, async () =>
        {
            await using var db = fixture.CreateContext();
            var commands = JobCommands(db, world);
            Assert.Equal(("INVOICE_STATE_INVALID", 409), RefusalOf(await commands.EnqueueReconcileAsync(world.Tenant.Id, draft.Id, "k1", "c", CancellationToken.None)));
            // A status read needs the provider's reference: without one the job could only fail.
            Assert.Equal(("INVOICE_REMOTE_REFERENCE_MISSING", 409), RefusalOf(await commands.EnqueueReconcileAsync(world.Tenant.Id, submittedWithoutReference.Id, "k2", "c", CancellationToken.None)));
            Assert.Equal(("RESOURCE_NOT_FOUND", 404), RefusalOf(await commands.EnqueueReconcileAsync(world.Tenant.Id, Guid.CreateVersion7(), "k3", "c", CancellationToken.None)));
            // Only an e-Archive is cancelled automatically; an e-Invoice goes through the legal objection by hand.
            var version = await ReadAsync(read => read.Invoices.Where(x => x.Id == eInvoice.Id).Select(x => x.Version).SingleAsync());
            Assert.Equal(("EINVOICE_CANCELLATION_WORKFLOW_REQUIRED", 422), RefusalOf(await commands.EnqueueCancellationAsync(world.Tenant.Id, eInvoice.Id, version, "k4", "c", CancellationToken.None)));
            // The stage probe sends a test invoice: never on a production provider account, and only the installation's own workspace asks for it.
            await using (var host = fixture.CreateContext()) await HostMarker.SetAsync(host, world.Tenant.Id);
            var readyVersion = await ReadAsync(read => read.Invoices.Where(x => x.Id == ready.Id).Select(x => x.Version).SingleAsync());
            Assert.Equal(("STAGE_INVOICE_FIXTURE_REQUIRED", 422), RefusalOf(await commands.EnqueueStageCapabilityProbeAsync(world.Tenant.Id, ready.Id, readyVersion, "k5", "c", CancellationToken.None)));
            Assert.Equal(("CONCURRENCY_CONFLICT", 412), RefusalOf(await commands.EnqueueStageCapabilityProbeAsync(world.Tenant.Id, ready.Id, readyVersion + 1, "k6", "c", CancellationToken.None)));
            await using (var host = fixture.CreateContext()) await HostMarker.ForgetAsync(host, world.Tenant.Id);

            Assert.False(await ReadAsync(read => read.IntegrationJobs.AnyAsync(x => x.TenantId == world.Tenant.Id)));
            var stored = await ReadAsync(read => read.Invoices.Where(x => x.TenantId == world.Tenant.Id).ToDictionaryAsync(x => x.Id, x => (x.Status, x.Version)));
            Assert.Equal(4, stored.Count);
            Assert.Equal((InvoiceStatus.Draft, InvoiceStatus.Submitted, InvoiceStatus.Accepted, InvoiceStatus.Ready),
                (stored[draft.Id].Status, stored[submittedWithoutReference.Id].Status, stored[eInvoice.Id].Status, stored[ready.Id].Status));
            Assert.Equal((version, readyVersion), (stored[eInvoice.Id].Version, stored[ready.Id].Version));
        }, db => db.Invoices.AddRange(draft, submittedWithoutReference, eInvoice, ready));
    }

    [PostgreSqlFact]
    public async Task InvoiceLineResolver_KeepsOnePolicyAndOneProfilePerProvider_AndANewProviderGetsAManualOne()
    {
        var world = NewWorld("direct-line-resolver");
        var secondProvider = NewConnection(world.Tenant.Id, "TRENDYOL_EFATURAM", "direct-line-resolver-second");
        await WithWorldAsync(world, async () =>
        {
            await using var db = fixture.CreateContext();
            var resolver = LineResolver(db, world);
            Assert.Equal(world.Policy.Id, (await resolver.ManualPackagePolicy(world.Tenant.Id, world.Provider.Id, CancellationToken.None)).Id);
            Assert.Equal(world.Profile.Id, (await resolver.ProviderManagedProfile(world.Tenant.Id, world.Provider.Id, CancellationToken.None)).Id);

            var created = await resolver.ManualPackagePolicy(world.Tenant.Id, secondProvider.Id, CancellationToken.None);
            Assert.Equal(("MANUAL_CONFIRMED", "SHIPMENT_PACKAGE", "IMMEDIATE", "LINE_HALF_AWAY_FROM_ZERO", "REJECT_OVER_ONE_KURUS", false),
                (created.TriggerState, created.PackageScope, created.DueRule, created.RoundingRule, created.AdjustmentRule, created.AutoSubmit));
            var profile = await resolver.ProviderManagedProfile(world.Tenant.Id, secondProvider.Id, CancellationToken.None);
            Assert.Equal(($"EFATURAM_PROVIDER:{secondProvider.Id:N}", "E-Faturam", "ACTIVE"), (profile.Title, profile.MaskedTaxId, profile.Status));
            Assert.NotEqual("PROVIDER_MANAGED", profile.ProtectedTaxId);

            // Asked again (another context): the same rows, nothing added.
            await using var again = fixture.CreateContext();
            var resolverAgain = LineResolver(again, world);
            Assert.Equal(created.Id, (await resolverAgain.ManualPackagePolicy(world.Tenant.Id, secondProvider.Id, CancellationToken.None)).Id);
            Assert.Equal(profile.Id, (await resolverAgain.ProviderManagedProfile(world.Tenant.Id, secondProvider.Id, CancellationToken.None)).Id);
            Assert.Equal(2, await ReadAsync(read => read.InvoicePolicies.CountAsync(x => x.TenantId == world.Tenant.Id)));
            Assert.Equal(2, await ReadAsync(read => read.LegalEntityProfiles.CountAsync(x => x.TenantId == world.Tenant.Id)));
        }, db => db.PlatformConnections.Add(secondProvider));
    }

    [PostgreSqlFact]
    public async Task InvoiceLinkRevocationService_WithoutAMarketplacePort_ListsTheOpenAndRemovedLinksAsNotActionable_AndRevokesNothing()
    {
        var world = NewWorld("direct-link-revocation");
        var invoice = NewInvoice(world, InvoiceStatus.Accepted);
        // One delivery state per invoice and package: each state sits on a package of its own.
        var secondPackage = NewPackage(world.Tenant.Id, world.Marketplace.Id, world.Order.Id, "direct-link-revocation-2", 0m);
        var thirdPackage = NewPackage(world.Tenant.Id, world.Marketplace.Id, world.Order.Id, "direct-link-revocation-3", 0m);
        var open = DeliveryState(world, world.Package, invoice.Id, MarketplaceInvoiceLinkRevocationPolicy.Required, minutesAgo: 30);
        var removed = DeliveryState(world, secondPackage, invoice.Id, MarketplaceInvoiceLinkRevocationPolicy.Removed, minutesAgo: 20);
        var delivered = DeliveryState(world, thirdPackage, invoice.Id, "SUCCEEDED", minutesAgo: 10);
        await WithWorldAsync(world, async () =>
        {
            await using var db = fixture.CreateContext();
            var service = new InvoiceLinkRevocationService(db, fixture.TimeProvider, marketplace: null, JobCommands(db, world));
            var tracked = await db.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoice.Id);
            var views = await service.LinkRevocationViewsAsync(tracked, CancellationToken.None);
            Assert.Equal([open.Id, removed.Id], views.Select(view => view.DeliveryStateId));
            Assert.All(views, view => Assert.Equal((MarketplaceInvoiceLinkRevocationPolicy.Automatic, false, (string?)null),
                (view.Mode, view.CanAct, view.BlockedReason)));
            Assert.Equal([world.Package.ExternalPackageId, secondPackage.ExternalPackageId], views.Select(view => view.PackageNumber));

            // A finished removal answers with its state; an open one waits for the marketplace port; a delivery that is no
            // revocation is refused; an unknown state is not found.
            var replay = await service.RevokeMarketplaceLinkAsync(world.Tenant.Id, invoice.Id, removed.Id, "k1", "c", CancellationToken.None);
            Assert.True(replay.Succeeded, replay.Error?.Message);
            Assert.Equal(MarketplaceInvoiceLinkRevocationPolicy.Removed, replay.Value!.Status);
            Assert.Equal(("INVOICE_LINK_REVOCATION_UNAVAILABLE", 503), RefusalOf(await service.RevokeMarketplaceLinkAsync(world.Tenant.Id, invoice.Id, open.Id, "k2", "c", CancellationToken.None)));
            Assert.Equal(("INVOICE_LINK_REVOCATION_NOT_REQUIRED", 409), RefusalOf(await service.RevokeMarketplaceLinkAsync(world.Tenant.Id, invoice.Id, delivered.Id, "k3", "c", CancellationToken.None)));
            Assert.Equal(("RESOURCE_NOT_FOUND", 404), RefusalOf(await service.RevokeMarketplaceLinkAsync(world.Tenant.Id, invoice.Id, Guid.CreateVersion7(), "k4", "c", CancellationToken.None)));

            Assert.Equal([(open.Id, MarketplaceInvoiceLinkRevocationPolicy.Required, 1L), (removed.Id, MarketplaceInvoiceLinkRevocationPolicy.Removed, 1L), (delivered.Id, "SUCCEEDED", 1L)],
                (await ReadAsync(read => read.MarketplaceDeliveryStates.Where(x => x.TenantId == world.Tenant.Id).OrderBy(x => x.CreatedAt)
                    .Select(x => new { x.Id, x.Status, x.Version }).ToListAsync())).Select(x => (x.Id, x.Status, x.Version)));
        }, db =>
        {
            db.Invoices.Add(invoice);
            db.ShipmentPackages.AddRange(secondPackage, thirdPackage);
            db.MarketplaceDeliveryStates.AddRange(open, removed, delivered);
        });
    }

    [PostgreSqlFact]
    public async Task InvoiceOwnerStatements_RefusesToReplaceAnInvoiceTheProviderNeverIssued_WithoutAskingTheProvider()
    {
        var world = NewWorld("direct-owner-statements");
        var refused = NewInvoice(world, InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", issued: false);
        await WithWorldAsync(world, async () =>
        {
            await using var db = fixture.CreateContext();
            // No status answer is set: a provider read would throw.
            var provider = new FakeProvider();
            var statements = new InvoiceOwnerStatements(db, fixture.TimeProvider, provider, JobCommands(db, world));
            Assert.Equal(("INVOICE_NOT_ISSUED", 409), RefusalOf(await statements.ReplaceCancelledInvoiceAsync(world.Tenant.Id, world.Order.Id, "c", CancellationToken.None)));
            // "Pazaryerinde Gördüm" needs a numbered invoice the provider accepted.
            Assert.Equal(("INVOICE_STATE_INVALID", 409), RefusalOf(await statements.ConfirmMarketplaceDeliveredAsync(world.Tenant.Id, world.Order.Id, "c", CancellationToken.None)));
            Assert.Equal(("RESOURCE_NOT_FOUND", 404), RefusalOf(await statements.ConfirmNoRemoteInvoiceAsync(Guid.CreateVersion7(), world.Order.Id, "c", CancellationToken.None)));
            Assert.Equal(0, provider.Reads);
            var stored = await ReadAsync(read => read.Invoices.AsNoTracking().SingleAsync(x => x.Id == refused.Id));
            Assert.Equal(("SALE", InvoiceStatus.Rejected), (stored.SequencePurpose, stored.Status));
            Assert.False(await ReadAsync(read => read.AuditLogs.AnyAsync(x => x.TenantId == world.Tenant.Id)));
        }, db => db.Invoices.Add(refused));
    }

    [PostgreSqlFact]
    public async Task InvoiceRejectedReplacementWatch_WatchesOnlyAReplacedRejectedRecordWithAProviderReference_AndOnlyTracksItsJob()
    {
        var world = NewWorld("direct-rejected-watch");
        var now = fixture.Now;
        var watched = NewInvoice(world, InvoiceStatus.Rejected, "EFATURAM_DOCUMENT_ERROR");
        watched.SequencePurpose = "REPLACED";
        var withoutReference = NewInvoice(world, InvoiceStatus.Rejected, "EFATURAM_DOCUMENT_ERROR", issued: false);
        withoutReference.SequencePurpose = "REPLACED";
        AuditLog Replaced(string targetId) => new()
        {
            TenantId = world.Tenant.Id,
            Action = InvoiceProviderRejectionPolicy.ReplacedAuditAction,
            TargetType = "Invoice",
            TargetId = targetId,
            Reason = "owner-replaced",
            CorrelationId = "direct",
            CreatedAt = now.AddDays(-1)
        };
        await WithWorldAsync(world, async () =>
        {
            await using var db = fixture.CreateContext();
            var notices = await new InvoiceRejectedReplacementWatch(db).QueueRejectedReplacementWatch(world.Tenant.Id, now, CancellationToken.None);
            Assert.Empty(notices);
            var added = db.ChangeTracker.Entries<IntegrationJob>().Where(entry => entry.State == EntityState.Added).Select(entry => entry.Entity).ToList();
            var job = Assert.Single(added);
            Assert.Equal((InvoicingJobTypes.InvoiceReconcile, world.Provider.Id), (job.JobType, job.ConnectionId));
            Assert.StartsWith($"{InvoicingJobTypes.InvoiceReconcile}:{watched.Id}:rejected-watch:", job.JobDedupKey);
            // Tracked only: the scan's one save stores it.
            Assert.False(await ReadAsync(read => read.IntegrationJobs.AnyAsync(x => x.TenantId == world.Tenant.Id)));
        }, db =>
        {
            db.Invoices.AddRange(watched, withoutReference);
            db.AuditLogs.AddRange(Replaced(watched.Id.ToString("D")), Replaced(withoutReference.Id.ToString("D")), Replaced("not-a-guid"));
        });
    }

    [PostgreSqlFact]
    public async Task InvoiceWorkspaceReader_ReadsTheNamedPackagesByTheListsRules_AndAnUnknownPackageIsNone()
    {
        var world = NewWorld("direct-reader");
        await WithWorldAsync(world, async () =>
        {
            await using var db = fixture.CreateContext();
            var reader = new InvoiceWorkspaceReader(db, fixture.TimeProvider);
            var candidate = Assert.Single(await reader.ReviewCandidatesAsync(world.Tenant.Id, [world.Package.Id, Guid.CreateVersion7()], CancellationToken.None));
            Assert.Equal((world.Package.Id, world.Order.Id, world.Marketplace.Id, true, (Guid?)null), (candidate.Package.Id, candidate.Order.Id, candidate.Connection.Id, candidate.CanCreateInvoice, candidate.Invoice?.Id));
            // The review mark reads no customer name.
            Assert.Equal("", candidate.CustomerName);
            Assert.Null(InvoiceWorkspaceReader.WorkspaceReviewReason(candidate));
            Assert.Empty(await reader.ReviewCandidatesAsync(world.Tenant.Id, [Guid.CreateVersion7()], CancellationToken.None));
            Assert.False(await reader.NoInvoiceDueCancelledAsync(world.Tenant.Id, world.Order.Id, CancellationToken.None));
        });
    }

    [PostgreSqlFact]
    public async Task InvoiceWorkspaceWorkflow_TheInternetSaleChoiceIsPartOfWhatTheOwnerConfirms_AndAPreviewWritesNothing()
    {
        var world = NewWorld("direct-workflow");
        await WithWorldAsync(world, async () =>
        {
            await using var db = fixture.CreateContext();
            var provider = new FakeProvider();
            var drafts = Drafts(db, world, provider);
            var reader = new InvoiceWorkspaceReader(db, fixture.TimeProvider);
            var workflow = new InvoiceWorkspaceWorkflow(db, fixture.TimeProvider, provider, world.Protection.CreateProtector("MarketplaceHub.InvoicePartySnapshot.v1"),
                JobCommands(db, world), drafts, reader);
            async Task<InvoiceWorkspacePreviewItem> Row(bool internetSales)
            {
                var preview = await workflow.PreviewWorkspaceInvoicesAsync(world.Tenant.Id,
                    new InvoiceWorkspacePreviewRequest([new(world.Order.Id, world.Package.Id, world.Provider.Id)], internetSales), CancellationToken.None);
                Assert.True(preview.Succeeded, preview.Error?.Message);
                return Assert.Single(preview.Value!);
            }

            var with = await Row(internetSales: true);
            var without = await Row(internetSales: false);
            Assert.True(with.CanConfirm, with.BlockedReason);
            Assert.True(without.CanConfirm, without.BlockedReason);
            Assert.Equal((true, false), (with.IncludeInternetSalesInfo, without.IncludeInternetSalesInfo));
            Assert.Equal(with.PayableTotal, without.PayableTotal);
            Assert.NotEqual(with.PreviewDigest, without.PreviewDigest);
            Assert.Equal(with.PreviewDigest, (await Row(internetSales: true)).PreviewDigest);
            Assert.False(await ReadAsync(read => read.Invoices.AnyAsync(x => x.TenantId == world.Tenant.Id)));
            Assert.False(await ReadAsync(read => read.IntegrationJobs.AnyAsync(x => x.TenantId == world.Tenant.Id)));
        });
    }

    private static (string Code, int Status) RefusalOf<T>(ServiceResult<T> result)
    {
        Assert.False(result.Succeeded, "The call was expected to be refused.");
        return (result.Error!.Code, result.Error.Status);
    }
}
