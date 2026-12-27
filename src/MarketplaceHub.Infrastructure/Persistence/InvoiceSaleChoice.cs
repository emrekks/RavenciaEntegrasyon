using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

/// <summary>What a sale invoice is worked out from: the lines it can hold, the returned units it leaves out of them, and the totals.</summary>
internal sealed record InvoiceSaleBasis(IReadOnlyList<OrderLine> ActiveLines, IReadOnlyDictionary<Guid, decimal> Returned, InvoiceOrderTotals Totals)
{
    public List<OrderLine> KeptLines => [.. ActiveLines.Zip(InvoiceSaleReturns.Units(ActiveLines, Returned)).Where(pair => pair.Second.KeptQuantity > 0).Select(pair => pair.First)];
}

/// <summary>
/// Which returned and cancelled units a sale invoice not issued yet leaves out (owner, 6 Nov and 1 Dec 2026) and which of them the
/// owner chose to include (owner, 27 Dec 2026), with the totals either gives. One rule for the preview, the draft and the last check
/// before issuing. Without a choice it is what those rules gave before the question existed. Refusal: the amount of this choice
/// cannot be known exactly; Basis is then another choice that can be, null when there is none.
/// </summary>
internal sealed record InvoiceSaleChoice(InvoiceSaleBasis? Basis, IReadOnlyList<InvoiceRemovedUnits> Asked, InvoiceIssueRefusal? Refusal, bool AllCanBeIncluded)
{
    /// <summary>The unchanged amounts of an order the owner invoices whole ("Yine de Kes"): nothing is asked about it.</summary>
    public static InvoiceSaleChoice Whole(IReadOnlyList<OrderLine> lines, InvoiceOrderTotals totals) => new(new(lines, new Dictionary<Guid, decimal>(), totals), [], null, false);

    /// <summary>The lines with no unit still sold: on the invoice only when the owner includes them.</summary>
    public IReadOnlySet<Guid> LinesOnlyAsked => Asked.Where(units => units.OrderedQuantity - units.CancelledQuantity - units.ReturnedQuantity <= 0).Select(units => units.OrderLineId).ToHashSet();

    /// <param name="sourceLines">Every line of the order, cancelled ones too.</param>
    /// <param name="activeLines">Its lines with a unit still ordered (InvoiceLineResolver.TryResolveWholeOrderInvoiceLines).</param>
    /// <param name="totals">InvoiceAmounts.ResolveOrderTotals of its live packages.</param>
    /// <param name="ask">False for an order returned in full that the owner invoices anyway: that has its own warning.</param>
    public static async Task<InvoiceSaleChoice> ResolveAsync(AppDbContext db, Order order, IReadOnlyList<OrderLine> sourceLines, IReadOnlyList<OrderLine> activeLines, IReadOnlyDictionary<Guid, decimal> returned,
        InvoiceOrderTotals totals, IReadOnlyCollection<InvoiceRemovedUnitChoice>? choices, bool ask, CancellationToken cancellationToken)
    {
        var withoutCancelled = InvoiceSaleReturns.WithoutCancelled(sourceLines, totals);
        var leftOut = InvoiceSaleReturns.CancelledAmbiguous(sourceLines, totals) || InvoiceSaleReturnPolicy.IsAmbiguous(InvoiceSaleReturns.Units(activeLines, returned), withoutCancelled)
            ? null : new InvoiceSaleBasis(activeLines, returned, withoutCancelled);
        var lines = sourceLines.Select(line => new InvoiceRemovalLine(line.Id, line.UnitPrice, line.OrderedQuantity, line.CancelledQuantity, returned.GetValueOrDefault(line.Id))).ToList();
        var parts = ask ? InvoiceRemovedUnitsPolicy.Parts(lines) : [];
        if (parts.Count == 0) return new(leftOut, [], leftOut is null ? InvoiceIssuePolicy.DiscountNotAllocatable : null, false);

        var byId = sourceLines.ToDictionary(line => line.Id);
        var platform = await db.PlatformConnections.AsNoTracking().Where(connection => connection.TenantId == order.TenantId && connection.Id == order.ConnectionId)
            .Select(connection => connection.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        lines = [.. lines.Select(line =>
        {
            var (basis, paid) = OrderLineDiscountEvidence.Read(platform, byId[line.OrderLineId].SourceSnapshotJson, line.UnitPrice);
            return line with { Basis = basis, PaidAtItsPrice = paid };
        })];
        var policy = new InvoiceRemovedUnitsPolicy(lines, totals, new(order.GrossAmount, order.DiscountAmount, order.NetAmount), await CancelledPackageDiscountAsync(db, order, cancellationToken),
            OrderLineDiscountEvidence.Reading(platform));
        var removal = lines.ToDictionary(line => line.OrderLineId);
        var reason = policy.DiscountKnown ? InvoiceRemovedUnitChoicePolicy.DiscountReason
            : policy.TotalsExplained ? InvoiceRemovedUnitChoicePolicy.UnknownDiscountReason : InvoiceRemovedUnitChoicePolicy.TotalsReason;
        var asked = parts.Select(part =>
        {
            var line = byId[part.OrderLineId];
            var units = new InvoiceRemovedUnits(line.Id, part.Kind == InvoiceRemovalKind.Returned ? InvoiceRemovedUnitChoicePolicy.Returned : InvoiceRemovedUnitChoicePolicy.Cancelled,
                line.TitleSnapshot, line.Sku, line.OrderedQuantity, line.CancelledQuantity, removal[line.Id].ReturnedUnits);
            return policy.ExactWith(part, []) is null ? units with { Reason = reason }
                : units with { CanInclude = true, Included = (choices ?? []).Any(choice => InvoiceRemovedUnitChoicePolicy.Stands(choice, units)) };
        }).ToList();
        var allExact = policy.Totals(parts) is not null;
        var chosen = parts.Zip(asked).Where(pair => pair.Second.Included).Select(pair => pair.First).ToArray();
        if (chosen.Length == 0)
        {
            if (leftOut is not null) return new(leftOut, asked, null, allExact);
            var other = parts.Select(part => policy.ExactWith(part, [])).FirstOrDefault(choice => choice is not null);
            return new(other is null ? null : Basis(other, policy.Totals(other)!), asked, InvoiceIssuePolicy.DiscountNotAllocatable, allExact);
        }
        if (policy.Totals(chosen) is { } exact) return new(Basis(chosen, exact), asked, null, allExact);
        var instead = policy.ExactWith(chosen[0], chosen)!;
        return new(leftOut ?? Basis(instead, policy.Totals(instead)!), asked, InvoiceIssuePolicy.DiscountNotAllocatable, allExact);

        InvoiceSaleBasis Basis(IReadOnlyCollection<InvoiceRemovedPart> included, InvoiceOrderTotals amount) => new(
            [.. sourceLines.Select(line => included.Contains(new(line.Id, InvoiceRemovalKind.Cancelled)) ? InvoiceSaleReturns.WithNothingCancelled(line) : line).Where(line => line.OrderedQuantity > line.CancelledQuantity)],
            returned.Where(units => !included.Contains(new(units.Key, InvoiceRemovalKind.Returned))).ToDictionary(units => units.Key, units => units.Value),
            amount);
    }

    /// <summary>The units the owner included in this invoice are still the order's returned and cancelled ones; true when he included none.</summary>
    public static async Task<bool> KeptChoicesStandAsync(AppDbContext db, Invoice invoice, CancellationToken cancellationToken)
    {
        if (invoice.RemovedUnitChoicesJson is null) return true;
        if (InvoiceRemovedUnitChoicePolicy.Read(invoice.RemovedUnitChoicesJson) is not { Count: > 0 } choices) return false;
        var returned = await InvoiceSaleReturns.ReturnedUnitsAsync(db, invoice.TenantId, invoice.OrderId, cancellationToken);
        var lines = await db.OrderLines.AsNoTracking().Where(line => line.TenantId == invoice.TenantId && line.OrderId == invoice.OrderId)
            .Select(line => new { line.Id, line.OrderedQuantity, line.CancelledQuantity }).ToDictionaryAsync(line => line.Id, cancellationToken);
        return choices.All(choice => choice is not null && lines.TryGetValue(choice.OrderLineId, out var line) && (choice.OrderedQuantity, choice.CancelledQuantity, choice.ReturnedQuantity)
            == (line.OrderedQuantity, line.CancelledQuantity, new InvoiceRemovalLine(line.Id, 0m, line.OrderedQuantity, line.CancelledQuantity, returned.GetValueOrDefault(line.Id)).ReturnedUnits));
    }

    // A cancelled package that carried a discount: the units cancelled with it were not sold at their lines' prices.
    private static async Task<bool> CancelledPackageDiscountAsync(AppDbContext db, Order order, CancellationToken cancellationToken) =>
        (await MarketplaceSalesService.CurrentShipmentPackages(db)
            .Where(package => package.TenantId == order.TenantId && package.OrderId == order.Id && package.Status == ShipmentPackageStatus.Cancelled)
            .Select(package => new { package.GrossAmount, package.DiscountAmount, package.NetAmount }).ToListAsync(cancellationToken))
        .Any(package => package.DiscountAmount > 0 || package.GrossAmount > 0 && package.NetAmount > 0 && package.GrossAmount - package.NetAmount > 0.01m);
}
