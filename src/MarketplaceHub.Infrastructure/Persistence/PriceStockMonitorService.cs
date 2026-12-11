using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// G: what the automatic price/stock pipeline of each marketplace connection is doing, and the kill switch.
public sealed class PriceStockMonitorService(AppDbContext db, IConfiguration configuration, TimeProvider timeProvider) : IPriceStockMonitorService
{
    private static readonly string[] MarketplacePlatforms = [PlatformCodes.Trendyol, PlatformCodes.Hepsiburada, PlatformCodes.N11, PlatformCodes.Pazarama, PlatformCodes.PttAvm, PlatformCodes.Shopify];
    private static readonly string[] PipelineJobTypes = [MarketplaceJobTypes.PriceInventorySync, MarketplaceJobTypes.StockProjectionDispatch, MarketplaceJobTypes.StockReconciliation];
    private static readonly JobStatus[] QueuedStatuses = [JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled];

    public async Task<PriceStockMonitorView> MonitorAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var globalWrites = configuration.GetValue<bool>("FeatureFlags:ExternalWrites");
        var connections = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status != "DELETED" && MarketplacePlatforms.Contains(x.PlatformCode))
            .OrderBy(x => x.PlatformCode).ThenBy(x => x.DisplayName)
            .Select(x => new { x.Id, x.PlatformCode, x.DisplayName, x.Status, x.SettingsJson, x.Environment })
            .ToListAsync(cancellationToken);
        var ids = connections.Select(x => x.Id).ToArray();
        var policies = await db.ConnectionSyncPolicies.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId) && (x.ResourceType == MarketplaceExternalWritePolicies.Price || x.ResourceType == MarketplaceExternalWritePolicies.Stock || x.ResourceType == "ORDERS"))
            .Select(x => new { x.ConnectionId, x.ResourceType, x.Enabled, x.IntervalSeconds, x.IdleBackoffEnabled, x.IdleIntervalSeconds })
            .ToListAsync(cancellationToken);
        // Webhook first: whether each connection's new orders come by notification or, its notifications being unhealthy
        // or absent, by the scheduled read, judged by the scheduler's own rule.
        var subscriptions = await db.WebhookSubscriptions.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId) && x.Status == "ACTIVE" && x.ExternalSubscriptionId != null)
            .GroupBy(x => x.ConnectionId)
            .Select(group => new { ConnectionId = group.Key, LastReceivedAt = group.Max(x => x.LastReceivedAt) })
            .ToDictionaryAsync(x => x.ConnectionId, x => x.LastReceivedAt, cancellationToken);
        var webhookHealthy = new HashSet<Guid>();
        foreach (var connectionId in subscriptions.Keys)
            if (await ScheduledJobProducer.WebhookHealthyAsync(db, tenantId, connectionId, now, cancellationToken)) webhookHealthy.Add(connectionId);
        var lastSuccess = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId != null && ids.Contains(x.ConnectionId.Value) && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.Status == JobStatus.Succeeded)
            .GroupBy(x => x.ConnectionId!.Value)
            .Select(group => new { ConnectionId = group.Key, At = group.Max(x => x.CompletedAt) })
            .ToDictionaryAsync(x => x.ConnectionId, x => x.At, cancellationToken);
        var queued = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId != null && ids.Contains(x.ConnectionId.Value) && PipelineJobTypes.Contains(x.JobType) && QueuedStatuses.Contains(x.Status))
            .GroupBy(x => x.ConnectionId!.Value)
            .Select(group => new { ConnectionId = group.Key, Count = group.Count(), Waiting = group.Count(x => x.LastErrorCode == OrderFreshnessGatePolicy.WaitCode) })
            .ToDictionaryAsync(x => x.ConnectionId, cancellationToken);
        var failed = await FailedPushes(db, tenantId, ids)
            .Select(x => new { ConnectionId = x.ConnectionId!.Value, x.Id, x.Status, x.LastErrorCode, x.LastErrorSummary, x.CompletedAt })
            .ToListAsync(cancellationToken);
        var issuePrefix = PriceInventoryOfferIssues.KeyPrefix;
        var offerIssues = await PriceInventoryOfferIssues.Open(db, tenantId, issuePrefix)
            .Select(x => new { x.DedupeKey, x.Code, x.Summary, x.LastSeenAt })
            .ToListAsync(cancellationToken);
        // Only the links nobody marked "Görüldü" count (owner, 2 Dec 2026); the window still lists the marked ones.
        var linkHealth = await Unseen(db, BrokenLinks(db, tenantId, ids))
            .GroupBy(x => new { x.ConnectionId, x.HealthStatus })
            .Select(group => new { group.Key.ConnectionId, group.Key.HealthStatus, Count = group.Count() })
            .ToListAsync(cancellationToken);
        // The open problems marked "Görüldü": counted apart, never in the numbers above (owner, 3 Dec 2026).
        var unlinkedTotals = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId) && x.HealthStatus == MarketplaceVariantLinkHealth.Unlinked)
            .GroupBy(x => x.ConnectionId)
            .Select(group => new { ConnectionId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(x => x.ConnectionId, x => x.Count, cancellationToken);
        var brokenTotals = await BrokenLinks(db, tenantId, ids)
            .GroupBy(x => x.ConnectionId)
            .Select(group => new { ConnectionId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(x => x.ConnectionId, x => x.Count, cancellationToken);
        var failedTotals = await FailedPushes(db, tenantId, ids, includeAcknowledged: true)
            .GroupBy(x => new { ConnectionId = x.ConnectionId!.Value, Review = x.Status == JobStatus.ManualReview })
            .Select(group => new { group.Key.ConnectionId, group.Key.Review, Count = group.Count() })
            .ToListAsync(cancellationToken);
        // Which panel products those broken links belong to (read only when there are any).
        var lostLinks = linkHealth.Count == 0 ? [] : await (
                from link in Unseen(db, db.MarketplaceVariantLinks.AsNoTracking())
                join variant in db.ProductVariants.AsNoTracking() on link.VariantId equals variant.Id
                join product in EffectiveCatalog.Products(db) on variant.ProductId equals product.Id
                where link.TenantId == tenantId && variant.TenantId == tenantId && product.TenantId == tenantId && ids.Contains(link.ConnectionId)
                    && (link.HealthStatus == MarketplaceVariantLinkHealth.NotFound || link.HealthStatus == MarketplaceVariantLinkHealth.Rejected)
                select new LostLink(link.ConnectionId, product.Id, product.Title, link.HealthStatus!, variant.Sku, link.HealthChangedAt))
            .ToListAsync(cancellationToken);

        var rows = connections.Select(connection =>
        {
            var master = globalWrites && StockProjectionOutbox.StoredExternalWritesEnabled(connection.SettingsJson);
            var price = policies.Any(x => x.ConnectionId == connection.Id && x.ResourceType == MarketplaceExternalWritePolicies.Price && x.Enabled);
            var stock = policies.Any(x => x.ConnectionId == connection.Id && x.ResourceType == MarketplaceExternalWritePolicies.Stock && x.Enabled);
            var prefix = PriceInventoryOfferIssues.ConnectionPrefix(connection.Id);
            var issues = offerIssues.Where(x => x.DedupeKey.StartsWith(prefix, StringComparison.Ordinal)).OrderByDescending(x => x.LastSeenAt).ToList();
            var failures = failed.Where(x => x.ConnectionId == connection.Id).ToList();
            var latest = failures.OrderByDescending(x => x.CompletedAt ?? DateTimeOffset.MinValue).FirstOrDefault();
            queued.TryGetValue(connection.Id, out var queue);
            var healthy = webhookHealthy.Contains(connection.Id);
            var orderRead = policies.FirstOrDefault(x => x.ConnectionId == connection.Id && x.ResourceType == "ORDERS" && x.Enabled);
            int? orderReadInterval = orderRead is null ? null : SyncCadencePolicy.EffectiveSeconds(connection.PlatformCode, "ORDERS", connection.Environment,
                Math.Clamp(orderRead.IntervalSeconds, 30, ScheduledOrderPollingCadencePolicy.MaximumIntervalSeconds), orderRead.IdleBackoffEnabled, orderRead.IdleIntervalSeconds, healthy, null, now);
            return new PriceStockConnectionMonitorView(
                connection.Id,
                connection.PlatformCode,
                connection.DisplayName,
                connection.Status,
                master,
                price,
                stock,
                AutomaticPriceStockWriteGate.IsOpen(master, price, stock),
                lastSuccess.GetValueOrDefault(connection.Id),
                queue?.Count ?? 0,
                queue?.Waiting ?? 0,
                failures.Count(x => x.Status != JobStatus.ManualReview),
                failures.Count(x => x.Status == JobStatus.ManualReview),
                issues.Count,
                linkHealth.Where(x => x.ConnectionId == connection.Id && x.HealthStatus == MarketplaceVariantLinkHealth.NotFound).Sum(x => x.Count),
                linkHealth.Where(x => x.ConnectionId == connection.Id && x.HealthStatus == MarketplaceVariantLinkHealth.Rejected).Sum(x => x.Count),
                latest is null ? null : new PriceStockPushFailureView(latest.Id, latest.LastErrorCode, JobErrorMessages.Display(latest.LastErrorCode, latest.LastErrorSummary), latest.Status.ToString(), latest.CompletedAt),
                issues.Take(10).Select(x => new PriceStockOfferIssueView(x.Code, x.Summary, x.LastSeenAt)).ToList(),
                WebhookPollingPolicy.OrderSource(subscriptions.ContainsKey(connection.Id), healthy),
                subscriptions.GetValueOrDefault(connection.Id),
                orderReadInterval,
                LostListings(lostLinks.Where(x => x.ConnectionId == connection.Id)),
                Math.Max(0, failedTotals.Where(x => x.ConnectionId == connection.Id && !x.Review).Sum(x => x.Count) - failures.Count(x => x.Status != JobStatus.ManualReview)),
                Math.Max(0, brokenTotals.GetValueOrDefault(connection.Id) - linkHealth.Where(x => x.ConnectionId == connection.Id).Sum(x => x.Count)),
                Math.Max(0, failedTotals.Where(x => x.ConnectionId == connection.Id && x.Review).Sum(x => x.Count) - failures.Count(x => x.Status == JobStatus.ManualReview)),
                unlinkedTotals.GetValueOrDefault(connection.Id));
        }).ToList();
        return new PriceStockMonitorView(now, rows);
    }

    // The sends still open by the shared rule (OpenJobFailures: unseen, a review always, a failure until every variant it
    // carried was taken by a later send): the monitor's FailedPushes7d and ManualReviewPushes and the failed-pushes list read the same rows.
    private static IQueryable<IntegrationJob> FailedPushes(AppDbContext db, Guid tenantId, Guid[] ids, bool includeAcknowledged = false) =>
        OpenJobFailures.Query(db, tenantId, includeAcknowledged: includeAcknowledged)
            .Where(x => x.ConnectionId != null && ids.Contains(x.ConnectionId.Value) && x.JobType == MarketplaceJobTypes.PriceInventorySync);

    // The links the marketplace no longer holds or refused: the monitor's NotFoundLinks/RejectedLinks and the lost-links list.
    private static IQueryable<MarketplaceVariantLink> BrokenLinks(AppDbContext db, Guid tenantId, Guid[] ids) =>
        db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId) && (x.HealthStatus == MarketplaceVariantLinkHealth.NotFound || x.HealthStatus == MarketplaceVariantLinkHealth.Rejected));

    // Stage 2 (plan 2 Dec 2026): a broken link leaves the counters while its LISTING_MISSING issue is open and marked
    // "Görüldü" and the mark holds (MarkHolds).
    internal static IQueryable<MarketplaceVariantLink> Unseen(AppDbContext db, IQueryable<MarketplaceVariantLink> links)
    {
        var kind = OperationalIssueKinds.ListingMissing;
        return links.Where(x => !db.OperationalIssues.Any(issue => issue.TenantId == x.TenantId && issue.ConnectionId == x.ConnectionId && issue.Kind == kind
            && issue.Subject == x.VariantId.ToString() && issue.Status != IssueStatus.Resolved && issue.AcknowledgedAt != null
            && (x.HealthChangedAt == null || issue.AcknowledgedStateAt != null && x.HealthChangedAt <= issue.AcknowledgedStateAt)));
    }

    // A "Görüldü" on a broken link holds while the link is in the state it was marked in (owner, 3 Dec 2026: a known problem
    // is not a new one): the mark keeps the link's HealthChangedAt of that moment (AcknowledgedStateAt). The nightly
    // re-check of a code still missing writes nothing and keeps it. Any change of the link's health after the mark (healed
    // and broken again, even between two issue-sync passes, or REJECTED become NOT_FOUND) is a new state that counts again.
    // Unseen is the same rule in SQL.
    internal static bool MarkHolds(DateTimeOffset? acknowledgedAt, DateTimeOffset? acknowledgedStateAt, DateTimeOffset? healthChangedAt) =>
        acknowledgedAt is not null && (healthChangedAt is null || acknowledgedStateAt is { } state && healthChangedAt <= state);

    private static ServiceResult<T> ConnectionNotFound<T>() => ServiceResult<T>.Fail("CONNECTION_NOT_FOUND", "Pazaryeri bağlantısı bulunamadı.", 404);

    // A connection the monitor shows: the tenant's, not deleted, a marketplace.
    private Task<bool> MonitoredAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        db.PlatformConnections.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.Status != "DELETED" && MarketplacePlatforms.Contains(x.PlatformCode), cancellationToken);

    private sealed record VariantFacts(Guid VariantId, Guid ProductId, string Sku, string? Barcode, string OptionSignature, decimal? ListPrice, decimal? SalePrice, string Title);

    // The variants and their cards (as the catalog shows them), in two queries for the whole set.
    private async Task<Dictionary<Guid, VariantFacts>> VariantFactsAsync(Guid tenantId, Guid[] variantIds, CancellationToken cancellationToken)
    {
        if (variantIds.Length == 0) return [];
        return await (from variant in db.ProductVariants.AsNoTracking()
                      join product in EffectiveCatalog.Products(db) on variant.ProductId equals product.Id
                      where variant.TenantId == tenantId && product.TenantId == tenantId && variantIds.Contains(variant.Id)
                      select new VariantFacts(variant.Id, product.Id, variant.Sku, variant.Barcode, variant.OptionSignature, variant.DefaultListPrice, variant.DefaultSalePrice, product.Title))
            .ToDictionaryAsync(x => x.VariantId, cancellationToken);
    }

    internal static string? VariantLabel(string? signature)
    {
        var values = VariantOptionSignature.Parse(signature).Select(option => option.Value).Where(value => !string.IsNullOrWhiteSpace(value)).ToList();
        return values.Count == 0 ? null : string.Join(" / ", values);
    }

    public async Task<ServiceResult<PriceStockInvalidOffersView>> InvalidOffersAsync(Guid tenantId, Guid connectionId, string? search, string? reason, int page, int pageSize, CancellationToken cancellationToken)
    {
        if (!await MonitoredAsync(tenantId, connectionId, cancellationToken)) return ConnectionNotFound<PriceStockInvalidOffersView>();
        var issues = await PriceInventoryOfferIssues.Open(db, tenantId, PriceInventoryOfferIssues.ConnectionPrefix(connectionId))
            .Select(x => new { x.DedupeKey, x.Code, x.Summary, x.LastSeenAt })
            .ToListAsync(cancellationToken);
        var variantIds = issues.Select(x => PriceInventoryOfferIssues.VariantOf(x.DedupeKey)).OfType<Guid>().Distinct().ToArray();
        var variants = await VariantFactsAsync(tenantId, variantIds, cancellationToken);
        var offers = variantIds.Length == 0 ? [] : await db.ChannelOffers.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId))
            .Select(x => new { x.Id, x.VariantId, x.ListPrice, x.SalePrice, x.Currency })
            .ToListAsync(cancellationToken);
        var offerByVariant = offers.GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => group.First());
        var rows = issues.Select(issue =>
        {
            var variantId = PriceInventoryOfferIssues.VariantOf(issue.DedupeKey) ?? Guid.Empty;
            variants.TryGetValue(variantId, out var variant);
            offerByVariant.TryGetValue(variantId, out var offer);
            return new PriceStockInvalidOfferView(offer?.Id, variantId, variant?.ProductId, variant?.Sku, variant?.Barcode, variant?.Title, VariantLabel(variant?.OptionSignature),
                issue.Code, issue.Summary, variant?.ListPrice, variant?.SalePrice, offer?.ListPrice, offer?.SalePrice, offer?.Currency, issue.LastSeenAt);
        }).ToList();
        var reasons = rows.GroupBy(x => x.ReasonCode, StringComparer.Ordinal).Select(group => new PriceStockReasonCountView(group.Key, group.Count()))
            .OrderByDescending(x => x.Count).ThenBy(x => x.Code, StringComparer.Ordinal).ToList();
        var term = search?.Trim();
        var wantedReason = reason?.Trim();
        var filtered = rows
            .Where(x => string.IsNullOrEmpty(wantedReason) || string.Equals(x.ReasonCode, wantedReason, StringComparison.OrdinalIgnoreCase))
            .Where(x => string.IsNullOrEmpty(term) || Contains(x.Sku, term) || Contains(x.Barcode, term) || TurkishSearchText.Contains(x.ProductTitle, term!))
            .OrderByDescending(x => x.LastSeenAt).ThenBy(x => x.Sku, StringComparer.Ordinal).ThenBy(x => x.VariantId)
            .ToList();
        return ServiceResult<PriceStockInvalidOffersView>.Ok(new(filtered.Skip((page - 1) * pageSize).Take(pageSize).ToList(), page, pageSize, rows.Count, filtered.Count, reasons, PriceStockOfferIssueCodes.All));

        static bool Contains(string? value, string term) => value is not null && value.Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    // At most one list page's worth of offers a request (the window marks the rows it shows).
    public const int NoProblemLimit = 500;

    // "Sorun Yok" (owner, 24 Nov 2026): the open offer issues of the named variants are resolved with the mark and the
    // values the send judged (OfferIssueNoProblem), one audit record each. Panel records only: no offer, price or job is
    // touched and nothing is sent. A variant with no open issue (closed already, or never listed) counts as closed.
    public async Task<ServiceResult<PriceStockOfferNoProblemView>> MarkOffersNoProblemAsync(Guid tenantId, Guid connectionId, IReadOnlyList<Guid> variantIds, Guid actorUserId, string correlationId, CancellationToken cancellationToken)
    {
        var ids = (variantIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0) return ServiceResult<PriceStockOfferNoProblemView>.Fail("VARIANTS_REQUIRED", "İşaretlenecek en az bir teklif seçin.", 422);
        if (ids.Length > NoProblemLimit) return ServiceResult<PriceStockOfferNoProblemView>.Fail("TOO_MANY_VARIANTS", $"Bir seferde en çok {NoProblemLimit} teklif işaretlenebilir.", 422);
        if (!await MonitoredAsync(tenantId, connectionId, cancellationToken)) return ConnectionNotFound<PriceStockOfferNoProblemView>();
        var keys = ids.Select(id => PriceInventoryOfferIssues.Key(connectionId, id)).ToArray();
        var issues = await db.OperationalIssues
            .Where(x => x.TenantId == tenantId && keys.Contains(x.DedupeKey) && x.Status != IssueStatus.Resolved)
            .ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        foreach (var issue in issues)
        {
            var fingerprint = PriceInventoryOfferIssues.VariantOf(issue.DedupeKey) is { } variantId
                ? (await OfferIssueNoProblem.CurrentAsync(db, tenantId, connectionId, variantId, issue.Code, cancellationToken)).Current
                : OfferIssueNoProblem.CurrentShape + OfferIssueNoProblem.Fingerprint(issue.Code, null, null, null);
            issue.Status = IssueStatus.Resolved;
            issue.ResolvedAt = now;
            issue.ResolutionKind = OperationalIssueKinds.ResolvedUser;
            issue.Summary += OfferIssueNoProblem.Mark(fingerprint);
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = actorUserId,
                Action = OfferIssueNoProblem.AuditAction,
                TargetType = nameof(OperationalIssue),
                TargetId = issue.Id.ToString("D"),
                Reason = $"Gönderilemeyen teklif 'Sorun Yok' olarak işaretlendi ({issue.Code}); pazaryerine bir şey gönderilmedi.",
                CorrelationId = correlationId,
                CreatedAt = now
            });
        }
        if (issues.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            // Their bell entries are read with them (stage 5).
            await OperationalIssueAlerts.ReadForAsync(db, tenantId, issues.Select(x => x.Id).ToList(), now, cancellationToken);
        }
        return ServiceResult<PriceStockOfferNoProblemView>.Ok(new(issues.Count, ids.Length - issues.Count));
    }

    public async Task<ServiceResult<PriceStockFailedPushesView>> FailedPushesAsync(Guid tenantId, Guid connectionId, string? kind, int page, int pageSize, CancellationToken cancellationToken)
    {
        var manualReview = (kind?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "failed" => false,
            "manual-review" => true,
            _ => throw new ArgumentException("kind failed ya da manual-review olmalıdır.")
        };
        if (!await MonitoredAsync(tenantId, connectionId, cancellationToken)) return ConnectionNotFound<PriceStockFailedPushesView>();
        // The window lists the sends the owner marked "Görüldü" too (owner, 3 Dec 2026), after the unseen ones the monitor counts.
        var query = FailedPushes(db, tenantId, [connectionId], includeAcknowledged: true).Where(x => manualReview ? x.Status == JobStatus.ManualReview : x.Status != JobStatus.ManualReview);
        var total = await query.CountAsync(cancellationToken);
        var rows = query.Select(x => new
        {
            x.Id,
            x.LastErrorCode,
            x.LastErrorSummary,
            x.Status,
            x.CompletedAt,
            Seen = db.IntegrationJobAcknowledgements.Where(mark => mark.JobId == x.Id && mark.AcknowledgedAt >= (x.CompletedAt ?? x.CreatedAt)).Select(mark => (DateTimeOffset?)mark.AcknowledgedAt).FirstOrDefault()
        });
        var unseen = await rows.CountAsync(x => x.Seen == null, cancellationToken);
        var items = await rows.OrderBy(x => x.Seen != null).ThenByDescending(x => x.CompletedAt).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .ToListAsync(cancellationToken);
        return ServiceResult<PriceStockFailedPushesView>.Ok(new(
            items.Select(x => new PriceStockPushFailureView(x.Id, x.LastErrorCode, JobErrorMessages.Display(x.LastErrorCode, x.LastErrorSummary), x.Status.ToString(), x.CompletedAt, x.Seen)).ToList(),
            page, pageSize, total, unseen));
    }

    public async Task<ServiceResult<PriceStockLostLinksView>> LostLinksAsync(Guid tenantId, Guid connectionId, string? health, int page, int pageSize, CancellationToken cancellationToken)
    {
        var wanted = health?.Trim().ToUpperInvariant() switch
        {
            null or "" => null,
            MarketplaceVariantLinkHealth.NotFound => MarketplaceVariantLinkHealth.NotFound,
            MarketplaceVariantLinkHealth.Rejected => MarketplaceVariantLinkHealth.Rejected,
            MarketplaceVariantLinkHealth.Unlinked => MarketplaceVariantLinkHealth.Unlinked,
            _ => throw new ArgumentException("health NOT_FOUND, REJECTED ya da UNLINKED olmalıdır.")
        };
        if (!await MonitoredAsync(tenantId, connectionId, cancellationToken)) return ConnectionNotFound<PriceStockLostLinksView>();
        // UNLINKED: the links the owner removed, listed only when asked (for "Eşleştirmeyi Geri Al"); never a problem.
        var query = wanted == MarketplaceVariantLinkHealth.Unlinked
            ? db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.HealthStatus == MarketplaceVariantLinkHealth.Unlinked)
            : BrokenLinks(db, tenantId, [connectionId]).Where(x => wanted == null || x.HealthStatus == wanted);
        var total = await query.CountAsync(cancellationToken);
        var unseenQuery = Unseen(db, query);
        var unseen = await unseenQuery.CountAsync(cancellationToken);
        // The unseen links first, then the seen ones (the window's Görülenler), each oldest break first.
        var skip = (page - 1) * pageSize;
        var links = skip >= unseen ? [] : await unseenQuery.OrderBy(x => x.HealthChangedAt).ThenBy(x => x.VariantId)
            .Skip(skip).Take(pageSize)
            .Select(x => new { x.VariantId, x.HealthStatus, x.HealthChangedAt, x.LastSeenAt, x.ExternalId, x.HealthReason })
            .ToListAsync(cancellationToken);
        if (links.Count < pageSize && total > unseen)
            links.AddRange(await query.Where(x => !unseenQuery.Any(other => other.Id == x.Id)).OrderBy(x => x.HealthChangedAt).ThenBy(x => x.VariantId)
                .Skip(Math.Max(0, skip - unseen)).Take(pageSize - links.Count)
                .Select(x => new { x.VariantId, x.HealthStatus, x.HealthChangedAt, x.LastSeenAt, x.ExternalId, x.HealthReason })
                .ToListAsync(cancellationToken));
        var variants = await VariantFactsAsync(tenantId, links.Select(x => x.VariantId).Distinct().ToArray(), cancellationToken);
        var marks = await ListingIssuesAsync(tenantId, connectionId, links.Select(x => x.VariantId).ToArray(), cancellationToken);
        return ServiceResult<PriceStockLostLinksView>.Ok(new(links.Select(link =>
        {
            variants.TryGetValue(link.VariantId, out var variant);
            // The same rule as Unseen: an open issue whose mark holds.
            var mark = marks.GetValueOrDefault(link.VariantId);
            var seen = mark is { Status: not IssueStatus.Resolved } && MarkHolds(mark.AcknowledgedAt, mark.AcknowledgedStateAt, link.HealthChangedAt);
            return new PriceStockLostLinkView(link.VariantId, variant?.ProductId, variant?.Sku, variant?.Barcode, variant?.Title, VariantLabel(variant?.OptionSignature), link.HealthStatus!, link.HealthChangedAt,
                MarketplaceVariantLinkHealth.IsListingPlaceholder(link.ExternalId) ? null : link.ExternalId, link.HealthReason,
                seen ? mark!.AcknowledgedAt : null, seen ? mark!.AcknowledgedByName : null);
        }).ToList(), page, pageSize, total, unseen));
    }

    // The LISTING_MISSING issue of each named variant on the connection (tracked: the actions write them).
    private async Task<Dictionary<Guid, OperationalIssue>> ListingIssuesAsync(Guid tenantId, Guid connectionId, Guid[] variantIds, CancellationToken cancellationToken)
    {
        if (variantIds.Length == 0) return [];
        var keys = variantIds.Select(id => OperationalIssueKeys.Listing(connectionId, id)).ToArray();
        var issues = await db.OperationalIssues.Where(x => x.TenantId == tenantId && keys.Contains(x.DedupeKey)).ToListAsync(cancellationToken);
        return issues.Where(x => Guid.TryParse(x.Subject, out _)).GroupBy(x => Guid.Parse(x.Subject!)).ToDictionary(group => group.Key, group => group.First());
    }

    // At most one list page's worth of rows a request (the window acts on the rows it shows).
    public const int LostLinkActionLimit = 500;

    private static ServiceResult<T>? LostLinkSelectionError<T>(Guid[] ids) =>
        ids.Length == 0 ? ServiceResult<T>.Fail("VARIANTS_REQUIRED", "En az bir varyant seçin.", 422)
        : ids.Length > LostLinkActionLimit ? ServiceResult<T>.Fail("TOO_MANY_VARIANTS", $"Bir seferde en çok {LostLinkActionLimit} varyant seçilebilir.", 422)
        : null;

    // The named variants' links on the connection that are broken now (tracked).
    private Task<List<MarketplaceVariantLink>> BrokenLinksOfAsync(Guid tenantId, Guid connectionId, Guid[] variantIds, CancellationToken cancellationToken) =>
        db.MarketplaceVariantLinks
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId)
                && (x.HealthStatus == MarketplaceVariantLinkHealth.NotFound || x.HealthStatus == MarketplaceVariantLinkHealth.Rejected))
            .ToListAsync(cancellationToken);

    public const string LostLinkAcknowledgedAction = "LISTING_MISSING_ACKNOWLEDGED";
    public const string LostLinkAcknowledgementClearedAction = "LISTING_MISSING_ACKNOWLEDGEMENT_CLEARED";
    public const string LostLinkRemovedAction = "VARIANT_LINK_REMOVED";
    public const string LostLinkRestoredAction = "VARIANT_LINK_RESTORED";

    // Stage 2 "Görüldü" (owner, 2 Dec 2026, decision 3): the broken link leaves the counters and stays listed (faded); the
    // mark sits on the link's LISTING_MISSING issue (opened here when the issue sync has not yet) and holds until the link
    // changes health again. Clear is its "Geri Al". One audit record per changed link; panel records only.
    public async Task<ServiceResult<PriceStockLostLinksAcknowledgeView>> AcknowledgeLostLinksAsync(Guid tenantId, Guid connectionId,
        IReadOnlyList<Guid> variantIds, bool clear, Guid actorUserId, string correlationId, CancellationToken cancellationToken)
    {
        var ids = (variantIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (LostLinkSelectionError<PriceStockLostLinksAcknowledgeView>(ids) is { } invalid) return invalid;
        var connection = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == connectionId && x.Status != "DELETED" && MarketplacePlatforms.Contains(x.PlatformCode))
            .Select(x => new { x.PlatformCode })
            .SingleOrDefaultAsync(cancellationToken);
        if (connection is null) return ConnectionNotFound<PriceStockLostLinksAcknowledgeView>();
        var links = await BrokenLinksOfAsync(tenantId, connectionId, ids, cancellationToken);
        var issues = await ListingIssuesAsync(tenantId, connectionId, links.Select(x => x.VariantId).ToArray(), cancellationToken);
        var now = timeProvider.GetUtcNow();
        var userName = clear ? null : await db.Users.AsNoTracking().Where(user => user.Id == actorUserId).Select(user => user.DisplayName).SingleOrDefaultAsync(cancellationToken);
        int changed = 0, unchanged = 0;
        foreach (var link in links)
        {
            issues.TryGetValue(link.VariantId, out var issue);
            var holds = issue is { Status: not IssueStatus.Resolved } && MarkHolds(issue.AcknowledgedAt, issue.AcknowledgedStateAt, link.HealthChangedAt);
            if (clear ? !holds : holds) { unchanged++; continue; }
            if (clear) IssueRecorder.ClearAcknowledgement(issue!);
            else
            {
                if (issue is null)
                {
                    issue = OperationalIssueSync.NewListingIssue(tenantId, connectionId, link.VariantId, link.HealthStatus!,
                        OperationalIssueSync.ListingSummary(connection.PlatformCode, link.HealthStatus!, link.HealthReason), link.HealthChangedAt ?? now);
                    db.OperationalIssues.Add(issue);
                }
                else if (issue.Status == IssueStatus.Resolved)
                {
                    IssueRecorder.Reopen(issue, now);
                    issue.OccurrenceCount++;
                }
                issue.AcknowledgedAt = now;
                issue.AcknowledgedByUserId = actorUserId;
                issue.AcknowledgedByName = userName;
                issue.AcknowledgedStateAt = link.HealthChangedAt;
            }
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = actorUserId,
                Action = clear ? LostLinkAcknowledgementClearedAction : LostLinkAcknowledgedAction,
                TargetType = nameof(MarketplaceVariantLink),
                TargetId = link.Id.ToString("D"),
                Reason = clear
                    ? $"Bulunamayan ilanın 'Görüldü' işareti kaldırıldı ({link.HealthStatus}, varyant {link.VariantId:D})."
                    : $"Bulunamayan ilan 'Görüldü' olarak işaretlendi ({link.HealthStatus}, varyant {link.VariantId:D}); eşleştirme ve pazaryeri değişmedi.",
                CorrelationId = correlationId,
                CreatedAt = now
            });
            changed++;
        }
        if (changed > 0)
        {
            try { await db.SaveChangesAsync(cancellationToken); }
            catch (DbUpdateException)
            {
                // The issue sync saved the same record (xmin) or opened it under the same key meanwhile.
                db.ChangeTracker.Clear();
                return ServiceResult<PriceStockLostLinksAcknowledgeView>.Fail("LOST_LINKS_CHANGED", "Kayıtlar bu sırada değişti; pencereyi yenileyip yeniden deneyin.", 409);
            }
        }
        return ServiceResult<PriceStockLostLinksAcknowledgeView>.Ok(new(changed, unchanged, ids.Length - links.Count));
    }

    // Stage 2 "Eşleştirmeyi Kaldır" (owner, 2-3 Dec 2026): the owner's own action, never an automatic one. Only a broken
    // link (NOT_FOUND / REJECTED) is taken, and it is kept as UNLINKED, not deleted: with no link a send would fall back to
    // the listing's barcode, while an UNLINKED link leaves the variant out of every send on this marketplace (automatic,
    // retried, nightly or full reconcile, a variant-scoped one from the panel) and no read revives it. Its LISTING_MISSING
    // issue closes as the owner's; the marketplace values last known stay for an undo. One audit record per link with the
    // code it held. Nothing is sent to the marketplace. undo: "Eşleştirmeyi Geri Al" brings the previous state back (the
    // link counts as missing again, its issue reopens unseen).
    public Task<ServiceResult<PriceStockLostLinksUnlinkView>> UnlinkLostLinksAsync(Guid tenantId, Guid connectionId, IReadOnlyList<Guid> variantIds, Guid actorUserId, string correlationId, CancellationToken cancellationToken) =>
        ChangeUnlinkAsync(tenantId, connectionId, variantIds, undo: false, actorUserId, correlationId, cancellationToken);

    public Task<ServiceResult<PriceStockLostLinksUnlinkView>> RelinkLostLinksAsync(Guid tenantId, Guid connectionId, IReadOnlyList<Guid> variantIds, Guid actorUserId, string correlationId, CancellationToken cancellationToken) =>
        ChangeUnlinkAsync(tenantId, connectionId, variantIds, undo: true, actorUserId, correlationId, cancellationToken);

    private async Task<ServiceResult<PriceStockLostLinksUnlinkView>> ChangeUnlinkAsync(Guid tenantId, Guid connectionId, IReadOnlyList<Guid> variantIds, bool undo, Guid actorUserId, string correlationId, CancellationToken cancellationToken)
    {
        var ids = (variantIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (LostLinkSelectionError<PriceStockLostLinksUnlinkView>(ids) is { } invalid) return invalid;
        if (!await MonitoredAsync(tenantId, connectionId, cancellationToken)) return ConnectionNotFound<PriceStockLostLinksUnlinkView>();
        // The links are locked while they are judged and changed: a scan or lookup healing one meanwhile (an update that
        // does not raise the row version) waits, and a link healed just before is no longer broken and stays.
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        var notFound = MarketplaceVariantLinkHealth.NotFound;
        var rejected = MarketplaceVariantLinkHealth.Rejected;
        var unlinked = MarketplaceVariantLinkHealth.Unlinked;
        var links = undo
            ? await db.MarketplaceVariantLinks.FromSqlInterpolated($"""
                SELECT * FROM catalog.marketplace_variant_links
                WHERE "TenantId" = {tenantId} AND "ConnectionId" = {connectionId} AND "VariantId" = ANY({ids}) AND "HealthStatus" = {unlinked}
                FOR UPDATE
                """).ToListAsync(cancellationToken)
            : await db.MarketplaceVariantLinks.FromSqlInterpolated($"""
                SELECT * FROM catalog.marketplace_variant_links
                WHERE "TenantId" = {tenantId} AND "ConnectionId" = {connectionId} AND "VariantId" = ANY({ids}) AND "HealthStatus" IN ({notFound}, {rejected})
                FOR UPDATE
                """).ToListAsync(cancellationToken);
        if (links.Count == 0) return ServiceResult<PriceStockLostLinksUnlinkView>.Ok(new(0, ids.Length));
        var issues = undo ? [] : await ListingIssuesAsync(tenantId, connectionId, links.Select(x => x.VariantId).ToArray(), cancellationToken);
        var now = timeProvider.GetUtcNow();
        var closed = new List<Guid>();
        foreach (var link in links)
        {
            var before = link.HealthStatus!;
            if (undo)
            {
                var previous = MarketplaceVariantLinkHealth.UnlinkedPrevious(link.HealthReason);
                link.HealthStatus = previous;
                link.HealthReason = previous == rejected ? "Eşleştirme geri alındı; pazaryeri bu kodu daha önce iki kez reddetmişti." : MarketplaceVariantLinkHealth.NotFoundReason;
            }
            else
            {
                link.HealthStatus = unlinked;
                link.HealthReason = MarketplaceVariantLinkHealth.UnlinkedReasonPrefix + before;
                if (issues.TryGetValue(link.VariantId, out var issue) && issue.Status != IssueStatus.Resolved)
                {
                    IssueRecorder.Close(issue, now, OperationalIssueKinds.ResolvedUser);
                    closed.Add(issue.Id);
                }
            }
            link.HealthChangedAt = now;
            link.BumpVersion();
            var codes = $"varyant {link.VariantId:D}, kod {link.ExternalId}" + (link.ExternalBarcode is null ? "" : $", barkod {link.ExternalBarcode}") + (link.ExternalSku is null ? "" : $", stok kodu {link.ExternalSku}");
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = actorUserId,
                Action = undo ? LostLinkRestoredAction : LostLinkRemovedAction,
                TargetType = nameof(MarketplaceVariantLink),
                TargetId = link.Id.ToString("D"),
                Reason = CatalogAttributeService.Short(undo
                    ? $"Kaldırılan eşleştirme geri alındı ({link.HealthStatus}, {codes}); bulunamayan ilan olarak yeniden sayılır, pazaryerine bir şey gönderilmedi."
                    : $"Bulunamayan ilanın eşleştirmesi kaldırıldı ({before}, {codes}); bu varyanta otomatik gönderim yapılmaz, pazaryerine bir şey gönderilmedi.", 512),
                CorrelationId = correlationId,
                CreatedAt = now
            });
        }
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            return ServiceResult<PriceStockLostLinksUnlinkView>.Fail("LOST_LINKS_CHANGED", "Eşleştirmeler bu sırada başka bir işlemde değişti; pencereyi yenileyip yeniden deneyin.", 409);
        }
        // The closed problems' bell entries are read with them (stage 5).
        await OperationalIssueAlerts.ReadForAsync(db, tenantId, closed, now, cancellationToken);
        return ServiceResult<PriceStockLostLinksUnlinkView>.Ok(new(links.Count, ids.Length - links.Count));
    }

    internal const int LostListingProductLimit = 20;
    private const int LostListingSkuLimit = 50;

    internal sealed record LostLink(Guid ConnectionId, Guid ProductId, string Title, string HealthStatus, string Sku, DateTimeOffset? HealthChangedAt);

    // One entry per product and health, the product with the most broken variants first; its stock codes in order.
    internal static IReadOnlyList<PriceStockLostListingView> LostListings(IEnumerable<LostLink> links) => links
        .GroupBy(x => (x.ProductId, x.HealthStatus))
        .Select(group => new PriceStockLostListingView(
            group.Key.ProductId,
            group.First().Title,
            group.Key.HealthStatus,
            group.Count(),
            group.Select(x => x.Sku).Order(StringComparer.Ordinal).Take(LostListingSkuLimit).ToList(),
            group.Min(x => x.HealthChangedAt)))
        .OrderByDescending(x => x.Variants).ThenBy(x => x.Title, StringComparer.Ordinal)
        .Take(LostListingProductLimit)
        .ToList();

    public async Task<PriceStockEmergencyStopView> StopAllAutomaticWritesAsync(Guid tenantId, Guid actorUserId, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var policies = await db.ConnectionSyncPolicies
            .Where(x => x.TenantId == tenantId && x.Enabled && (x.ResourceType == MarketplaceExternalWritePolicies.Price || x.ResourceType == MarketplaceExternalWritePolicies.Stock))
            .ToListAsync(cancellationToken);
        foreach (var policy in policies)
        {
            policy.Enabled = false;
            policy.BumpVersion();
        }
        // Only the automatic pipeline stops: its dispatches, reconcile scans and automatic pushes not yet sent. A send
        // started from the panel keeps its own gate (checked again when it goes), and a batch already submitted is polled
        // to its end so its outcome and send log rows are recorded. A job already sending (leased) cannot be taken back;
        // its submit checks the policies first and stops there.
        var queued = await db.IntegrationJobs
            .Where(x => x.TenantId == tenantId && PipelineJobTypes.Contains(x.JobType) && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled))
            .ToListAsync(cancellationToken);
        var jobs = queued.Where(job => PriceStockEmergencyStopPolicy.Cancels(job.JobType, job.PayloadJson)).ToList();
        foreach (var job in jobs)
            Jobs.JobStateMachine.Cancel(db, job, now, "AUTOMATIC_WRITES_STOPPED", "Tüm otomatik yazmalar acil durdurmayla kapatıldı; iş gönderilmeden iptal edildi.", Jobs.JobEvent.None);
        // K2: one "jobs" event for the whole stop (it may close thousands of waiting jobs), not one per job.
        Jobs.JobStateMachine.PublishBulk(db, tenantId, now, JobStatus.Cancelled, jobs.Count);
        var connectionsStopped = policies.Select(x => x.ConnectionId).Distinct().Count();
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = actorUserId,
            Action = "AUTOMATIC_PRICE_STOCK_WRITES_STOPPED",
            TargetType = "PlatformConnection",
            TargetId = null,
            Reason = $"Tüm otomatik fiyat-stok yazmaları durduruldu: {connectionsStopped} bağlantı, {policies.Count} akış kapatıldı, {jobs.Count} bekleyen iş iptal edildi.",
            CorrelationId = correlationId,
            CreatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        return new PriceStockEmergencyStopView(connectionsStopped, policies.Count, jobs.Count);
    }
}

// Which queued price/stock jobs the emergency stop cancels: the automatic ones that have not reached the marketplace.
internal static class PriceStockEmergencyStopPolicy
{
    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static bool Cancels(string jobType, string payloadJson)
    {
        // A dispatch and a reconcile scan only ever start automatic sends.
        if (jobType is MarketplaceJobTypes.StockProjectionDispatch or MarketplaceJobTypes.StockReconciliation) return true;
        if (jobType != MarketplaceJobTypes.PriceInventorySync) return false;
        PriceInventoryJobPayload? payload;
        try { payload = System.Text.Json.JsonSerializer.Deserialize<PriceInventoryJobPayload>(payloadJson, JsonOptions); }
        catch (System.Text.Json.JsonException) { return false; }
        // A job whose payload cannot be read is left to its own checks rather than guessed at.
        return payload is { Automatic: true } && string.Equals(payload.Phase?.Trim(), "SUBMIT", StringComparison.OrdinalIgnoreCase);
    }
}
