using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

/// <summary>
/// The last check right before an approved sale invoice is sent to the provider (owner's rule of 5 Nov 2026): the
/// draft gates are applied again to the order as it is now. The order or a line cancelled, units returned since the
/// approval (every unit, or some: the invoice then covers fewer units, owner's rule of 6 Nov 2026), a package
/// undelivered or waiting for payment, the line VAT unknown or conflicting without the owner's pick, a product line that could not be read, or the amounts the order gives now differing from the
/// approved draft (its lines, quantities, prices, VAT and totals), or another receiver than the approved one, all stop the issue: the invoice goes back to wait
/// for the owner's approval with the reason, and is never issued with an amount recomputed on its own.
/// </summary>
internal static class InvoicePreIssueCheck
{
    // Every unit of the order still ordered came back (InvoiceSaleReturnPolicy): no sale invoice is approved or issued.
    public static async Task<bool> IsFullyReturnedAsync(AppDbContext db, Guid tenantId, Guid orderId, CancellationToken cancellationToken)
    {
        var returned = await InvoiceSaleReturns.ReturnedUnitsAsync(db, tenantId, orderId, cancellationToken);
        if (returned.Count == 0) return false;
        var lines = await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.OrderId == orderId).ToListAsync(cancellationToken);
        return InvoiceSaleReturnPolicy.Classify(InvoiceSaleReturns.Units(lines, returned)) == InvoiceSaleReturnScope.Full;
    }

    public static async Task<InvoiceIssueRefusal?> CheckAsync(AppDbContext db, Invoice invoice, CancellationToken cancellationToken)
    {
        if (invoice.SequencePurpose != "SALE" || invoice.OriginalInvoiceId is not null) return null;
        var tenantId = invoice.TenantId;
        var order = await db.Orders.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == invoice.OrderId, cancellationToken);
        if (order is null) return Changed("Sipariş kaydı okunamadı.");
        var orderLines = await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.OrderId == order.Id).OrderBy(x => x.Id).ToListAsync(cancellationToken);
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == order.ConnectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        // Owner, 1 Dec 2026 evening (InvoiceNoInvoiceDuePolicy): an order whose every line was cancelled is issued only with the
        // owner's "Yine de Kes" recorded on the invoice, and then exactly as the whole sale it was drafted for. No automatic path
        // ever records it.
        var currentPackages = await MarketplaceSalesService.CurrentShipmentPackages(db)
            .Where(x => x.TenantId == tenantId && x.OrderId == order.Id)
            .OrderBy(x => x.Id).ToListAsync(cancellationToken);
        var orderCancelled = !DashboardMetricPolicy.IsInvoiceEligibleOrder(order.DerivedStatus)
            || currentPackages.All(x => x.Status == ShipmentPackageStatus.Cancelled)
            || orderLines.Count > 0 && orderLines.All(x => x.OrderedQuantity - x.CancelledQuantity <= 0);
        if (orderCancelled)
        {
            // Every package cancelled (owner, 23 Dec 2026): no invoice, whatever was acknowledged before.
            if (await InvoiceNoInvoiceDueReader.EveryPackageCancelledAsync(db, tenantId, order.Id, cancellationToken)) return InvoiceIssuePolicy.OrderCancelledForGood;
            if (invoice.NoInvoiceDueAcknowledgedAt is null || invoice.PackageId is not null) return InvoiceIssuePolicy.OrderFullyCancelled;
            if (currentPackages.Any(x => x.UnreadableLineCount > 0)) return InvoiceIssuePolicy.OrderLineUnreadableFor(platformCode);
            return await CompareAsync(db, invoice, order, platformCode, InvoiceSaleReturns.WholeSaleLines(orderLines), new Dictionary<Guid, decimal>(),
                InvoiceAmounts.ResolveOrderTotals(order.NetAmount, order.GrossAmount, order.DiscountAmount,
                    currentPackages.Select(x => new InvoicePackageTotalSource(x.NetAmount, x.GrossAmount, x.DiscountAmount)).ToArray()), cancellationToken);
        }
        if (DashboardMetricPolicy.IsSaleInvoiceBlockedOrder(order.DerivedStatus))
            return Changed($"Sipariş artık {OrderStatusText(order.DerivedStatus)}.");
        var packages = currentPackages.Where(x => x.Status != ShipmentPackageStatus.Cancelled).ToList();
        if (packages.FirstOrDefault(x => DashboardMetricPolicy.IsSaleInvoiceBlockedPackage(x.Status)) is { } blocked)
            return Changed($"{blocked.ExternalPackageId} paketi artık {PackageStatusText(blocked.Status)}.");
        // A package holding a product line that could not be read is incomplete: nothing is issued until a read fills it in.
        if (packages.Any(x => x.UnreadableLineCount > 0)) return InvoiceIssuePolicy.OrderLineUnreadableFor(platformCode);
        // A legacy invoice bound to one package was drafted from that package; only the status gates apply to it, a
        // returned package among them as before 6 Nov 2026.
        if (invoice.PackageId is not null)
            return packages.FirstOrDefault(x => x.Status == ShipmentPackageStatus.Returned) is { } returnedPackage
                ? Changed($"{returnedPackage.ExternalPackageId} paketi artık {PackageStatusText(returnedPackage.Status)}.")
                : null;

        var packageIds = packages.Select(x => x.Id).ToArray();
        var allocations = await db.PackageLineAllocations.AsNoTracking().Where(x => x.TenantId == tenantId && packageIds.Contains(x.PackageId)).ToListAsync(cancellationToken);
        if (!InvoiceLineResolver.TryResolveWholeOrderInvoiceLines(orderLines, allocations, packageIds, out var activeLines, out var allocationError))
            return Changed(allocationError ?? "Sipariş satırları paketlerle eşleşmiyor.");
        // Returns that came after the approval change the lines and the amount: the issue stops and asks the owner
        // again (owner's rule of 5 Nov 2026), the remainder is never issued on its own.
        var returned = await InvoiceSaleReturns.ReturnedUnitsAsync(db, tenantId, order.Id, cancellationToken);
        if (InvoiceSaleReturnPolicy.Classify(InvoiceSaleReturns.Units(activeLines, returned)) == InvoiceSaleReturnScope.Full)
        {
            // Every unit came back: issued only with the owner's "Yine de Kes" recorded on the invoice (owner, 1 Dec 2026), and
            // then for the whole sale it was drafted for. No automatic path ever records it.
            if (invoice.NoInvoiceDueAcknowledgedAt is null) return InvoiceIssuePolicy.OrderFullyReturned;
            returned = new Dictionary<Guid, decimal>();
        }
        // Returned and cancelled units are left out of the amount, but for those the owner included in this invoice, as the draft did
        // (InvoiceSaleChoice); never with a guessed share of a discount (review 1 Dec 2026).
        var resolved = InvoiceAmounts.ResolveOrderTotals(order.NetAmount, order.GrossAmount, order.DiscountAmount,
            packages.Select(x => new InvoicePackageTotalSource(x.NetAmount, x.GrossAmount, x.DiscountAmount)).ToArray());
        if (!await InvoiceSaleChoice.KeptChoicesStandAsync(db, invoice, cancellationToken)) return Changed(InvoiceRemovedUnitChoicePolicy.ChangedDetail);
        var included = InvoiceRemovedUnitChoicePolicy.Read(invoice.RemovedUnitChoicesJson);
        var choice = await InvoiceSaleChoice.ResolveAsync(db, order, orderLines, activeLines, returned, resolved, included, ask: included is { Count: > 0 }, cancellationToken);
        if (choice.Refusal is { } unclear) return unclear;
        // Included units whose amount can no longer be known at all are not left out on their own.
        if (!InvoiceRemovedUnitChoicePolicy.Takes(included, choice.Asked)) return InvoiceIssuePolicy.DiscountNotAllocatable;
        return await CompareAsync(db, invoice, order, platformCode, choice.Basis!.ActiveLines, choice.Basis.Returned, choice.Basis.Totals, cancellationToken);
    }

    /// <summary>
    /// The receiver the draft froze against the order as it is now, both read as the E-Faturam request writes them: a buyer
    /// corrected since the approval stops the issue, whichever path sends it (the first run, an automatic retry, a retry by hand).
    /// </summary>
    public static async Task<InvoiceIssueRefusal?> CheckReceiverAsync(AppDbContext db, Invoice invoice, string approvedCustomerJson, string approvedAddressJson, CancellationToken cancellationToken)
    {
        var now = await db.Orders.AsNoTracking().Where(x => x.TenantId == invoice.TenantId && x.Id == invoice.OrderId)
            .Select(x => new { x.CustomerSnapshotJson, x.InvoiceAddressSnapshotJson }).SingleOrDefaultAsync(cancellationToken);
        if (now is null) return Changed("Sipariş kaydı okunamadı.");
        if (DescribeReceiver(invoice.InvoiceType, approvedCustomerJson, approvedAddressJson, now.CustomerSnapshotJson, now.InvoiceAddressSnapshotJson) is not { } difference) return null;
        return await DifferenceAsync(db, invoice, difference, cancellationToken);
    }

    // A new approval drafts a never sent invoice again with what the order says now; one that may be at the provider it refuses
    // until the owner says "Sağlayıcıda Fatura Yok" (InvoiceWorkspaceConfirmedIssue, the same rule), so the text says that first.
    private static async Task<InvoiceIssueRefusal> DifferenceAsync(AppDbContext db, Invoice invoice, string difference, CancellationToken cancellationToken) =>
        await InvoiceBillingRules.MayBeAtProviderAsync(db, invoice, cancellationToken) ? Uncertain(difference) : Changed(difference);

    // What differs between the approved receiver and the order's now, by field name only (the text is kept in the job's log, so it
    // never holds the buyer's data); null when the invoice would carry the same receiver.
    internal static string? DescribeReceiver(string invoiceType, string approvedCustomerJson, string approvedAddressJson, string customerJson, string addressJson)
    {
        if (approvedCustomerJson == customerJson && approvedAddressJson == addressJson) return null;
        var approved = TrendyolEFaturamRecipientReader.ReadRecipient(approvedCustomerJson, approvedAddressJson, invoiceType);
        var current = TrendyolEFaturamRecipientReader.ReadRecipient(customerJson, addressJson, invoiceType);
        if (approved == current) return null;
        if (approved is null || current is null) return "Fatura alıcısının bilgileri onaylanandan farklı.";
        var (was, now) = (approved.Recipient, current.Recipient);
        var changed = new List<string>();
        if (approved.IsCorporate != current.IsCorporate) changed.Add("türü (bireysel ya da kurumsal)");
        if (was.Name != now.Name || was.Surname != now.Surname) changed.Add("adı");
        if (was.TaxId != now.TaxId) changed.Add("vergi ya da T.C. kimlik numarası");
        if (was.TaxOffice != now.TaxOffice) changed.Add("vergi dairesi");
        if ((was.Address, was.District, was.City, was.PostalCode, was.CountryCode) != (now.Address, now.District, now.City, now.PostalCode, now.CountryCode)) changed.Add("adresi");
        if (was.Email != now.Email) changed.Add("e-posta adresi");
        if (was.Phone != now.Phone) changed.Add("telefonu");
        return changed.Count == 0 ? "Fatura alıcısının bilgileri onaylanandan farklı." : $"Fatura alıcısının {string.Join(", ", changed)} onaylanandan farklı.";
    }

    // The amounts the order gives now for these lines, against the approved draft: null when they are the same.
    private static async Task<InvoiceIssueRefusal?> CompareAsync(AppDbContext db, Invoice invoice, Order order, string? platformCode, IReadOnlyList<OrderLine> activeLines,
        IReadOnlyDictionary<Guid, decimal> returned, InvoiceOrderTotals totals, CancellationToken cancellationToken)
    {
        var units = InvoiceSaleReturns.Units(activeLines, returned);
        var keptLines = activeLines.Zip(units).Where(pair => pair.Second.KeptQuantity > 0).Select(pair => pair.First).ToList();
        var rates = await InvoiceLineVatRates.ResolveAsync(db, invoice.TenantId, platformCode, order.ConnectionId, keptLines, cancellationToken,
            InvoiceVatRateConflictPolicy.Read(invoice.VatRateChoicesJson));
        if (rates.Refusal(platformCode) is { } rateRefusal) return rateRefusal;
        var plan = InvoiceSaleReturns.Plan(activeLines, returned, line => rates[line.Id]!.Value, totals);
        if (!InvoiceAmounts.TryCalculatePackage(plan.Lines, plan.Totals.GrossAmount, plan.Totals.DiscountAmount, plan.Totals.PayableAmount, out var calculated, out var calculationError))
            return Changed(calculationError ?? "Sipariş tutarı ürün satırlarıyla eşleşmiyor.");

        var invoiceLines = await db.InvoiceLines.AsNoTracking().Where(x => x.TenantId == invoice.TenantId && x.InvoiceId == invoice.Id).OrderBy(x => x.LineSequence).ToListAsync(cancellationToken);
        return Describe(invoice, invoiceLines, calculated!) is { } difference ? await DifferenceAsync(db, invoice, difference, cancellationToken) : null;
    }

    // A current, not cancelled package of the order holds a product line the marketplace listed but the panel could not
    // read (ShipmentPackage.UnreadableLineCount): the draft gates refuse the order with InvoiceIssuePolicy.OrderLineUnreadable.
    public static Task<bool> HasUnreadableLinesAsync(AppDbContext db, Guid tenantId, Guid orderId, CancellationToken cancellationToken) =>
        MarketplaceSalesService.CurrentShipmentPackages(db).AnyAsync(x => x.TenantId == tenantId && x.OrderId == orderId
            && x.Status != ShipmentPackageStatus.Cancelled && x.UnreadableLineCount > 0, cancellationToken);

    // What differs between the approved draft and the order as it is now, in words; null when they are the same.
    internal static string? Describe(Invoice invoice, IReadOnlyList<InvoiceLine> invoiceLines, InvoicePackageCalculation now)
    {
        if (invoice.PayableTotal != now.PayableTotal)
            return string.Create(System.Globalization.CultureInfo.GetCultureInfo("tr-TR"), $"Fatura tutarı onaylanan {invoice.PayableTotal:N2} yerine şimdi {now.PayableTotal:N2}.");
        if (invoice.TaxExclusiveTotal != now.TaxExclusiveTotal || invoice.TaxTotal != now.TaxTotal || invoice.DiscountTotal != now.DiscountTotal)
            return "Faturanın KDV, indirim veya KDV hariç tutarı onaylanandan farklı.";
        if (invoiceLines.Count != now.Lines.Count)
            return $"Faturalanacak ürün satırı sayısı onaylanan {invoiceLines.Count} yerine şimdi {now.Lines.Count} (iptal veya iade edilen ya da eklenen satır).";
        // Paired by order line, not by position (owner 15 Dec 2026: new drafts list their lines in the marketplace's order,
        // drafts stored before in id order): both sides sorted by OrderLineId, so a line missing, added or moved to another
        // order line still meets a line of another order line ("satırlar farklı"), and an amount swapped between two lines
        // meets its own line's amount. Stable sorts: lines of the same order line (never two on a draft) keep their order.
        // A stored line without an order line (none on a draft) comes last and is compared by its fields only, as before.
        var storedByKey = invoiceLines.OrderBy(line => line.OrderLineId is null ? 1 : 0).ThenBy(line => line.OrderLineId ?? Guid.Empty).ToList();
        var currentByKey = now.Lines.OrderBy(line => line.OrderLineId).ToList();
        foreach (var (stored, current) in storedByKey.Zip(currentByKey))
        {
            if (stored.OrderLineId is { } orderLineId && orderLineId != current.OrderLineId)
                return "Faturalanacak ürün satırları onaylananlardan farklı.";
            if (stored.Quantity != current.Quantity)
                return $"“{stored.DescriptionSnapshot}” adedi onaylanan {stored.Quantity:0.##} yerine şimdi {current.Quantity:0.##} (kısmi iptal veya iade).";
            if (stored.UnitPrice != current.UnitPrice || stored.DiscountAmount != current.DiscountAmount || stored.LineTotal != current.PayableAmount)
                return $"“{stored.DescriptionSnapshot}” fiyatı veya indirimi onaylanandan farklı.";
            if (stored.VatRate != current.VatRate || stored.VatAmount != current.VatAmount)
                return $"“{stored.DescriptionSnapshot}” KDV oranı veya tutarı onaylanandan farklı.";
        }
        return null;
    }

    internal static InvoiceIssueRefusal Changed(string detail) => new(InvoiceIssuePolicy.PreIssueChangedCode,
        $"Fatura kesilmeden hemen önceki son kontrolde sipariş onaydan sonra değişmiş: {detail} Fatura kesilmedi ve yeniden onayınızı bekliyor; güncel önizlemeyi açıp kontrol edin.");

    private static InvoiceIssueRefusal Uncertain(string detail) => new(InvoiceIssuePolicy.PreIssueReceiverUncertainCode, $"{detail} {InvoiceIssuePolicy.PreIssueUncertainWayOut}");

    private static string OrderStatusText(string? status) => status?.Trim().ToUpperInvariant() switch
    {
        "CANCELLED" or "CANCELED" => "iptal edildi",
        "RETURNED" => "iade edildi",
        "UNDELIVERED" => "teslim edilemedi",
        "PAYMENT_PENDING" => "ödeme bekliyor",
        _ => "faturalanamaz durumda"
    };

    private static string PackageStatusText(ShipmentPackageStatus status) => status switch
    {
        ShipmentPackageStatus.Returned => "iade edildi",
        ShipmentPackageStatus.Undelivered => "teslim edilemedi",
        ShipmentPackageStatus.PaymentPending => "ödeme bekliyor",
        ShipmentPackageStatus.Cancelled => "iptal edildi",
        _ => "faturalanamaz durumda"
    };
}
