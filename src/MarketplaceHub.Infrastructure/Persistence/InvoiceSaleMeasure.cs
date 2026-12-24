using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

/// <summary>
/// What the stored order says of an issued sale invoice, read in this one place for the invoice scan, the order read and the delivery job.
/// Cancelled: the order was cancelled as a whole. Scope, Titles, CancelledUnits: what is known to have left the invoice since it was issued.
/// Clear false: the rest is not known (16 Dec 2026, unknown stays unknown): the order's own state is in review, or a return of it cannot be
/// read. Then nothing is concluded from what is missing: no invoice goes back to its delivery, no note closes or changes, no dropped link is
/// sent. What is known to have ended has ended all the same; another return only adds to it.
/// </summary>
internal sealed record InvoiceSaleMeasure(bool Cancelled, InvoiceReturnScope Scope, IReadOnlyList<string> Titles, decimal CancelledUnits, bool Clear)
{
    public bool Ended => Cancelled || Scope == InvoiceReturnScope.Full;

    public static async Task<InvoiceSaleMeasure> ReadAsync(AppDbContext db, Invoice invoice, CancellationToken cancellationToken)
    {
        var orderStatus = await db.Orders.AsNoTracking().Where(order => order.TenantId == invoice.TenantId && order.Id == invoice.OrderId)
            .Select(order => order.DerivedStatus).SingleOrDefaultAsync(cancellationToken);
        if (orderStatus is "CANCELLED" or "CANCELED") return new(true, InvoiceReturnScope.None, [], 0, true);
        var (scope, titles, cancelledUnits) = await ReturnScopeAsync(db, invoice, cancellationToken);
        return new(false, scope, titles, cancelledUnits, orderStatus != "MANUAL_REVIEW" && !await AnyReturnUnreadableAsync(db, invoice, cancellationToken));
    }

    // A return the panel cannot read: its claim or a line of it is in a status word the panel does not know (AcceptedReturnPolicy.LineUnreadable),
    // or it was accepted with a line that is not stored, since the marketplace did not say its quantity or it matched no order line (the issues
    // ReturnIngestionService opens for it). A claim settled as an exchange takes nothing back, whatever its words.
    private static async Task<bool> AnyReturnUnreadableAsync(AppDbContext db, Invoice invoice, CancellationToken cancellationToken)
    {
        var claims = await db.ReturnClaims.AsNoTracking()
            .Where(claim => claim.TenantId == invoice.TenantId && claim.OrderId == invoice.OrderId && claim.Status != ReturnClaimStatus.Cancelled
                && claim.ResolvedWith != ReturnCustomerRequestPolicy.Change)
            .Select(claim => new { claim.Id, claim.ConnectionId, claim.ExternalClaimId, claim.Status, claim.RawStatus }).ToListAsync(cancellationToken);
        if (claims.Count == 0) return false;
        var claimIds = claims.Select(claim => claim.Id).ToArray();
        var lines = (await db.ReturnLines.AsNoTracking().Where(line => line.TenantId == invoice.TenantId && claimIds.Contains(line.ClaimId))
                .Select(line => new { line.ClaimId, line.ExternalLineId, line.RawStatus }).ToListAsync(cancellationToken))
            .ToLookup(line => line.ClaimId);
        if (claims.Any(claim => claim.Status == ReturnClaimStatus.Unknown || lines[claim.Id].Any(line => AcceptedReturnPolicy.LineUnreadable(claim.Status, claim.RawStatus, line.RawStatus)))) return true;
        var accepted = claims.Where(claim => claim.Status is ReturnClaimStatus.Approved or ReturnClaimStatus.Completed).ToList();
        if (accepted.Count == 0) return false;
        if (accepted.Any(claim => !lines[claim.Id].Any())) return true;
        static string[] Keys(Guid connectionId, string claimId, string lineId) =>
            [ReturnIngestionService.ReturnLineUnlinkedIssueKey(connectionId, claimId, lineId), ReturnIngestionService.ReturnLineQuantityIssueKey(connectionId, claimId, lineId)];
        var prefixes = accepted.SelectMany(claim => Keys(claim.ConnectionId, claim.ExternalClaimId, "")).ToArray();
        // The notice of a line that is stored (its quantity read earlier or since) is not a missing line.
        var stored = accepted.SelectMany(claim => lines[claim.Id].SelectMany(line => Keys(claim.ConnectionId, claim.ExternalClaimId, line.ExternalLineId))).ToArray();
        // A notice closed only for its age (STALE) says nothing was learned of the line: it still counts, and retention keeps its row.
        return await db.OperationalIssues.AsNoTracking().AnyAsync(issue => issue.TenantId == invoice.TenantId
            && (issue.Status != IssueStatus.Resolved || issue.ResolutionKind == OperationalIssueKinds.ResolvedStale)
            && prefixes.Any(prefix => issue.DedupeKey.StartsWith(prefix)) && !stored.Contains(issue.DedupeKey), cancellationToken);
    }

    // How much of the invoice the order no longer sells, the affected products' names and the units cancelled after
    // issuing. Returned units are read as for an invoice not issued yet (InvoiceSaleReturns.ReturnedUnitsAsync: the
    // order and package lines' returned quantities, a returned package or order, and approved claims; an open claim does
    // not count), and a line the marketplace cancelled in part after issuing counts its cancelled units (scan D-1). Both
    // count only as far as the invoice holds them (InvoiceReturnAdjustmentPolicy.RemovedUnits).
    private static async Task<(InvoiceReturnScope Scope, IReadOnlyList<string> Titles, decimal CancelledUnits)> ReturnScopeAsync(AppDbContext db, Invoice invoice, CancellationToken cancellationToken)
    {
        var (tenantId, invoiceId, orderId) = (invoice.TenantId, invoice.Id, invoice.OrderId);
        var returned = await InvoiceSaleReturns.ReturnedUnitsAsync(db, tenantId, orderId, cancellationToken);
        var invoiceLines = await db.InvoiceLines.AsNoTracking()
            .Where(line => line.TenantId == tenantId && line.InvoiceId == invoiceId)
            .Select(line => new { line.OrderLineId, line.Quantity, line.DescriptionSnapshot })
            .ToListAsync(cancellationToken);
        var invoiced = invoiceLines.Where(line => line.OrderLineId != null)
            .GroupBy(line => line.OrderLineId!.Value)
            .ToDictionary(group => group.Key, group => group.Sum(line => line.Quantity));
        if (invoiced.Count == 0) return (InvoiceReturnScope.None, [], 0);
        var lineIds = invoiced.Keys.ToArray();
        var orderLines = await db.OrderLines.AsNoTracking()
            .Where(line => line.TenantId == tenantId && line.OrderId == orderId && lineIds.Contains(line.Id))
            .Select(line => new { line.Id, line.OrderedQuantity, line.CancelledQuantity })
            .ToDictionaryAsync(line => line.Id, cancellationToken);
        var removed = new Dictionary<Guid, decimal>();
        decimal cancelledUnits = 0;
        foreach (var (lineId, quantity) in invoiced)
        {
            if (!orderLines.TryGetValue(lineId, out var orderLine)) continue;
            cancelledUnits += InvoiceReturnAdjustmentPolicy.CancelledAfterIssue(quantity, orderLine.OrderedQuantity, orderLine.CancelledQuantity);
            var units = InvoiceReturnAdjustmentPolicy.RemovedUnits(quantity, orderLine.OrderedQuantity, orderLine.CancelledQuantity, returned.GetValueOrDefault(lineId), ofOnePackage: invoice.PackageId is not null);
            if (units > 0) removed[lineId] = units;
        }
        if (removed.Count == 0) return (InvoiceReturnScope.None, [], 0);
        var scope = InvoiceReturnAdjustmentPolicy.Classify(invoiced, removed, invoiceLines.Any(line => line.OrderLineId == null));
        var titles = invoiceLines.Where(line => line.OrderLineId is { } id && removed.ContainsKey(id))
            .Select(line => line.DescriptionSnapshot).Distinct(StringComparer.Ordinal).ToList();
        return (scope, titles, cancelledUnits);
    }
}
