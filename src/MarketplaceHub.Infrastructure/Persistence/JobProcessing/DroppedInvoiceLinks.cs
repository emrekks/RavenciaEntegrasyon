using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The invoice links one order ingestion run found gone from the marketplace, and what becomes of their invoices. Its own class since 16 Dec
// 2026: OrderIngestionService is at its size limit. The queueing and the invoice's delivery status came from there unchanged.
internal sealed class DroppedInvoiceLinks(AppDbContext db, TimeProvider timeProvider, IInvoicingBillingService? invoiceBilling)
{
    private readonly List<(Invoice Invoice, ShipmentPackage Package)> links = [];

    internal void Add(Invoice invoice, ShipmentPackage package) => links.Add((invoice, package));

    // An order read is saved first and its dropped links are settled after it: queueing a delivery saves and wakes the worker at once, so
    // one queued in the middle of the read ran beside an order without the return the same read brings, sent its link, and failed the
    // read's own save (DbUpdateConcurrencyException). A read that ends between the two saves has only marked the delivery REVOKED. What goes
    // on from there is the next read of the order: the retry of the job that did not finish, a later order read, the invoice check (which
    // reads packages without an invoice again and again). The invoice scan takes it up only for an invoice that waits for its delivery,
    // its adjustment or after a refused cancellation; a completed one it leaves.
    internal async Task SaveOrderReadAsync(CancellationToken cancellationToken)
    {
        await db.SaveChangesAsync(cancellationToken);
        if (links.Count == 0) return;
        await SettleAsync(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    // Each invoice, judged on the stored order: its link is sent again, once, when it is due. An invoice that waits for its adjustment is left
    // to the invoice scan, which takes it back with its notes and sends the link (LiftAdjustmentsAsync).
    internal async Task SettleAsync(CancellationToken cancellationToken)
    {
        var dropped = links.Distinct().GroupBy(link => link.Invoice, link => link.Package).ToList();
        links.Clear();
        foreach (var packages in dropped)
        {
            var invoice = packages.Key;
            if (invoice.Status == InvoiceStatus.AdjustmentRequired || await InvoiceAdjustmentTracking.DroppedLinkAsync(db, invoice, cancellationToken) != DroppedLink.Due) continue; // the invoice keeps saying what it waits for
            // The link is on its way: the job waiting for it settles the invoice, which is not called undelivered meanwhile.
            if (invoice.Status == InvoiceStatus.MarketplacePending && await InvoiceDeliveryJobHygiene.OpenJobAsync(db, invoice.TenantId, invoice.Id, cancellationToken) is not null) continue;
            await UpdateOrderInvoiceDeliveryStatusAsync(invoice, timeProvider.GetUtcNow(), cancellationToken, InvoiceDeliveryRecoveryPolicy.MarketplaceInvoiceNotPresentErrorCode);
            foreach (var package in packages) await QueueAutomaticInvoiceRedelivery(invoice, package, cancellationToken);
        }
    }

    private async Task QueueAutomaticInvoiceRedelivery(Invoice invoice, ShipmentPackage package, CancellationToken cancellationToken)
    {
        if (invoiceBilling is null) return;
        // An invoice in review is the owner's, and a delivery job of this package that waits, runs or stopped for review
        // already stands for it: no second job next to it under another time bucket (live 13 Oct 2026).
        if (invoice.Status == InvoiceStatus.ManualReview
            || await InvoiceDeliveryJobHygiene.AutomaticDeliveryHeldAsync(db, invoice.TenantId, invoice.Id, package.Id, reviewHolds: true, cancellationToken)) return;
        var state = db.ChangeTracker.Entries<MarketplaceDeliveryState>()
            .Where(entry => entry.Entity.TenantId == invoice.TenantId
                && entry.Entity.InvoiceId == invoice.Id
                && entry.Entity.PackageId == package.Id)
            .Select(entry => entry.Entity)
            .SingleOrDefault();
        var stateVersion = state?.Version ?? await db.MarketplaceDeliveryStates.AsNoTracking()
            .Where(item => item.TenantId == invoice.TenantId && item.InvoiceId == invoice.Id && item.PackageId == package.Id)
            .Select(item => (long?)item.Version)
            .SingleOrDefaultAsync(cancellationToken);
        if (stateVersion is null) return;

        var retryBucket = timeProvider.GetUtcNow().ToUnixTimeSeconds() / 900;
        var idempotencyKey = $"invoice-reconcile-redelivery:{invoice.Id:N}:{package.Id:N}:{stateVersion.Value}:{retryBucket}";
        await invoiceBilling.EnqueueDeliveryAsync(invoice.TenantId, invoice.Id, idempotencyKey,
            $"invoice-reconcile:{invoice.Id:N}:{package.Id:N}", cancellationToken);
    }

    internal async Task UpdateOrderInvoiceDeliveryStatusAsync(
        Invoice invoice,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken,
        string? incompleteErrorCode = null)
    {
        // The packages the delivery itself sends to: one a split or a resend replaced, or Shopify's fulfilled remainder, never gets a link.
        var targetPackageIds = await InvoiceDeliveryRecoveryRules.DeliveryTargetPackages(db, invoice.TenantId, invoice).Select(x => x.Id).ToArrayAsync(cancellationToken);
        var states = await db.MarketplaceDeliveryStates
            .Where(x => x.TenantId == invoice.TenantId && x.InvoiceId == invoice.Id
                && x.PackageId != null)
            .ToListAsync(cancellationToken);
        var trackedStates = db.ChangeTracker.Entries<MarketplaceDeliveryState>()
            .Where(entry => (entry.State is EntityState.Added or EntityState.Modified)
                && entry.Entity.TenantId == invoice.TenantId && entry.Entity.InvoiceId == invoice.Id
                && entry.Entity.PackageId.HasValue)
            .Select(entry => entry.Entity);
        var knownStates = states.Concat(trackedStates).DistinctBy(x => x.Id).ToList();
        // A completed invoice misses none (MissesTargetAsync): a package a later split or resend added has no row and does not reopen it.
        // It is judged by its packages that have one, or by the replaced ones it was delivered to when no current package has.
        if (invoice.Status == InvoiceStatus.Completed && knownStates.Count > 0)
        {
            var deliveredTo = knownStates.Select(state => state.PackageId!.Value).Distinct().ToArray();
            var current = targetPackageIds.Intersect(deliveredTo).ToArray();
            targetPackageIds = current.Length > 0 ? current : deliveredTo;
        }
        var confirmedPackageIds = knownStates
            .Where(x => string.Equals(x.Status, "CONFIRMED", StringComparison.Ordinal) && x.PackageId.HasValue)
            .Select(x => x.PackageId!.Value)
            .ToHashSet();
        var allConfirmed = MarketplaceInvoiceDeliveryEvidencePolicy.AllTargetsConfirmed(targetPackageIds, confirmedPackageIds);
        OrderIngestionService.SetInvoiceDeliveryState(invoice,
            allConfirmed ? InvoiceStatus.Completed
                : incompleteErrorCode is not null ? InvoiceStatus.MarketplaceFailed
                : InvoiceStatus.MarketplacePending,
            allConfirmed ? null : incompleteErrorCode,
            observedAt);
    }
}
