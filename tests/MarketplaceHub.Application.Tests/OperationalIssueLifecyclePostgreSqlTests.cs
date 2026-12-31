using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Sorun yaşam döngüsü (plan 2 Dec 2026), stages 2 and 3: the owner's rules are binding. An old failure drops on a later
// success; "Görüldü" lives on the job and on the issue; a missing listing leaves the counters with "Görüldü"; "Çözüldü
// İşaretle" only where nothing can close the issue by itself, never an invoice; unlinking is the owner's own action.
[Collection("postgres-integration")]
public sealed class OperationalIssueLifecyclePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    private static readonly System.Collections.Concurrent.ConcurrentBag<Guid> CreatedTenants = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        var tenantIds = CreatedTenants.ToArray();
        if (tenantIds.Length == 0) return;
        await using var db = fixture.CreateContext();
        await db.IntegrationJobAcknowledgements.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
    }

    [PostgreSqlFact]
    public async Task A_failed_flow_opens_one_issue_follows_the_jobs_marks_closes_on_success_and_reopens_on_a_new_failure()
    {
        var tenant = NewTenant("issue-job");
        var shopify = NewConnection(tenant, "SHOPIFY");
        var now = DateTimeOffset.UtcNow;
        var first = Job(tenant, shopify, MarketplaceJobTypes.ShopifyOrderSync, JobStatus.Dead, now.AddHours(-3), "SHOPIFY_REMOTE_ERROR");
        await Seed(tenant, [shopify], jobs: [first]);
        var key = OperationalIssueKeys.Job(OperationalIssueKinds.JobFailed, shopify.Id, MarketplaceJobTypes.ShopifyOrderSync);

        await Sync();
        var opened = await IssueAsync(tenant, key);
        Assert.Equal((IssueStatus.Open, OperationalIssueKinds.JobFailed, shopify.Id, MarketplaceJobTypes.ShopifyOrderSync, first.Id, 1), (opened.Status, opened.Kind, opened.ConnectionId, opened.Subject, opened.LastJobId, opened.OccurrenceCount));
        Assert.Null(opened.AcknowledgedAt);

        // The job's mark in İşlem Takibi makes the issue seen (it stays open).
        await using (var db = fixture.CreateContext())
            Assert.True((await JobAcknowledgements.MarkAsync(db, tenant.Id, Guid.NewGuid(), new JobAcknowledgeCommand([first.Id]), DateTimeOffset.UtcNow, "test", CancellationToken.None)).Succeeded);
        await Sync();
        var seen = await IssueAsync(tenant, key);
        Assert.Equal(IssueStatus.Open, seen.Status);
        Assert.NotNull(seen.AcknowledgedAt);

        // A new unmarked failure clears it and counts once more.
        var second = Job(tenant, shopify, MarketplaceJobTypes.ShopifyOrderSync, JobStatus.Dead, now.AddHours(-2), "SHOPIFY_REMOTE_ERROR");
        await Seed(jobs: [second]);
        await Sync();
        var unseen = await IssueAsync(tenant, key);
        Assert.Null(unseen.AcknowledgedAt);
        Assert.Equal((2, second.Id), (unseen.OccurrenceCount, unseen.LastJobId));

        // The flow's later success closes it AUTO.
        await Seed(jobs: [Job(tenant, shopify, MarketplaceJobTypes.ShopifyOrderSync, JobStatus.Succeeded, now.AddHours(-1), null)]);
        await Sync();
        var closed = await IssueAsync(tenant, key);
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (closed.Status, closed.ResolutionKind));
        Assert.NotNull(closed.ResolvedAt);

        // A failure after that reopens it, unseen.
        var third = Job(tenant, shopify, MarketplaceJobTypes.ShopifyOrderSync, JobStatus.Dead, DateTimeOffset.UtcNow.AddMinutes(1), "SHOPIFY_REMOTE_ERROR");
        await Seed(jobs: [third]);
        await Sync();
        var reopened = await IssueAsync(tenant, key);
        Assert.Equal((IssueStatus.Open, third.Id), (reopened.Status, reopened.LastJobId));
        Assert.NotNull(reopened.ReopenedAt);
        Assert.Null(reopened.ResolutionKind);
        Assert.Null(reopened.AcknowledgedAt);
    }

    [PostgreSqlFact]
    public async Task Issue_level_seen_marks_the_jobs_and_its_undo_clears_them()
    {
        var tenant = NewTenant("issue-ack");
        var shopify = NewConnection(tenant, "SHOPIFY");
        var now = DateTimeOffset.UtcNow;
        var jobs = new[] { Job(tenant, shopify, MarketplaceJobTypes.PriceInventorySync, JobStatus.Blocked, now.AddHours(-2), "SHOPIFY_REQUEST_REJECTED"), Job(tenant, shopify, MarketplaceJobTypes.PriceInventorySync, JobStatus.Dead, now.AddHours(-1), "SHOPIFY_REMOTE_ERROR") };
        await Seed(tenant, [shopify], jobs: jobs);
        await Sync();
        var issue = await IssueAsync(tenant, OperationalIssueKeys.Job(OperationalIssueKinds.JobFailed, shopify.Id, MarketplaceJobTypes.PriceInventorySync));

        await using (var db = fixture.CreateContext())
        {
            var service = new OperationalIssueService(db, fixture.TimeProvider);
            var marked = await service.AcknowledgeAsync(tenant.Id, issue.Id, false, Guid.NewGuid(), "test", CancellationToken.None);
            Assert.True(marked.Succeeded);
            Assert.NotNull(marked.Value!.AcknowledgedAt);
            Assert.False(marked.Value.CanResolve);
            // Every job of the issue is marked, so the shared rule no longer counts them.
            Assert.Equal(0, await OpenJobFailures.Query(db, tenant.Id).CountAsync());
            Assert.Equal(2, await db.IntegrationJobAcknowledgements.CountAsync(x => x.TenantId == tenant.Id));
            Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.TenantId == tenant.Id && x.Action == OperationalIssueService.AcknowledgedAction));
        }
        await Sync();
        Assert.NotNull((await IssueAsync(tenant, issue.DedupeKey)).AcknowledgedAt);

        await using (var db = fixture.CreateContext())
        {
            var service = new OperationalIssueService(db, fixture.TimeProvider);
            var cleared = await service.AcknowledgeAsync(tenant.Id, issue.Id, true, Guid.NewGuid(), "test", CancellationToken.None);
            Assert.Null(cleared.Value!.AcknowledgedAt);
            Assert.Equal(2, await OpenJobFailures.Query(db, tenant.Id).CountAsync());
            // A job kind that closes itself cannot be closed by hand.
            var refused = await service.ResolveAsync(tenant.Id, issue.Id, Guid.NewGuid(), "test", CancellationToken.None);
            Assert.Equal(("ISSUE_NOT_RESOLVABLE", 409), (refused.Error!.Code, refused.Error.Status));
            // Another tenant's issue is not found.
            var foreign = await service.AcknowledgeAsync(Guid.NewGuid(), issue.Id, false, Guid.NewGuid(), "test", CancellationToken.None);
            Assert.Equal(("ISSUE_NOT_FOUND", 404), (foreign.Error!.Code, foreign.Error.Status));
        }
    }

    [PostgreSqlFact]
    public async Task A_review_can_be_closed_by_the_owner_stays_closed_and_reopens_on_a_later_review_but_never_for_an_invoice()
    {
        var tenant = NewTenant("issue-review");
        var shopify = NewConnection(tenant, "SHOPIFY");
        var now = DateTimeOffset.UtcNow;
        var review = Job(tenant, shopify, MarketplaceJobTypes.PriceInventorySync, JobStatus.ManualReview, now.AddHours(-3), "PRICE_INVENTORY_PARTIAL_FAILURE");
        var invoiceReview = Job(tenant, shopify, InvoicingJobTypes.MarketplaceDelivery, JobStatus.ManualReview, now.AddHours(-3), "INVOICE_DELIVERY_UNKNOWN");
        await Seed(tenant, [shopify], jobs: [review, invoiceReview]);
        await Sync();
        var key = OperationalIssueKeys.Job(OperationalIssueKinds.JobPartial, shopify.Id, MarketplaceJobTypes.PriceInventorySync);
        var issue = await IssueAsync(tenant, key);
        var invoiceIssue = await IssueAsync(tenant, OperationalIssueKeys.Job(OperationalIssueKinds.JobPartial, shopify.Id, InvoicingJobTypes.MarketplaceDelivery));

        await using (var db = fixture.CreateContext())
        {
            var service = new OperationalIssueService(db, fixture.TimeProvider);
            Assert.True(OperationalIssueService.View(issue).CanResolve);
            Assert.False(OperationalIssueService.View(invoiceIssue).CanResolve);
            var refused = await service.ResolveAsync(tenant.Id, invoiceIssue.Id, Guid.NewGuid(), "test", CancellationToken.None);
            Assert.Equal("ISSUE_NOT_RESOLVABLE", refused.Error!.Code);
            var resolved = await service.ResolveAsync(tenant.Id, issue.Id, Guid.NewGuid(), "test", CancellationToken.None);
            Assert.True(resolved.Succeeded);
            Assert.Equal((IssueStatus.Resolved.ToString(), OperationalIssueKinds.ResolvedUser), (resolved.Value!.Status, resolved.Value.ResolutionKind));
            // Its review job is marked seen, so İşlem Takibi and the counters agree.
            Assert.True(await db.IntegrationJobAcknowledgements.AnyAsync(x => x.JobId == review.Id));
            Assert.True(await db.AuditLogs.AnyAsync(x => x.TenantId == tenant.Id && x.Action == OperationalIssueService.ResolvedAction));
        }
        // The job it covered stays listed by the rule (a review never closes itself), yet the issue stays closed.
        await Sync();
        Assert.Equal(IssueStatus.Resolved, (await IssueAsync(tenant, key)).Status);

        var later = Job(tenant, shopify, MarketplaceJobTypes.PriceInventorySync, JobStatus.ManualReview, DateTimeOffset.UtcNow.AddMinutes(1), "PRICE_INVENTORY_PARTIAL_FAILURE");
        await Seed(jobs: [later]);
        await Sync();
        var reopened = await IssueAsync(tenant, key);
        Assert.Equal((IssueStatus.Open, later.Id), (reopened.Status, reopened.LastJobId));
        Assert.NotNull(reopened.ReopenedAt);
    }

    [PostgreSqlFact]
    public async Task A_seen_missing_listing_leaves_the_counters_until_it_breaks_again_and_unlinking_removes_only_broken_links()
    {
        var tenant = NewTenant("issue-listing");
        var hepsiburada = NewConnection(tenant, "HEPSIBURADA");
        var other = NewTenant("issue-listing-other");
        var foreign = NewConnection(other, "HEPSIBURADA");
        var (product, missing) = NewVariant(tenant, "LM-1");
        var refused = NewVariant(tenant, "LM-2", product.Id);
        var healthy = NewVariant(tenant, "LM-3", product.Id);
        var now = DateTimeOffset.UtcNow;
        var missingLink = Link(tenant, hepsiburada, missing, "HBV-1", MarketplaceVariantLinkHealth.NotFound, now.AddDays(-2));
        var refusedLink = Link(tenant, hepsiburada, refused, "HBV-2", MarketplaceVariantLinkHealth.Rejected, now.AddDays(-1));
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.AddRange(tenant, other);
            seed.PlatformConnections.AddRange(hepsiburada, foreign);
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(missing, refused, healthy);
            seed.MarketplaceVariantLinks.AddRange(missingLink, refusedLink, Link(tenant, hepsiburada, healthy, "HBV-3", null, null));
            seed.MarketplaceKnownListingValues.Add(new MarketplaceKnownListingValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = hepsiburada.Id, VariantId = missing.Id, Desi = 2m, DesiSource = "TEST", DesiReadAt = now });
            await seed.SaveChangesAsync();
        }
        await Sync();
        var issueKey = OperationalIssueKeys.Listing(hepsiburada.Id, refused.Id);
        Assert.Equal((IssueStatus.Open, OperationalIssueKinds.ListingMissing), ((await IssueAsync(tenant, issueKey)).Status, (await IssueAsync(tenant, issueKey)).Kind));

        await using (var db = fixture.CreateContext())
        {
            var service = new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var before = (await service.MonitorAsync(tenant.Id, CancellationToken.None)).Connections.Single(x => x.ConnectionId == hepsiburada.Id);
            Assert.Equal((1, 1), (before.NotFoundLinks, before.RejectedLinks));

            var marked = await service.AcknowledgeLostLinksAsync(tenant.Id, hepsiburada.Id, [refused.Id, healthy.Id], false, Guid.NewGuid(), "test", CancellationToken.None);
            Assert.Equal(new PriceStockLostLinksAcknowledgeView(1, 0, 1), marked.Value);
            var again = await service.AcknowledgeLostLinksAsync(tenant.Id, hepsiburada.Id, [refused.Id], false, Guid.NewGuid(), "test", CancellationToken.None);
            Assert.Equal(new PriceStockLostLinksAcknowledgeView(0, 1, 0), again.Value);

            var after = (await service.MonitorAsync(tenant.Id, CancellationToken.None)).Connections.Single(x => x.ConnectionId == hepsiburada.Id);
            Assert.Equal((1, 0), (after.NotFoundLinks, after.RejectedLinks));
            Assert.DoesNotContain(after.LostListings, x => x.HealthStatus == MarketplaceVariantLinkHealth.Rejected);
            var list = (await service.LostLinksAsync(tenant.Id, hepsiburada.Id, null, 1, 50, CancellationToken.None)).Value!;
            Assert.Equal((2, 1), (list.TotalCount, list.UnseenCount));
            var seenRow = list.Items.Single(x => x.VariantId == refused.Id);
            Assert.NotNull(seenRow.AcknowledgedAt);
            Assert.Equal("HBV-2", seenRow.ExternalId);
            Assert.Null(list.Items.Single(x => x.VariantId == missing.Id).AcknowledgedAt);

            var foreignAnswer = await service.AcknowledgeLostLinksAsync(tenant.Id, foreign.Id, [refused.Id], false, Guid.NewGuid(), "test", CancellationToken.None);
            Assert.Equal(("CONNECTION_NOT_FOUND", 404), (foreignAnswer.Error!.Code, foreignAnswer.Error.Status));
        }
        // The sync keeps the mark while the link stays as it was seen.
        await Sync();
        Assert.NotNull((await IssueAsync(tenant, issueKey)).AcknowledgedAt);

        // The nightly re-check of a code still missing (an observing read that saw a code beside it, a lookup that found
        // nothing) writes LastSeenAt / LastLookupAt but not the health: the known problem stays seen (owner, 3 Dec).
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.Id == refusedLink.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSeenAt, DateTimeOffset.UtcNow.AddSeconds(5)).SetProperty(x => x.LastLookupAt, DateTimeOffset.UtcNow.AddSeconds(5)));
        await using (var db = fixture.CreateContext())
        {
            var service = new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var row = (await service.MonitorAsync(tenant.Id, CancellationToken.None)).Connections.Single(x => x.ConnectionId == hepsiburada.Id);
            Assert.Equal((1, 0, 1), (row.NotFoundLinks, row.RejectedLinks, row.SeenLinks));
        }
        await Sync();
        Assert.NotNull((await IssueAsync(tenant, issueKey)).AcknowledgedAt);

        // An accepted send healed it (no LastSeenAt written) and a refusal broke it again before the sync noticed: its health
        // changed after the mark, so it is a new problem, unseen.
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.Id == refusedLink.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.HealthChangedAt, DateTimeOffset.UtcNow.AddSeconds(7)));
        await using (var db = fixture.CreateContext())
        {
            var service = new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var row = (await service.MonitorAsync(tenant.Id, CancellationToken.None)).Connections.Single(x => x.ConnectionId == hepsiburada.Id);
            Assert.Equal((1, 1, 0), (row.NotFoundLinks, row.RejectedLinks, row.SeenLinks));
        }
        await Sync();
        Assert.Null((await IssueAsync(tenant, issueKey)).AcknowledgedAt);

        // "Eşleştirmeyi Kaldır": only broken links are taken; they stay as UNLINKED (no fallback code), with an audit record;
        // the issue closes as the owner's and the link leaves every count.
        await using (var db = fixture.CreateContext())
        {
            var service = new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var removed = await service.UnlinkLostLinksAsync(tenant.Id, hepsiburada.Id, [missing.Id, healthy.Id], Guid.NewGuid(), "test", CancellationToken.None);
            Assert.Equal(new PriceStockLostLinksUnlinkView(1, 1), removed.Value);
            var repeat = await service.UnlinkLostLinksAsync(tenant.Id, hepsiburada.Id, [missing.Id], Guid.NewGuid(), "test", CancellationToken.None);
            Assert.Equal(new PriceStockLostLinksUnlinkView(0, 1), repeat.Value);
            var row = (await service.MonitorAsync(tenant.Id, CancellationToken.None)).Connections.Single(x => x.ConnectionId == hepsiburada.Id);
            Assert.Equal((0, 1), (row.NotFoundLinks, row.UnlinkedLinks));
            var listed = (await service.LostLinksAsync(tenant.Id, hepsiburada.Id, MarketplaceVariantLinkHealth.Unlinked, 1, 50, CancellationToken.None)).Value!;
            Assert.Equal(missing.Id, Assert.Single(listed.Items).VariantId);
        }
        await using (var check = fixture.CreateContext())
        {
            var kept = await check.MarketplaceVariantLinks.SingleAsync(x => x.Id == missingLink.Id);
            Assert.Equal((MarketplaceVariantLinkHealth.Unlinked, "HBV-1"), (kept.HealthStatus, kept.ExternalId));
            Assert.True(await check.MarketplaceVariantLinks.AnyAsync(x => x.TenantId == tenant.Id && x.VariantId == healthy.Id && x.HealthStatus == null));
            Assert.True(await check.MarketplaceKnownListingValues.AnyAsync(x => x.TenantId == tenant.Id && x.VariantId == missing.Id));
            var audit = await check.AuditLogs.SingleAsync(x => x.TenantId == tenant.Id && x.Action == PriceStockMonitorService.LostLinkRemovedAction);
            Assert.Contains("HBV-1", audit.Reason);
            Assert.True(await check.ProductVariants.AnyAsync(x => x.Id == missing.Id));
        }
        var unlinkedIssue = await IssueAsync(tenant, OperationalIssueKeys.Listing(hepsiburada.Id, missing.Id));
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedUser), (unlinkedIssue.Status, unlinkedIssue.ResolutionKind));

        // The other link heals (a lookup or a listing read saw it): the sync closes its issue AUTO.
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.Id == refusedLink.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.HealthStatus, (string?)null).SetProperty(x => x.HealthChangedAt, DateTimeOffset.UtcNow.AddSeconds(10)));
        await Sync();
        var healed = await IssueAsync(tenant, issueKey);
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (healed.Status, healed.ResolutionKind));
        var userClosed = await IssueAsync(tenant, OperationalIssueKeys.Listing(hepsiburada.Id, missing.Id));
        Assert.Equal(OperationalIssueKinds.ResolvedUser, userClosed.ResolutionKind);

        // A listing read that sees the removed code never reopens it; only the owner's publication (revive) would.
        var probe = new MarketplaceVariantLink { ExternalId = "HBV-1", HealthStatus = MarketplaceVariantLinkHealth.Unlinked };
        MarketplaceVariantLinkHealth.MarkSeen(probe, DateTimeOffset.UtcNow);
        Assert.Equal(MarketplaceVariantLinkHealth.Unlinked, probe.HealthStatus);
        MarketplaceVariantLinkHealth.MarkSeen(probe, DateTimeOffset.UtcNow, revive: true);
        Assert.Null(probe.HealthStatus);

        // "Eşleştirmeyi Geri Al": the link takes back the state it had and counts again; its issue reopens unseen. No time limit: days
        // after the cut, long past the toast, it gives back the same (Ürünler › Bağlantıyı Geri Al).
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.Id == missingLink.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.HealthChangedAt, DateTimeOffset.UtcNow.AddDays(-9)));
        await using (var db = fixture.CreateContext())
        {
            var service = new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            Assert.Equal(new PriceStockLostLinksUnlinkView(1, 0), (await service.RelinkLostLinksAsync(tenant.Id, hepsiburada.Id, [missing.Id], Guid.NewGuid(), "test", CancellationToken.None)).Value);
            Assert.Equal(new PriceStockLostLinksUnlinkView(0, 1), (await service.RelinkLostLinksAsync(tenant.Id, hepsiburada.Id, [missing.Id], Guid.NewGuid(), "test", CancellationToken.None)).Value);
            Assert.Equal(1, (await service.MonitorAsync(tenant.Id, CancellationToken.None)).Connections.Single(x => x.ConnectionId == hepsiburada.Id).NotFoundLinks);
            Assert.Equal(MarketplaceVariantLinkHealth.NotFound, (await db.MarketplaceVariantLinks.AsNoTracking().SingleAsync(x => x.Id == missingLink.Id)).HealthStatus);
            Assert.True(await db.AuditLogs.AnyAsync(x => x.TenantId == tenant.Id && x.Action == PriceStockMonitorService.LostLinkRestoredAction));
        }
        await Sync();
        var restored = await IssueAsync(tenant, OperationalIssueKeys.Listing(hepsiburada.Id, missing.Id));
        Assert.Equal(IssueStatus.Open, restored.Status);
        Assert.Null(restored.AcknowledgedAt);
    }

    // Owner, 3 Dec 2026: a removed link gets nothing from any send path (no fallback to another code), a send for that one
    // variant from the panel included; the undo brings back the state it had.
    [PostgreSqlFact]
    public async Task An_unlinked_variant_gets_no_price_or_stock_on_any_send_path()
    {
        var tenant = NewTenant("issue-unlink-push");
        var n11 = NewConnection(tenant, "N11");
        var (product, variant) = NewVariant(tenant, "UL-1");
        var link = Link(tenant, n11, variant, "UL-1", MarketplaceVariantLinkHealth.Rejected, DateTimeOffset.UtcNow.AddDays(-1));
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(n11);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.MarketplaceVariantLinks.Add(link);
            seed.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 3m, Available = 3m, ProjectionVersion = 1, Version = 1 });
            seed.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, VariantId = variant.Id, ListPrice = 150m, SalePrice = 120m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", PriceVersion = 1, Version = 1 });
            await seed.SaveChangesAsync();
        }
        // Before: the panel's send of that one variant still tries a twice-refused code.
        await using (var db = fixture.CreateContext())
            Assert.True((await new PriceInventoryComposer(db).BuildAsync(tenant.Id, n11.Id, new() { VariantId = variant.Id }, CancellationToken.None)).Succeeded);
        await using (var db = fixture.CreateContext())
            Assert.True((await new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), fixture.TimeProvider).UnlinkLostLinksAsync(tenant.Id, n11.Id, [variant.Id], Guid.NewGuid(), "test", CancellationToken.None)).Succeeded);
        await using (var db = fixture.CreateContext())
        {
            var composer = new PriceInventoryComposer(db);
            var builds = new[]
            {
                await composer.BuildAsync(tenant.Id, n11.Id, new() { VariantId = variant.Id, Automatic = true }, CancellationToken.None), // an event send for the variant
                await composer.BuildAsync(tenant.Id, n11.Id, new() { Automatic = true }, CancellationToken.None), // a scheduled or retried bulk send
                await composer.BuildAsync(tenant.Id, n11.Id, new() { VariantId = variant.Id }, CancellationToken.None), // the panel's send of that variant
                await composer.BuildAsync(tenant.Id, n11.Id, new() { ProductId = product.Id }, CancellationToken.None), // the panel's send of the product
                await composer.BuildAsync(tenant.Id, n11.Id, new() { Automatic = true, ResendVariantIds = [variant.Id], ResendRideAlong = true }, CancellationToken.None), // a stock resend
                await composer.BuildAsync(tenant.Id, n11.Id, new() { Automatic = true, ResendVariantIds = [variant.Id], ResendRideAlong = true, ResendPrice = true }, CancellationToken.None) // the nightly / full reconcile
            };
            foreach (var build in builds)
                Assert.True(!build.Succeeded || build.Value!.Lines.All(line => line.VariantId != variant.Id), build.Error?.Code);
        }
        await using (var db = fixture.CreateContext())
        {
            Assert.True((await new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), fixture.TimeProvider).RelinkLostLinksAsync(tenant.Id, n11.Id, [variant.Id], Guid.NewGuid(), "test", CancellationToken.None)).Succeeded);
            Assert.Equal(MarketplaceVariantLinkHealth.Rejected, (await db.MarketplaceVariantLinks.AsNoTracking().SingleAsync(x => x.Id == link.Id)).HealthStatus);
        }
    }

    // The issue sync never overwrites an owner's mark saved after it read the record (xmin), and a failing read that leaves
    // the rule without a success (connection paused) is closed STALE, not solved.
    [PostgreSqlFact]
    public async Task The_sync_keeps_an_owner_mark_saved_meanwhile_and_closes_a_paused_failing_read_stale()
    {
        var tenant = NewTenant("issue-race");
        var shopify = NewConnection(tenant, "SHOPIFY");
        var now = DateTimeOffset.UtcNow;
        await Seed(tenant, [shopify]);
        await using (var db = fixture.CreateContext())
        {
            db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, ResourceType = "ORDERS", ConsecutiveFailureCount = 4, LastErrorAt = now.AddMinutes(-5), LastError = "Shopify 503" });
            await db.SaveChangesAsync();
        }
        await Sync();
        var key = OperationalIssueKeys.Sync(shopify.Id, "ORDERS");
        var opened = await IssueAsync(tenant, key);
        Assert.Equal(IssueStatus.Open, opened.Status);

        // A reader holds the record, the owner marks it meanwhile: the reader's stale save is refused.
        await using (var reader = fixture.CreateContext())
        {
            var held = await reader.OperationalIssues.SingleAsync(x => x.Id == opened.Id);
            await using (var owner = fixture.CreateContext())
                Assert.True((await new OperationalIssueService(owner, fixture.TimeProvider).AcknowledgeAsync(tenant.Id, opened.Id, false, Guid.NewGuid(), "test", CancellationToken.None)).Succeeded);
            held.Summary = "Üzerine yazma denemesi";
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => reader.SaveChangesAsync());
        }
        await Sync();
        Assert.NotNull((await IssueAsync(tenant, key)).AcknowledgedAt);

        // The connection is paused while the read still fails: STALE, never AUTO.
        await using (var db = fixture.CreateContext())
            await db.PlatformConnections.Where(x => x.Id == shopify.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, "PAUSED"));
        await Sync();
        var stale = await IssueAsync(tenant, key);
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedStale), (stale.Status, stale.ResolutionKind));
    }

    [PostgreSqlFact]
    public async Task A_seen_failed_push_leaves_the_counts_and_is_listed_last_as_seen()
    {
        var tenant = NewTenant("issue-push-seen");
        var hepsiburada = NewConnection(tenant, "HEPSIBURADA");
        var now = DateTimeOffset.UtcNow;
        var older = Job(tenant, hepsiburada, MarketplaceJobTypes.PriceInventorySync, JobStatus.Dead, now.AddHours(-2), "PRICE_INVENTORY_OUTCOME_UNKNOWN");
        var newer = Job(tenant, hepsiburada, MarketplaceJobTypes.PriceInventorySync, JobStatus.Dead, now.AddHours(-1), "PRICE_INVENTORY_OUTCOME_UNKNOWN");
        await Seed(tenant, [hepsiburada], jobs: [older, newer]);
        await using (var db = fixture.CreateContext())
            Assert.True((await JobAcknowledgements.MarkAsync(db, tenant.Id, Guid.NewGuid(), new JobAcknowledgeCommand([newer.Id]), DateTimeOffset.UtcNow, "test", CancellationToken.None)).Succeeded);
        await using (var db = fixture.CreateContext())
        {
            var service = new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var row = (await service.MonitorAsync(tenant.Id, CancellationToken.None)).Connections.Single(x => x.ConnectionId == hepsiburada.Id);
            Assert.Equal((1, 1), (row.FailedPushes7d, row.SeenFailedPushes));
            var list = (await service.FailedPushesAsync(tenant.Id, hepsiburada.Id, "failed", 1, 50, CancellationToken.None)).Value!;
            Assert.Equal((2, 1), (list.TotalCount, list.UnseenCount));
            Assert.Equal([older.Id, newer.Id], list.Items.Select(x => x.JobId));
            Assert.Null(list.Items[0].AcknowledgedAt);
            Assert.NotNull(list.Items[1].AcknowledgedAt);
        }
    }

    [PostgreSqlFact]
    public async Task The_issue_list_shows_a_connections_open_problems_and_its_history()
    {
        var tenant = NewTenant("issue-list");
        var shopify = NewConnection(tenant, "SHOPIFY");
        var now = DateTimeOffset.UtcNow;
        await Seed(tenant, [shopify], jobs: [Job(tenant, shopify, MarketplaceJobTypes.ShopifyOrderSync, JobStatus.Dead, now.AddHours(-1), "SHOPIFY_REMOTE_ERROR")]);
        await using (var db = fixture.CreateContext())
        {
            db.OperationalIssues.Add(new OperationalIssue
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                DedupeKey = OperationalIssueKeys.Sync(shopify.Id, "ORDERS"),
                Kind = OperationalIssueKinds.SyncFailing,
                ConnectionId = shopify.Id,
                Subject = "ORDERS",
                Code = OperationalIssueKinds.SyncFailing,
                Summary = "Kapandı.",
                Status = IssueStatus.Resolved,
                FirstSeenAt = now.AddDays(-2),
                LastSeenAt = now.AddDays(-2),
                ResolvedAt = now.AddDays(-1),
                ResolutionKind = OperationalIssueKinds.ResolvedAuto,
                OccurrenceCount = 3
            });
            await db.SaveChangesAsync();
        }
        await Sync();
        await using var check = fixture.CreateContext();
        var service = new OperationalIssueService(check, fixture.TimeProvider);
        var open = (await service.ListAsync(tenant.Id, shopify.Id, null, 1, 50, CancellationToken.None)).Value!;
        Assert.Equal(OperationalIssueKinds.JobFailed, Assert.Single(open.Items).Kind);
        var history = (await service.ListAsync(tenant.Id, shopify.Id, "history", 1, 50, CancellationToken.None)).Value!;
        Assert.Equal(OperationalIssueKinds.SyncFailing, Assert.Single(history.Items).Kind);
        var foreign = await service.ListAsync(Guid.NewGuid(), shopify.Id, null, 1, 50, CancellationToken.None);
        Assert.Equal(404, foreign.Error!.Status);
        await Assert.ThrowsAnyAsync<ArgumentException>(() => service.ListAsync(tenant.Id, shopify.Id, "all", 1, 50, CancellationToken.None));
    }

    [PostgreSqlFact]
    public async Task The_stale_pass_leaves_state_derived_issues_and_a_recorded_issue_reopens_unseen()
    {
        var tenant = NewTenant("issue-stale");
        var shopify = NewConnection(tenant, "SHOPIFY");
        var old = DateTimeOffset.UtcNow.AddDays(-60);
        var derived = new OperationalIssue
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            DedupeKey = OperationalIssueKeys.Listing(shopify.Id, Guid.NewGuid()),
            Kind = OperationalIssueKinds.ListingMissing,
            ConnectionId = shopify.Id,
            Code = OperationalIssueKinds.ListingMissing,
            Summary = "İlan yok.",
            Status = IssueStatus.Open,
            FirstSeenAt = old,
            LastSeenAt = old,
            OccurrenceCount = 1
        };
        var legacy = new OperationalIssue
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            DedupeKey = $"legacy:{Guid.NewGuid():N}",
            Code = "SOME_LEGACY_CODE",
            Summary = "Eski.",
            Status = IssueStatus.Open,
            FirstSeenAt = old,
            LastSeenAt = old,
            OccurrenceCount = 1,
            AcknowledgedAt = old,
            AcknowledgedByName = "Sahip"
        };
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            db.PlatformConnections.Add(shopify);
            db.OperationalIssues.AddRange(derived, legacy);
            await db.SaveChangesAsync();
        }
        await using (var db = fixture.CreateContext())
            await new OperationalIssueRetentionService(db, fixture.TimeProvider).ResolveStaleAsync(TimeSpan.FromDays(30), CancellationToken.None);
        Assert.Equal(IssueStatus.Open, (await IssueAsync(tenant, derived.DedupeKey)).Status);
        var stale = await IssueAsync(tenant, legacy.DedupeKey);
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedStale), (stale.Status, stale.ResolutionKind));
        // Only a problem record of a kind nothing closes by itself may be closed by hand: an older issue without a kind never.
        Assert.False(OperationalIssueResolveRules.UserMayResolve(new OperationalIssue { DedupeKey = "legacy:x", Code = "SOME_LEGACY_CODE", Summary = "", Status = IssueStatus.Open }));
        Assert.False(OperationalIssueResolveRules.UserMayResolve(new OperationalIssue { DedupeKey = "invoice-adjustment:x", Code = "SOME_CODE", Summary = "", Status = IssueStatus.Open }));

        // The same problem recorded again is a regression: open, dated, unseen.
        await using (var db = fixture.CreateContext())
        {
            await new IssueRecorder(db).RecordAsync(tenant.Id, legacy.DedupeKey, "SOME_LEGACY_CODE", "Yine.", DateTimeOffset.UtcNow, CancellationToken.None);
            await db.SaveChangesAsync();
        }
        var again = await IssueAsync(tenant, legacy.DedupeKey);
        Assert.Equal(IssueStatus.Open, again.Status);
        Assert.NotNull(again.ReopenedAt);
        Assert.Null(again.AcknowledgedAt);
        Assert.Null(again.ResolutionKind);
    }

    // OPS-010: an active connection whose new-order read stopped completing opens one READ_STALLED record; the next completed
    // read closes it AUTO; turning the order read off closes it STALE; a few orders a day never matter (reads still complete).
    [PostgreSqlFact]
    public async Task A_stalled_new_order_read_opens_a_problem_and_a_completed_read_closes_it()
    {
        var tenant = NewTenant("issue-stalled");
        var n11 = NewConnection(tenant, "N11");
        var quiet = NewConnection(tenant, "PAZARAMA");
        var now = fixture.Now;
        await Seed(tenant, [n11, quiet]);
        await using (var db = fixture.CreateContext())
        {
            foreach (var connection in new[] { n11, quiet })
                db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "ORDERS", IntervalSeconds = 120, OverlapSeconds = 600, Enabled = true, IdleBackoffEnabled = false });
            // n11's last completed hot read 50 minutes ago (limit 30); Pazarama's 3 minutes ago with no order in a week.
            db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, ResourceType = "ORDERS_HOT", LastSuccessAt = now.AddMinutes(-50), Version = 1 });
            db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = quiet.Id, ResourceType = "ORDERS_HOT", LastSuccessAt = now.AddMinutes(-3), LastInsertedCount = 0, Version = 1 });
            await db.SaveChangesAsync();
        }
        var key = OperationalIssueKeys.Stalled(n11.Id);

        await Sync(now);
        var opened = await IssueAsync(tenant, key);
        Assert.Equal((IssueStatus.Open, OperationalIssueKinds.ReadStalled, n11.Id), (opened.Status, opened.Kind, opened.ConnectionId));
        Assert.Contains("50 dakikadır", opened.Summary, StringComparison.Ordinal);
        await using (var db = fixture.CreateContext())
        {
            Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == tenant.Id && x.DedupeKey == OperationalIssueKeys.Stalled(quiet.Id)));
            var judged = await OrderReadStalls.FindAsync(db, tenant.Id, now, CancellationToken.None);
            Assert.Equal([n11.Id], judged.Select(x => x.ConnectionId));
        }

        // The read completes again: the record closes AUTO.
        await using (var db = fixture.CreateContext())
            await db.SyncCursors.Where(x => x.TenantId == tenant.Id && x.ConnectionId == n11.Id).ExecuteUpdateAsync(x => x.SetProperty(c => c.LastSuccessAt, now.AddMinutes(-1)));
        await Sync(now);
        var closed = await IssueAsync(tenant, key);
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (closed.Status, closed.ResolutionKind));

        // It stalls again, then the owner turns the order read off: reopened, then closed STALE (not called solved).
        await using (var db = fixture.CreateContext())
            await db.SyncCursors.Where(x => x.TenantId == tenant.Id && x.ConnectionId == n11.Id).ExecuteUpdateAsync(x => x.SetProperty(c => c.LastSuccessAt, now.AddMinutes(-45)));
        await Sync(now);
        Assert.Equal(IssueStatus.Open, (await IssueAsync(tenant, key)).Status);
        await using (var db = fixture.CreateContext())
            await db.ConnectionSyncPolicies.Where(x => x.TenantId == tenant.Id && x.ConnectionId == n11.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.Enabled, false));
        await Sync(now);
        var stale = await IssueAsync(tenant, key);
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedStale), (stale.Status, stale.ResolutionKind));

        // B6 (review 7 Dec 2026): the connection is switched on again (its activation import, done) and still does not read:
        // counted from the switch-on, the STALE-closed record reopens once the limit has passed.
        await using (var db = fixture.CreateContext())
        {
            await db.ConnectionSyncPolicies.Where(x => x.TenantId == tenant.Id && x.ConnectionId == n11.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.Enabled, true));
            db.IntegrationJobs.Add(Bootstrap(tenant, n11, JobStatus.Succeeded, now.AddMinutes(-40)));
            await db.SaveChangesAsync();
        }
        await Sync(now);
        var reopened = await IssueAsync(tenant, key);
        Assert.Equal(IssueStatus.Open, reopened.Status);
        Assert.NotNull(reopened.ReopenedAt);

        await using (var cleanup = fixture.CreateContext())
        {
            await cleanup.OperationalIssues.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.SyncCursors.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.ConnectionSyncPolicies.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
        }
    }

    // A new store whose activation import ended and whose new-order read never completed: counted from the import's end. While
    // the import runs, and for a connection without one, nothing is judged.
    [PostgreSqlFact]
    public async Task A_new_connection_whose_order_read_never_completed_is_stalled_once_its_activation_import_ended()
    {
        var tenant = NewTenant("issue-stall-never-read");
        var ended = NewConnection(tenant, "N11");
        var importing = NewConnection(tenant, "PAZARAMA");
        var withoutImport = NewConnection(tenant, "PTTAVM");
        var now = fixture.Now;
        await Seed(tenant, [ended, importing, withoutImport]);
        await using (var db = fixture.CreateContext())
        {
            foreach (var connection in new[] { ended, importing, withoutImport })
            {
                db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "ORDERS", IntervalSeconds = 120, OverlapSeconds = 600, Enabled = true, IdleBackoffEnabled = false });
                db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "ORDERS_HOT", LastSuccessAt = null, Version = 1 });
            }
            var import = Bootstrap(tenant, ended, JobStatus.Succeeded, now.AddHours(-3));
            import.CompletedAt = now.AddMinutes(-20);
            db.IntegrationJobs.AddRange(import, Bootstrap(tenant, importing, JobStatus.Leased, now.AddHours(-3)));
            await db.SaveChangesAsync();
        }
        try
        {
            await using var db = fixture.CreateContext();
            Assert.Empty(await OrderReadStalls.FindAsync(db, tenant.Id, now, CancellationToken.None));
            var stalled = Assert.Single(await OrderReadStalls.FindAsync(db, tenant.Id, now.AddMinutes(11), CancellationToken.None));
            Assert.Equal((ended.Id, now.AddMinutes(-20).ToUnixTimeSeconds()), (stalled.ConnectionId, stalled.Since.ToUnixTimeSeconds()));
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.IntegrationJobs.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.SyncCursors.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.ConnectionSyncPolicies.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
        }
    }

    // B1 (review 7 Dec 2026): a stall is counted from the last switch-on, never from PlatformConnection.DisabledAt (the moment
    // it was switched OFF, kept after re-enabling). Monday's last read, switched on again on Friday ten minutes ago: not
    // stalled. While its activation import is open its new-order reads wait (INITIAL_SYNC_PENDING): not judged at all. An
    // order flow switched on ten minutes ago (EnabledAt) likewise.
    [PostgreSqlFact]
    public async Task A_connection_switched_on_again_is_counted_from_its_switch_on_and_not_judged_while_its_activation_import_runs()
    {
        var tenant = NewTenant("issue-stall-switch-on");
        var reEnabled = NewConnection(tenant, "N11");
        reEnabled.DisabledAt = fixture.Now.AddDays(-4);
        var importing = NewConnection(tenant, "PAZARAMA");
        var flowOn = NewConnection(tenant, "PTTAVM");
        var now = fixture.Now;
        await Seed(tenant, [reEnabled, importing, flowOn]);
        await using (var db = fixture.CreateContext())
        {
            foreach (var connection in new[] { reEnabled, importing, flowOn })
            {
                db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "ORDERS", IntervalSeconds = 120, OverlapSeconds = 600, Enabled = true, IdleBackoffEnabled = false, EnabledAt = connection == flowOn ? now.AddMinutes(-10) : null });
                db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "ORDERS_HOT", LastSuccessAt = now.AddDays(-4), Version = 1 });
            }
            db.IntegrationJobs.Add(Bootstrap(tenant, reEnabled, JobStatus.Succeeded, now.AddMinutes(-10)));
            db.IntegrationJobs.Add(Bootstrap(tenant, importing, JobStatus.Leased, now.AddHours(-3)));
            await db.SaveChangesAsync();
        }
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var judged = await OrderReadStalls.JudgeAsync(db, tenant.Id, now, CancellationToken.None);
                Assert.Equal(new[] { reEnabled.Id, flowOn.Id }.Order(), judged.Select(x => x.ConnectionId).Order());
                Assert.All(judged, x => Assert.False(x.Stalled));
                Assert.Equal(now.AddMinutes(-10).ToUnixTimeSeconds(), judged.Single(x => x.ConnectionId == reEnabled.Id).Since.ToUnixTimeSeconds());
                // 31 minutes after the switch-on, still no read: now it is stalled.
                var later = await OrderReadStalls.FindAsync(db, tenant.Id, now.AddMinutes(22), CancellationToken.None);
                Assert.Equal(new[] { reEnabled.Id, flowOn.Id }.Order(), later.Select(x => x.ConnectionId).Order());
            }
            await Sync(now);
            await using (var check = fixture.CreateContext())
                Assert.False(await check.OperationalIssues.AnyAsync(x => x.TenantId == tenant.Id && x.Kind == OperationalIssueKinds.ReadStalled));
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.SyncCursors.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.ConnectionSyncPolicies.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
        }
    }

    // The order read of the connection's activation import (its dedup key carries the activation-bootstrap prefix).
    private static IntegrationJob Bootstrap(Tenant tenant, PlatformConnection connection, JobStatus status, DateTimeOffset createdAt)
    {
        var job = Job(tenant, connection, MarketplaceJobTypes.ForPlatform(connection.PlatformCode, MarketplaceJobTypes.OrderRecoverySync), status, createdAt.AddSeconds(5), null);
        job.JobDedupKey = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:{job.Id:N}:orders";
        if (status is JobStatus.Leased) { job.CompletedAt = null; job.LeaseExpiresAt = createdAt.AddHours(4); }
        return job;
    }

    private async Task Sync()
    {
        await using var db = fixture.CreateContext();
        await new OperationalIssueSync(db, fixture.TimeProvider).RunAsync(CancellationToken.None);
    }

    // The pass at a fixed moment: a test that seeds its rows from fixture.Now reads "N minutes ago" the same on a slow runner,
    // where the real clock would have moved on by the time the pass runs (a 50-minute stall read 52 under load).
    private async Task Sync(DateTimeOffset at)
    {
        await using var db = fixture.CreateContext();
        await new OperationalIssueSync(db, new Contracts.FrozenClock(at)).RunAsync(CancellationToken.None);
    }

    private async Task<OperationalIssue> IssueAsync(Tenant tenant, string key)
    {
        await using var db = fixture.CreateContext();
        return await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == key);
    }

    private async Task Seed(Tenant? tenant = null, PlatformConnection[]? connections = null, IntegrationJob[]? jobs = null)
    {
        await using var db = fixture.CreateContext();
        if (tenant is not null) db.Tenants.Add(tenant);
        if (connections is not null) db.PlatformConnections.AddRange(connections);
        if (jobs is not null) db.IntegrationJobs.AddRange(jobs);
        await db.SaveChangesAsync();
    }

    private static MarketplaceVariantLink Link(Tenant tenant, PlatformConnection connection, ProductVariant variant, string externalId, string? health, DateTimeOffset? changedAt) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        ConnectionId = connection.Id,
        VariantId = variant.Id,
        ExternalId = externalId,
        HealthStatus = health,
        HealthChangedAt = changedAt,
        HealthReason = health is null ? null : "Test nedeni.",
        Version = 1
    };

    private static IntegrationJob Job(Tenant tenant, PlatformConnection connection, string jobType, JobStatus status, DateTimeOffset at, string? code)
    {
        var id = Guid.CreateVersion7();
        return new IntegrationJob
        {
            Id = id,
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            JobType = jobType,
            PayloadJson = "{}",
            PayloadVersion = 1,
            PayloadHash = "h",
            JobDedupKey = $"issue-lifecycle:{id:N}",
            EffectIdempotencyKey = $"issue-lifecycle:{id:N}",
            Status = status,
            AvailableAt = at,
            CorrelationId = "issue-lifecycle",
            CreatedAt = at.AddSeconds(-5),
            StartedAt = at,
            CompletedAt = at.AddSeconds(1),
            LastErrorCode = code,
            LastErrorSummary = code is null ? null : $"{code} özeti",
            AttemptCount = 1,
            Version = 1
        }.Stamped();
    }

    private static Tenant NewTenant(string code)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, Version = 1 };
        CreatedTenants.Add(tenant.Id);
        return tenant;
    }

    private static PlatformConnection NewConnection(Tenant tenant, string platformCode) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = $"{platformCode} sorun testi",
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = "{}",
        Version = 1
    };

    private static (Product Product, ProductVariant Variant) NewVariant(Tenant tenant, string sku)
    {
        var now = DateTimeOffset.UtcNow;
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Sorun Ürünü", Description = "Sorun testi", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        return (product, NewVariant(tenant, sku, product.Id));
    }

    private static ProductVariant NewVariant(Tenant tenant, string sku, Guid productId)
    {
        var now = DateTimeOffset.UtcNow;
        var barcode = $"869{Guid.NewGuid().ToString("N")[..10]}";
        return new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = productId, Sku = sku, SkuNormalized = sku.ToUpperInvariant(), Barcode = barcode, BarcodeNormalized = barcode.ToUpperInvariant(), OptionSignature = $"Beden: {sku}", DefaultListPrice = 150m, DefaultSalePrice = 120m, CreatedAt = now, UpdatedAt = now };
    }
}
