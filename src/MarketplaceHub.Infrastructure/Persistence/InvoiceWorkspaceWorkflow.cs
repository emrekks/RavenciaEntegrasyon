using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
// What each stage of BuildWorkspacePreviewAsync hands to the next.
using PreviewAmounts = (
    MarketplaceHub.Infrastructure.Persistence.InvoiceResolvedVatRates LineVatRates,
    MarketplaceHub.Infrastructure.Persistence.InvoiceSalePlan Plan,
    decimal PackageTotal,
    MarketplaceHub.Domain.InvoicePackageCalculation Calculated,
    MarketplaceHub.Application.InvoiceWorkspacePreviewLine[] Lines,
    bool UnreadableLine,
    MarketplaceHub.Infrastructure.Persistence.InvoiceSaleChoice Choice);
using PreviewInvoices = (System.Collections.Generic.List<MarketplaceHub.Domain.Invoice> OrderInvoices, MarketplaceHub.Domain.Invoice? Existing);
using PreviewRecipient = (MarketplaceHub.Application.EInvoiceRecipientDecision Recipient, string TaxIdentity, string CustomerType, string CustomerName);
using PreviewReturns = (
    System.Collections.Generic.IReadOnlyDictionary<System.Guid, decimal> ReturnedUnits,
    bool NoInvoiceDueAcknowledged);
using PreviewSaleLines = (
    System.Collections.Generic.List<MarketplaceHub.Domain.OrderLine> SourceLines,
    System.Collections.Generic.List<MarketplaceHub.Domain.ShipmentPackage> ActivePackages,
    System.Collections.Generic.List<System.Guid> ActivePackageIds,
    System.Collections.Generic.List<MarketplaceHub.Domain.PackageLineAllocation> Allocations,
    System.Collections.Generic.IReadOnlyList<MarketplaceHub.Domain.OrderLine> ActiveLines);
using PreviewSubject = (
    MarketplaceHub.Domain.Order Order,
    MarketplaceHub.Domain.ShipmentPackage Package,
    bool WholeSale,
    MarketplaceHub.Domain.PlatformConnection Marketplace,
    MarketplaceHub.Domain.PlatformConnection Provider);

namespace MarketplaceHub.Infrastructure.Persistence;

// The owner-approved invoice issue of the Faturalar workspace: the preview of each selected package, built from the order as
// it is now, and "Onayla ve Faturayı Kes", which builds it again, compares it with the digest the owner saw and only then
// drafts, validates and queues the invoice (InvoiceDraftService drafts and validates it).
internal sealed class InvoiceWorkspaceWorkflow(AppDbContext db, TimeProvider timeProvider, IInvoiceProviderPort invoiceProvider,
    [FromKeyedServices(InvoicingBillingService.PartySnapshotProtectorPurpose)] IDataProtector partyProtector,
    InvoiceJobCommands jobCommands, InvoiceDraftService drafts, InvoiceWorkspaceReader workspaceReader)
{
    public async Task<ServiceResult<IReadOnlyList<InvoiceWorkspacePreviewItem>>> PreviewWorkspaceInvoicesAsync(
        Guid tenantId,
        InvoiceWorkspacePreviewRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Items is null || request.Items.Count is < 1 or > 200)
            return ServiceResult<IReadOnlyList<InvoiceWorkspacePreviewItem>>.Fail("INVOICE_PREVIEW_ITEMS_INVALID", "Önizleme için 1 ile 200 paket seçilmelidir.", 422);
        if (request.Items.Select(item => item.OrderId).Distinct().Count() != request.Items.Count)
            return ServiceResult<IReadOnlyList<InvoiceWorkspacePreviewItem>>.Fail("INVOICE_PREVIEW_DUPLICATE_ORDER", "Sipariş başına tek mali fatura oluşturulabilir; aynı sipariş önizlemede bir kez yer almalıdır.", 422);

        var items = new List<InvoiceWorkspacePreviewItem>(request.Items.Count);
        foreach (var target in request.Items)
        {
            var result = await BuildWorkspacePreviewAsync(tenantId, target, request.IncludeInternetSalesInfo, cancellationToken);
            // One package asked for: its refusal is the answer. Several: a package that cannot be previewed is a blocked row
            // with its reason, and the others stay previewable (scan 25 Nov 2026 C-6: one bad package failed the whole
            // preview with 422).
            // An order that needs no sale invoice (InvoiceNoInvoiceDuePolicy) is a blocked row even alone: the row carries
            // NoInvoiceDue, so the panel asks "Bu Sipariş İçin Fatura Gerekmiyor" before anything else.
            if (!result.Succeeded && request.Items.Count == 1 && NoInvoiceDueOf(result.Error!.Code) is null)
                return ServiceResult<IReadOnlyList<InvoiceWorkspacePreviewItem>>.Fail(result.Error!.Code, result.Error.Message, result.Error.Status, result.Error.FieldErrors);
            items.Add(result.Succeeded ? result.Value! : await BlockedWorkspacePreviewAsync(tenantId, target, result.Error!, cancellationToken));
        }
        return ServiceResult<IReadOnlyList<InvoiceWorkspacePreviewItem>>.Ok(items);
    }

    private static string? NoInvoiceDueOf(string? refusalCode) => refusalCode switch
    {
        InvoiceNoInvoiceDuePolicy.ReturnedCode => InvoiceNoInvoiceDuePolicy.Wire(NoInvoiceDueKind.Returned),
        InvoiceNoInvoiceDuePolicy.CancelledCode => InvoiceNoInvoiceDuePolicy.Wire(NoInvoiceDueKind.Cancelled),
        _ => null
    };

    // A preview row for a package that cannot be invoiced now: no lines, no totals, CanConfirm false and the refusal as its
    // reason, so the confirmation never sends it. Only the order's number and marketplace are read, for the row's heading.
    private async Task<InvoiceWorkspacePreviewItem> BlockedWorkspacePreviewAsync(Guid tenantId, InvoiceWorkspacePreviewTarget target, ServiceError error, CancellationToken cancellationToken)
    {
        var order = await db.Orders.AsNoTracking().Where(order => order.TenantId == tenantId && order.Id == target.OrderId)
            .Select(order => new
            {
                order.OrderNumber,
                order.Currency,
                Platform = db.PlatformConnections.Where(connection => connection.TenantId == tenantId && connection.Id == order.ConnectionId)
                    .Select(connection => new { connection.PlatformCode, connection.DisplayName }).FirstOrDefault()
            })
            .FirstOrDefaultAsync(cancellationToken);
        return new InvoiceWorkspacePreviewItem(target.OrderId, target.PackageId, target.ProviderConnectionId, order?.OrderNumber ?? "—",
            order?.Platform?.PlatformCode ?? "", order?.Platform?.DisplayName ?? "", "", "", "", "", "{}", "", string.IsNullOrWhiteSpace(order?.Currency) ? "TRY" : order.Currency,
            0m, 0m, 0m, 0m, [], false, error.Message, "", null, null, null, NoInvoiceDue: NoInvoiceDueOf(error.Code),
            NoInvoiceDueMayBeTemporary: error.Code == InvoiceNoInvoiceDuePolicy.CancelledCode && await InvoiceNoInvoiceDueReader.SplitChildPendingAsync(db, tenantId, target.OrderId, cancellationToken),
            NoInvoiceDueForGood: error.Code == InvoiceNoInvoiceDuePolicy.CancelledCode && await InvoiceNoInvoiceDueReader.EveryPackageCancelledAsync(db, tenantId, target.OrderId, cancellationToken));
    }

    public async Task<ServiceResult<InvoiceWorkspaceConfirmResult>> ConfirmWorkspaceInvoicesAsync(
        Guid tenantId,
        InvoiceWorkspacePreviewConfirmRequest request,
        string idempotencyKey,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (request.Items is null || request.Items.Count is < 1 or > 200)
            return ServiceResult<InvoiceWorkspaceConfirmResult>.Fail("INVOICE_CONFIRM_ITEMS_INVALID", "Onay için 1 ile 200 paket seçilmelidir.", 422);
        if (request.Items.Select(item => item.OrderId).Distinct().Count() != request.Items.Count)
            return ServiceResult<InvoiceWorkspaceConfirmResult>.Fail("INVOICE_CONFIRM_DUPLICATE_ORDER", "Sipariş başına tek mali fatura oluşturulabilir; aynı sipariş onay isteğinde bir kez yer almalıdır.", 422);

        // A confirmation of several packages is bulk work: its jobs yield to single user actions in the user lane.
        var bulk = request.Items.Count > 1;
        var results = new List<InvoiceWorkspaceConfirmItemResult>(request.Items.Count);
        foreach (var confirmation in request.Items)
            results.Add(await ConfirmOneAsync(tenantId, request, confirmation, idempotencyKey, correlationId, bulk, cancellationToken));
        return ServiceResult<InvoiceWorkspaceConfirmResult>.Ok(new(results));
    }

    // One package of the confirmation, in its own transaction under the order's invoice lock: its preview is built again
    // from the order as it is now and compared with the digest the owner saw; only then is it acted on
    // (InvoiceWorkspaceConfirmedIssue). A concurrent fiscal write of the item is its answer, not a failure of the request.
    private async Task<InvoiceWorkspaceConfirmItemResult> ConfirmOneAsync(Guid tenantId, InvoiceWorkspacePreviewConfirmRequest request, InvoiceWorkspacePreviewConfirmation confirmation,
        string idempotencyKey, string correlationId, bool bulk, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        // The order's lock and the fresh preview are inside too: a conflict there (an order read that saved the order meanwhile) is this
        // item's answer. Let out, it failed the whole request after earlier items were queued, and the panel told that none was issued.
        try
        {
            if (!await InvoiceOrderMutationLock.AcquireAsync(db, tenantId, confirmation.OrderId, cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new(confirmation.PackageId, null, null, "BLOCKED", "NONE", "Sipariş bulunamadı.");
            }
            var fresh = await BuildWorkspacePreviewAsync(tenantId,
                new(confirmation.OrderId, confirmation.PackageId, confirmation.ProviderConnectionId, confirmation.AcknowledgeNoInvoiceDue,
                    confirmation.VatRateChoices, confirmation.RemovedUnitChoices), request.IncludeInternetSalesInfo, cancellationToken);
            if (!fresh.Succeeded)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new(confirmation.PackageId, null, null, "BLOCKED", "NONE", fresh.Error!.Message);
            }
            var preview = fresh.Value!;
            if (!FixedDigestEquals(preview.PreviewDigest, confirmation.PreviewDigest))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new(confirmation.PackageId, preview.ExistingInvoiceId, null, "PREVIEW_STALE", "REFRESH_PREVIEW", "Sipariş veya fatura verileri önizlemeden sonra değişti. Güncel bilgileri yeniden açıp kontrol edin.");
            }
            if (!preview.CanConfirm)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new(confirmation.PackageId, preview.ExistingInvoiceId, null, "BLOCKED", "NONE", preview.BlockedReason ?? "Bu paket için fatura işlemi uygun değil.");
            }

            return await new InvoiceWorkspaceConfirmedIssue(db, timeProvider, partyProtector, jobCommands, drafts, invoiceProvider)
                .IssueAsync(tenantId, confirmation, preview, transaction, idempotencyKey, correlationId, bulk, cancellationToken);
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            // The failed item's entities are still tracked as Added/Modified; without this the next
            // item's SaveChanges would write them again (and fail, so every remaining item became CONFLICT).
            db.ChangeTracker.Clear();
            return new(confirmation.PackageId, null, null, "CONFLICT", "REFRESH_PREVIEW", "Bu paket için eşzamanlı bir fatura işlemi oluştu. Güncel durumu yenileyin; tekrar mali fatura oluşturulmadı.");
        }
        catch (Exception exception) when (SerializableWriteRetry.IsLockConflict(exception))
        {
            // Two confirmations of one order at once (write-flow review, 20 Dec 2026): the one that waited on the order lock
            // read before the other committed, and PostgreSQL refuses its draft with 40001 (or a deadlock or a lock wait that
            // ran out), wrapped by the execution strategy, not a DbUpdateException. Nothing of the item was saved; it is the
            // same concurrent write as above, answered per item, so the other items of the request keep their answers. The
            // transaction is rolled back when it is disposed on return (also when PostgreSQL ended it at its commit).
            db.ChangeTracker.Clear();
            return new(confirmation.PackageId, null, null, "CONFLICT", "REFRESH_PREVIEW", "Sipariş ya da faturası aynı anda başka bir işlemle değişti; bu onayla fatura kesilmedi. Listeyi yenileyip siparişin güncel durumuna bakın.");
        }
    }

    // The preview of one package, stage by stage in the order the rules ask; a stage's refusal is the answer. The order,
    // its package and connections; the lines and packages the invoice covers; the returned units; the invoice already on the
    // order; the amounts; the recipient; the e-Archive delivery and internet sale info; why a new invoice is not offered and
    // the write gates; the digest of what the owner approves; the row.
    private async Task<ServiceResult<InvoiceWorkspacePreviewItem>> BuildWorkspacePreviewAsync(
        Guid tenantId,
        InvoiceWorkspacePreviewTarget target,
        bool includeInternetSalesInfo,
        CancellationToken cancellationToken)
    {
        var subject = await LoadPreviewSubjectAsync(tenantId, target, cancellationToken);
        if (!subject.Succeeded) return Relay(subject);
        var (order, package, wholeSale, marketplace, provider) = subject.Value;
        var sale = await LoadPreviewSaleLinesAsync(tenantId, order, wholeSale, cancellationToken);
        if (!sale.Succeeded) return Relay(sale);
        var (sourceLines, activePackages, activePackageIds, allocations, activeLines) = sale.Value;
        var returns = await PreviewReturnsAsync(tenantId, order, target, wholeSale, activeLines, cancellationToken);
        if (!returns.Succeeded) return Relay(returns);
        var (returnedUnits, noInvoiceDueAcknowledged) = returns.Value;

        var invoices = await LoadPreviewInvoicesAsync(tenantId, order, provider, cancellationToken);
        if (!invoices.Succeeded) return Relay(invoices);
        var (orderInvoices, existing) = invoices.Value;
        var amounts = await PreviewAmountsAsync(tenantId, order, target, existing, wholeSale, noInvoiceDueAcknowledged, marketplace, sourceLines, activePackages, activeLines, returnedUnits, cancellationToken);
        if (!amounts.Succeeded) return Relay(amounts);
        var (lineVatRates, plan, packageTotal, calculated, lines, unreadableLine, choice) = amounts.Value;

        var recipientStage = await PreviewRecipientAsync(tenantId, order, marketplace, provider, existing, cancellationToken);
        if (!recipientStage.Succeeded) return Relay(recipientStage);
        var (recipient, taxIdentity, customerType, customerName) = recipientStage.Value;
        var invoiceType = recipient.InvoiceType;
        var (deliveryCarrierName, deliverySentAt, deliverySentAtNote, deliveryBlockedReason) = await PreviewDeliveryAsync(tenantId, package, existing, invoiceType, cancellationToken);
        var internetSalesInfoBlockedReason = InternetSalesInfoBlockedReason(existing, invoiceType, deliveryBlockedReason, marketplace, order);
        if (internetSalesInfoBlockedReason is not null) includeInternetSalesInfo = false;
        var taxTotal = calculated.TaxTotal;
        var taxExclusive = calculated.TaxExclusiveTotal;
        var (canCreate, blockedReason, nextAction, manualDocument) = await PreviewIssueGateAsync(tenantId, order, activePackages, activePackageIds, orderInvoices, existing,
            marketplace, provider, invoiceType, recipient, deliveryBlockedReason, unreadableLine, lineVatRates.UnknownRefusal(marketplace.PlatformCode, choice.LinesOnlyAsked), cancellationToken);
        (canCreate, blockedReason) = await PreviewWriteGatesAsync(tenantId, marketplace, provider, nextAction, canCreate, blockedReason, cancellationToken);

        var digest = PreviewDigest(target, order, activePackages, marketplace, provider, allocations, sourceLines, lineVatRates, choice, returnedUnits, orderInvoices,
            manualDocument, includeInternetSalesInfo, noInvoiceDueAcknowledged, taxExclusive, calculated, taxTotal, packageTotal, invoiceType, recipient);
        var canConfirm = canCreate && (nextAction is "DELIVERY_ONLY" or "SUBMIT_RETRY" or "CREATE_AND_SUBMIT");
        if (existing is not null && existing.PackageId is not null && existing.OrderFiscalGuarded)
        {
            canCreate = false;
            canConfirm = false;
            nextAction = "REVIEW";
            blockedReason = "Sipariş düzeyinde korunan eski bir mali fatura kaydı paketle ilişkili. Kayıt eşlemesi incelenmeden yeni işlem başlatılmadı.";
        }
        // An invoice already issued or past redrafting is not shown as a draft: its recipient and figures are the ones it froze, not
        // the order recalculated now (review, 18 Dec 2026), so the draft blocks stay empty for it.
        var issued = !TakesNewApproval(existing);
        // Whether returned or cancelled units go on the invoice is asked first, and only of an order nothing else stops. A choice whose
        // amount cannot be known exactly shows no draft (the figures read are another choice's) and waits for another one.
        var removedUnits = issued || !canConfirm || choice.Asked.Count == 0 ? null : choice.Asked;
        var awaitsChoice = choice.Refusal is not null;
        if (awaitsChoice && canConfirm) (canConfirm, blockedReason) = (false, choice.AllCanBeIncluded ? InvoiceRemovedUnitChoicePolicy.IncludeAllNeeded : InvoiceRemovedUnitChoicePolicy.OtherChoiceNeeded);
        // An included product whose VAT rate nobody knows closes the approval, never the question: "Çıkar" is the way back.
        var includedRateUnknown = removedUnits is not null && !awaitsChoice && lineVatRates.UnknownRefusal(marketplace.PlatformCode) is not null;
        if (includedRateUnknown) (canConfirm, blockedReason) = (false, InvoiceRemovedUnitChoicePolicy.IncludedVatRateUnknown);
        // The VAT rate is asked only when a pick opens the invoice; an order stopped for another reason says that reason instead.
        // While a pick is open there is no draft to show: its VAT would be a rate he did not pick.
        var vatRateConflicts = issued || !canConfirm || lineVatRates.Conflicts.Count == 0 ? null : lineVatRates.Conflicts;
        var awaitsPick = vatRateConflicts is not null && lineVatRates.AwaitsPick;
        if (awaitsPick) (canConfirm, blockedReason) = (false, InvoiceIssuePolicy.LineVatRateChoiceNeeded);
        var (draftLines, totals) = issued ? (lines, (InvoiceWorkspacePreviewTotals?)null)
            : awaitsPick || awaitsChoice || includedRateUnknown ? ([], null)
            : PreviewDraftFigures(lines, calculated.PayableTotal);
        var view = new InvoiceWorkspacePreviewItem(order.Id, package.Id, provider.Id, order.OrderNumber, marketplace.PlatformCode,
            marketplace.DisplayName, marketplace.Environment, customerType, customerName, taxIdentity,
            string.IsNullOrWhiteSpace(order.InvoiceAddressSnapshotJson) ? "{}" : order.InvoiceAddressSnapshotJson,
            invoiceType, order.Currency, awaitsChoice ? 0m : taxExclusive, awaitsChoice ? 0m : calculated.DiscountTotal, awaitsChoice ? 0m : taxTotal, awaitsChoice ? 0m : packageTotal, draftLines,
            canConfirm,
            blockedReason, digest, existing?.Id, existing?.Status.ToString().ToUpperInvariant(), nextAction, includeInternetSalesInfo,
            activePackages.Select(item => item.ExternalPackageId).Where(value => !string.IsNullOrWhiteSpace(value)).ToArray(),
            deliveryCarrierName, deliverySentAt, deliveryCarrierName is null ? null : package.ExternalPackageId,
            recipient.TaxpayerState switch
            {
                EInvoiceTaxpayerState.Registered => "REGISTERED",
                EInvoiceTaxpayerState.NotRegistered => "NOT_REGISTERED",
                EInvoiceTaxpayerState.Unknown => "UNKNOWN",
                _ => null
            },
            recipient.TaxpayerTitle, recipient.TargetAlias, internetSalesInfoBlockedReason,
            InvoiceLineArrangement.Returned(awaitsChoice ? [] : plan.ReturnedLines, sourceLines).Select(line => new InvoiceWorkspacePreviewReturnedLine(line.Description, line.Sku, line.ActiveQuantity, line.ReturnedQuantity)).ToArray(),
            noInvoiceDueAcknowledged ? InvoiceNoInvoiceDuePolicy.Wire(wholeSale ? NoInvoiceDueKind.Cancelled : NoInvoiceDueKind.Returned) : null,
            noInvoiceDueAcknowledged,
            wholeSale && await InvoiceNoInvoiceDueReader.SplitChildPendingAsync(db, tenantId, order.Id, cancellationToken),
            deliverySentAtNote,
            issued ? null : InvoiceRecipientSummaries.Build(order.BuyerType, order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, marketplace.PlatformCode, recipient),
            totals,
            PreviewInternetSale(existing, includeInternetSalesInfo, invoiceType, marketplace, order),
            EfaturamTurkeyTime.Day(order.OrderedAt),
            EfaturamTurkeyTime.Day(timeProvider.GetUtcNow()),
            TrendyolEFaturamInvoicePayload.SaleTypeCode,
            provider.DisplayName,
            VatRateConflicts: vatRateConflicts,
            RemovedUnits: removedUnits is null ? null : InvoiceLineArrangement.Arrange(removedUnits, units => units.OrderLineId, InvoiceLineArrangement.ExternalLineIds(sourceLines)));
        return ServiceResult<InvoiceWorkspacePreviewItem>.Ok(view);
    }

    // The draft's lines and totals block as the E-Faturam request writes them (TrendyolEFaturamInvoicePayload.Figures over
    // the lines the request is built from, TrendyolEFaturamInvoicePayload.Line), with the note "YALNIZ: ..." of
    // the amount the draft stores (InvoiceDraftService: InvoiceAmounts.TurkishInvoiceNote of the calculated total).
    private static (InvoiceWorkspacePreviewLine[] Lines, InvoiceWorkspacePreviewTotals? Totals) PreviewDraftFigures(InvoiceWorkspacePreviewLine[] lines, decimal payableTotal)
    {
        var figures = TrendyolEFaturamInvoicePayload.Figures(lines.Select(line => TrendyolEFaturamInvoicePayload.Line(
            line.Description, line.Unit, line.Quantity, line.UnitPrice, line.Total, line.VatAmount, line.VatRate, line.DiscountAmount)).ToArray());
        var draftLines = lines.Zip(figures.Lines, (line, figure) => line with
        {
            InvoiceUnitPrice = figure.UnitPriceAmount,
            LineExtensionAmount = figure.TotalAmount,
            TaxableAmount = figure.TaxableAmount
        }).ToArray();
        var totals = new InvoiceWorkspacePreviewTotals(figures.LineExtensionAmount, figures.AllowanceTotalAmount, figures.TaxExclusiveAmount,
            figures.Taxes.Select(tax => new InvoiceWorkspacePreviewTax(tax.Percent, tax.TaxableAmount, tax.TaxAmount)).ToArray(),
            figures.TaxTotal, figures.TaxInclusiveAmount, figures.PayableAmount, payableTotal >= 0 ? InvoiceAmounts.TurkishInvoiceNote(payableTotal) : "");
        return (draftLines, totals);
    }

    // The E-Arşiv internet sale info a new invoice carries when the option is on (TrendyolEFaturamCanonicalPayload.Create:
    // paymentInfo, paid on the order date); null when it is off, the invoice is not an e-Archive or one is already on the order.
    // No invoice yet, or a draft that never reached the provider: this approval decides what it carries (InvoiceWorkspaceConfirmedIssue), the
    // internet sale choice too, so it is checked and shown like a new one.
    private static bool TakesNewApproval([System.Diagnostics.CodeAnalysis.NotNullWhen(false)] Invoice? existing) =>
        existing is null || InvoiceDeliveryPolicies.TakesNewApproval(existing.Status, existing.LastErrorCode, existing.ExternalReference);

    private static InvoiceWorkspacePreviewInternetSale? PreviewInternetSale(Invoice? existing, bool includeInternetSalesInfo, string invoiceType, PlatformConnection marketplace, Order order) =>
        TakesNewApproval(existing) && includeInternetSalesInfo && invoiceType == EInvoiceRecipientPolicy.EArchiveType
            && TrendyolEFaturamCanonicalPayload.InternetSalePayment(marketplace.PlatformCode, order.CustomerSnapshotJson, order.OrderedAt, out _) is { } payment
            ? new(payment.PurchaseUrl, payment.PaymentAgentName, payment.PaymentMeans, payment.PaymentDate)
            : null;

    // A stage's refusal as the preview's answer: the same error, unchanged.
    private static ServiceResult<InvoiceWorkspacePreviewItem> Relay<T>(ServiceResult<T> refused) => new(null, refused.Error);

    // The order, the selected package of it and the two connections; whether the order is previewed as its whole sale.
    private async Task<ServiceResult<PreviewSubject>> LoadPreviewSubjectAsync(Guid tenantId, InvoiceWorkspacePreviewTarget target, CancellationToken cancellationToken)
    {
        var order = await db.Orders.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == target.OrderId, cancellationToken);
        if (order is null) return ServiceResult<PreviewSubject>.Fail("ORDER_NOT_FOUND", "Sipariş bulunamadı.", 404);
        var package = await db.ShipmentPackages.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == target.PackageId && x.OrderId == order.Id, cancellationToken);
        if (package is null) return ServiceResult<PreviewSubject>.Fail("PACKAGE_NOT_FOUND", "Seçilen paket bu siparişe ait değil.", 404);
        // Owner, 1 Dec 2026 evening: an order whose every line was cancelled can be invoiced after the warning; without the
        // acknowledgement on the request it is refused. With it the invoice is the whole original sale (WholeSaleLines).
        var orderCancelled = !DashboardMetricPolicy.IsInvoiceEligibleOrder(order.DerivedStatus) || await workspaceReader.NoInvoiceDueCancelledAsync(tenantId, order.Id, cancellationToken);
        // Owner, 23 Dec 2026: with every package cancelled there is no invoice at all, acknowledged or not.
        if (orderCancelled && await InvoiceNoInvoiceDueReader.EveryPackageCancelledAsync(db, tenantId, order.Id, cancellationToken))
            return InvoicingResults.Refuse<PreviewSubject>(InvoiceIssuePolicy.OrderCancelledForGood);
        if (orderCancelled && !target.AcknowledgeNoInvoiceDue)
            return InvoicingResults.Refuse<PreviewSubject>(InvoiceIssuePolicy.OrderFullyCancelled);
        var wholeSale = orderCancelled;
        if (!wholeSale && !DashboardMetricPolicy.IsInvoiceEligiblePackage(package.Status))
            return ServiceResult<PreviewSubject>.Fail("INVOICE_PACKAGE_NOT_ELIGIBLE", "İptal edilmiş sipariş veya paket için satış faturası oluşturulamaz.", 422);
        if (!wholeSale && (DashboardMetricPolicy.IsSaleInvoiceBlockedOrder(order.DerivedStatus) || DashboardMetricPolicy.IsSaleInvoiceBlockedPackage(package.Status)))
            return ServiceResult<PreviewSubject>.Fail(DashboardMetricPolicy.SaleInvoiceStatusBlockedCode, InvoiceWorkspaceLabels.SaleInvoiceStatusBlockedMessage, 422);
        var marketplace = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == package.ConnectionId, cancellationToken);
        var provider = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == target.ProviderConnectionId, cancellationToken);
        if (marketplace is null || provider is null || provider.PlatformCode != "TRENDYOL_EFATURAM" || provider.Status is not ("ACTIVE" or "VERIFIED"))
            return ServiceResult<PreviewSubject>.Fail("INVOICE_CONNECTION_INVALID", "Aktif E-Faturam sağlayıcısı ve pazaryeri sipariş bağlantısı gerekli.", 422);
        return ServiceResult<PreviewSubject>.Ok((order, package, wholeSale, marketplace, provider));
    }

    // The order's lines, the current packages the invoice covers with their line allocations, and the lines it is built from.
    private async Task<ServiceResult<PreviewSaleLines>> LoadPreviewSaleLinesAsync(Guid tenantId, Order order, bool wholeSale, CancellationToken cancellationToken)
    {
        var sourceLines = await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.OrderId == order.Id).OrderBy(x => x.Id).ToListAsync(cancellationToken);
        if (sourceLines.Count == 0) return ServiceResult<PreviewSaleLines>.Fail("INVOICE_LINES_MISSING", "Fatura önizlemesi için sipariş ürün satırları bulunamadı.", 422);
        // The whole sale of a cancelled order takes every current package (cancelled ones too) for its totals and targets.
        var activePackages = await MarketplaceSalesService.CurrentShipmentPackages(db)
            .Where(x => x.TenantId == tenantId && x.OrderId == order.Id && (wholeSale || x.Status != ShipmentPackageStatus.Cancelled))
            .OrderBy(x => x.Id).ToListAsync(cancellationToken);
        if (activePackages.Count == 0)
            return ServiceResult<PreviewSaleLines>.Fail("INVOICE_PACKAGE_NOT_ELIGIBLE", "Siparişte faturalanabilir paket bulunamadı.", 422);
        if (!wholeSale && activePackages.Any(item => DashboardMetricPolicy.IsSaleInvoiceBlockedPackage(item.Status)))
            return ServiceResult<PreviewSaleLines>.Fail(DashboardMetricPolicy.SaleInvoiceStatusBlockedCode, InvoiceWorkspaceLabels.SaleInvoiceStatusBlockedMessage, 422);
        if (activePackages.Any(item => item.ConnectionId != order.ConnectionId))
            return ServiceResult<PreviewSaleLines>.Fail("INVOICE_PACKAGE_CONNECTION_MISMATCH", "Sipariş paketleri farklı pazaryeri bağlantılarına bağlı. Tek belge güvenli hedeflere ayrıştırılamadığı için fatura kesilmedi.", 422);
        var activePackageIds = activePackages.Select(item => item.Id).ToList();
        var allocations = await db.PackageLineAllocations.AsNoTracking()
            .Where(x => x.TenantId == tenantId && activePackageIds.Contains(x.PackageId)).ToListAsync(cancellationToken);
        IReadOnlyList<OrderLine> activeLines;
        if (wholeSale) activeLines = InvoiceSaleReturns.WholeSaleLines(sourceLines);
        else if (!InvoiceLineResolver.TryResolveWholeOrderInvoiceLines(sourceLines, allocations, activePackageIds, out var resolvedLines, out var allocationError))
            return ServiceResult<PreviewSaleLines>.Fail("INVOICE_PACKAGE_LINE_ALLOCATION_INVALID", allocationError!, 422);
        else activeLines = resolvedLines;
        return ServiceResult<PreviewSaleLines>.Ok((sourceLines, activePackages, activePackageIds, allocations, activeLines));
    }

    // The order's returned units, and whether the owner's "Yine de Kes" is needed and given.
    private async Task<ServiceResult<PreviewReturns>> PreviewReturnsAsync(Guid tenantId, Order order, InvoiceWorkspacePreviewTarget target, bool wholeSale,
        IReadOnlyList<OrderLine> activeLines, CancellationToken cancellationToken)
    {
        // Owner's rule of 6 Nov 2026: returned units stay off a sale invoice unless he includes them (InvoiceSaleChoice, 27 Dec 2026);
        // an order returned in full gets none. Owner's
        // rule of 1 Dec 2026: the warning "Bu Sipariş İçin Fatura Gerekmiyor" comes first; with his "Yine de Kes" on the request
        // the order is previewed (and later issued) for the whole sale.
        var returnedUnits = wholeSale ? new Dictionary<Guid, decimal>() : await InvoiceSaleReturns.ReturnedUnitsAsync(db, tenantId, order.Id, cancellationToken);
        var noInvoiceDueAcknowledged = wholeSale;
        if (InvoiceSaleReturnPolicy.Classify(InvoiceSaleReturns.Units(activeLines, returnedUnits)) == InvoiceSaleReturnScope.Full)
        {
            if (!target.AcknowledgeNoInvoiceDue) return InvoicingResults.Refuse<PreviewReturns>(InvoiceIssuePolicy.OrderFullyReturned);
            noInvoiceDueAcknowledged = true;
            returnedUnits = new Dictionary<Guid, decimal>();
        }
        return ServiceResult<PreviewReturns>.Ok((returnedUnits, noInvoiceDueAcknowledged));
    }

    // The sale invoices already on the order (newest first) and the one the preview shows, from the same provider only.
    private async Task<ServiceResult<PreviewInvoices>> LoadPreviewInvoicesAsync(Guid tenantId, Order order, PlatformConnection provider, CancellationToken cancellationToken)
    {
        var orderInvoices = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.OrderId == order.Id && x.OriginalInvoiceId == null && x.SequencePurpose == "SALE")
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(cancellationToken);
        var existing = orderInvoices.Count == 1 ? orderInvoices[0] : null;
        if (existing is not null && existing.ProviderConnectionId != provider.Id)
            return ServiceResult<PreviewInvoices>.Fail("INVOICE_PROVIDER_MISMATCH", "Mevcut faturanın sağlayıcısı kullanılmalıdır. Başka sağlayıcıyla yeniden mali fatura oluşturulamaz.", 409);
        return ServiceResult<PreviewInvoices>.Ok((orderInvoices, existing));
    }

    // The order's totals without cancelled units, the lines' VAT rates and the invoice's lines and totals for the kept units.
    private async Task<ServiceResult<PreviewAmounts>> PreviewAmountsAsync(Guid tenantId, Order order, InvoiceWorkspacePreviewTarget target, Invoice? existing, bool wholeSale, bool noInvoiceDueAcknowledged,
        PlatformConnection marketplace, List<OrderLine> sourceLines, List<ShipmentPackage> activePackages, IReadOnlyList<OrderLine> activeLines, IReadOnlyDictionary<Guid, decimal> returnedUnits,
        CancellationToken cancellationToken)
    {
        var resolvedTotals = InvoiceAmounts.ResolveOrderTotals(
            order.NetAmount,
            order.GrossAmount,
            order.DiscountAmount,
            activePackages.Select(item => new InvoicePackageTotalSource(item.NetAmount, item.GrossAmount, item.DiscountAmount)).ToArray());
        // Owner, 1 Dec 2026: cancelled units are left out of the amount (totals that still hold them lose them at their share;
        // totals the marketplace already lowered stay); the whole sale of a cancelled order keeps the order's own totals.
        // Never a guessed amount (review 1 Dec 2026): units that must leave totals holding a discount no line explains stop it.
        // Owner, 27 Dec 2026: unless he includes some of them; a choice that opens such an order is offered instead of the refusal.
        var choice = wholeSale ? InvoiceSaleChoice.Whole(activeLines, resolvedTotals)
            : await InvoiceSaleChoice.ResolveAsync(db, order, sourceLines, activeLines, returnedUnits, resolvedTotals,
                target.RemovedUnitChoices ?? InvoiceRemovedUnitChoicePolicy.Read(existing?.RemovedUnitChoicesJson), ask: !noInvoiceDueAcknowledged, cancellationToken);
        if (choice.Basis is not { } basis || choice.Refusal is not null && !TakesNewApproval(existing))
            return InvoicingResults.Refuse<PreviewAmounts>(InvoiceIssuePolicy.DiscountNotAllocatable);
        // A line the marketplace reported no VAT rate for takes its product card's rate (InvoiceLineVatRates); with
        // neither, the preview still shows the line but cannot be confirmed ("KDV Oranı Bilinmiyor"). A reported rate that is
        // not the panel's is asked: the preview is confirmed only with the owner's pick on the request ("KDV Oranı
        // Uyuşmuyor"). A line returned in full is not on the invoice, so its rate does not matter.
        var lineVatRates = await InvoiceLineVatRates.ResolveAsync(db, tenantId, marketplace.PlatformCode, order.ConnectionId, basis.KeptLines, cancellationToken, target.VatRateChoices);
        // A partly returned order is invoiced for its kept units, at their share of the order total (InvoiceSaleReturns.Plan).
        var plan = InvoiceSaleReturns.Plan(basis.ActiveLines, basis.Returned, line => lineVatRates[line.Id] ?? line.VatRate, basis.Totals);
        var packageTotal = plan.Totals.PayableAmount;
        // A package holding a product line that could not be read: the preview shows what is known but cannot be
        // confirmed ("Okunamayan Ürün Satırı"); when the known lines do not even add up to the order, that is the reason.
        var unreadableLine = activePackages.Any(item => item.UnreadableLineCount > 0);
        if (!InvoiceAmounts.TryCalculatePackage(plan.Lines, plan.Totals.GrossAmount, plan.Totals.DiscountAmount, packageTotal, out var calculated, out var calculationError))
            return unreadableLine
                ? ServiceResult<PreviewAmounts>.Fail(InvoiceIssuePolicy.OrderLineUnreadableCode, InvoiceIssuePolicy.OrderLineUnreadableFor(marketplace.PlatformCode).Message, 422)
                : ServiceResult<PreviewAmounts>.Fail("INVOICE_TOTAL_MISMATCH", calculationError ?? "Sipariş ürün toplamı ile sipariş/paket toplamı eşleşmiyor.", 422);

        var lines = InvoiceLineArrangement.Computed(calculated!.Lines, sourceLines).Select(line => new InvoiceWorkspacePreviewLine(line.Description, line.Sku, line.Quantity, "ADET", line.VatRate,
            line.UnitPrice, line.DiscountAmount, line.VatAmount, line.PayableAmount)).ToArray();
        return ServiceResult<PreviewAmounts>.Ok((lineVatRates, plan, packageTotal, calculated, lines, unreadableLine, choice));
    }

    // Who the invoice is issued to: the document type, the tax number, individual or corporate, the name.
    private async Task<ServiceResult<PreviewRecipient>> PreviewRecipientAsync(Guid tenantId, Order order, PlatformConnection marketplace, PlatformConnection provider,
        Invoice? existing, CancellationToken cancellationToken)
    {
        // A new invoice, or an unsent one that may be drafted again, takes the type the taxpayer lookup gives (cached
        // here; the issuing request asks again). A type that changed redrafts an unsent invoice (UnsentDraftDriftAsync).
        var recipient = TakesNewApproval(existing)
            ? await EInvoiceRecipientResolver.ResolveAsync(invoiceProvider,
                new AdapterContext(tenantId, provider.Id, "invoice-preview", $"invoice-preview:{order.Id:N}", timeProvider.GetUtcNow().AddMinutes(1)),
                marketplace.PlatformCode, order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, fresh: false, cancellationToken)
            : EInvoiceRecipientDecision.WithoutLookup(existing.InvoiceType);
        var invoiceType = recipient.InvoiceType;
        // A new invoice for a Hepsiburada buyer of unknown kind waits for the owner (16 Nov 2026); an invoice already on the
        // order is still shown as it is.
        if (TrendyolEFaturamCanonicalPayload.IsRecipientKindAmbiguous(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson) && existing is null)
            return ServiceResult<PreviewRecipient>.Fail(InvoiceIssuePolicy.RecipientKindUnknownCode, InvoiceIssuePolicy.RecipientKindUnknown.Message, 422);
        var (taxIdentity, corporate, taxIdentityInvalid) = InvoiceRecipientSummaries.PreviewIdentity(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson);
        var customerType = corporate ? "Kurumsal" : "Bireysel";
        if (taxIdentityInvalid)
            return ServiceResult<PreviewRecipient>.Fail(InvoiceRecipientSummaries.CorporateTaxIdRequiredCode, InvoiceRecipientSummaries.CorporateTaxIdRequiredMessage, 422);
        // The name the invoice is issued to (the invoice address before the account holder), as E-Faturam receives it.
        var customerName = TrendyolEFaturamCanonicalPayload.ResolveRecipientName(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, invoiceType)
            ?? InvoiceWorkspaceLabels.InvoiceWorkspaceCustomerName(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, order.ShipmentAddressSnapshotJson);
        return ServiceResult<PreviewRecipient>.Ok((recipient, taxIdentity, customerType, customerName));
    }

    // The e-Archive delivery details of a new e-Archive: the carrier and the sent date, or why they cannot be given yet.
    private async Task<(string? CarrierName, DateTimeOffset? SentAt, string? SentAtNote, string? BlockedReason)> PreviewDeliveryAsync(Guid tenantId,
        ShipmentPackage package, Invoice? existing, string invoiceType, CancellationToken cancellationToken)
    {
        string? deliveryCarrierName = null;
        DateTimeOffset? deliverySentAt = null;
        string? deliverySentAtNote = null;
        string? deliveryBlockedReason = null;
        if (existing is null && invoiceType == "EARSIVFATURA")
        {
            if (!InvoiceDeliveryPolicies.IsValidFiscalDeliveryPackage(new(
                    package.ExternalPackageId,
                    package.CargoProviderExternalId,
                    package.StatusOccurredAt)))
                deliveryBlockedReason = "E-Arşiv için gönderim tarihi ve E-Faturam kataloğunda doğrulanmış kargo firması gerekli. Sipariş paketini yeniden eşitleyin.";
            else
            {
                // B14A-09: the preview shows the sent date the draft will freeze (not the package's last status time), and
                // says so when it is not a recorded "shipped" status.
                var (fiscalSentAt, shipped) = await InvoiceDeliveryPolicies.FiscalSentAtWithSourceAsync(db, tenantId, package.Id, package.StatusOccurredAt, cancellationToken);
                deliverySentAt = fiscalSentAt;
                if (!shipped) deliverySentAtNote = InvoiceDeliveryPolicies.FiscalSentAtNote(package.Status, fiscalSentAt);
                TrendyolCarrierCatalog.TryResolve(package.CargoProviderExternalId ?? string.Empty, out var carrier);
                deliveryCarrierName = carrier.Name;
            }
        }
        return (deliveryCarrierName, deliverySentAt, deliverySentAtNote, deliveryBlockedReason);
    }

    // Report item 18: the E-Arşiv internet sale info is filled the same way on every marketplace; when it cannot be
    // filled yet the option is turned off here with the reason, so the invoice is never refused for it later.
    internal static string? InternetSalesInfoBlockedReason(Invoice? existing, string invoiceType, string? deliveryBlockedReason, PlatformConnection marketplace, Order order)
    {
        string? internetSalesInfoBlockedReason = null;
        if (TakesNewApproval(existing) && invoiceType == "EARSIVFATURA")
        {
            if (deliveryBlockedReason is not null)
                internetSalesInfoBlockedReason = "Taşıyıcı henüz belli değil (PttAVM'de takip numarası, Shopify'da gönderim gelmeden bulunamaz); internet satış bilgisi gönderimden sonra eklenebilir.";
            else if (TrendyolEFaturamCanonicalPayload.InternetSalePayment(marketplace.PlatformCode, order.CustomerSnapshotJson, order.OrderedAt, out _) is null)
                internetSalesInfoBlockedReason = string.Equals(marketplace.PlatformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase)
                    ? "Shopify mağaza adresi veya siparişin ödeme yöntemi okunamadı; sipariş yeniden eşitlendikten sonra internet satış bilgisi eklenebilir."
                    : "Bu pazaryeri için internet satış bilgisi doldurulamıyor.";
        }
        return internetSalesInfoBlockedReason;
    }

    // Whether a new fiscal invoice is offered, with the first reason it is not, and the next action of the invoice on the order.
    private async Task<(bool CanCreate, string? BlockedReason, string NextAction, object? ManualDocument)> PreviewIssueGateAsync(Guid tenantId, Order order,
        List<ShipmentPackage> activePackages, List<Guid> activePackageIds, List<Invoice> orderInvoices, Invoice? existing, PlatformConnection marketplace,
        PlatformConnection provider, string invoiceType, EInvoiceRecipientDecision recipient, string? deliveryBlockedReason, bool unreadableLine, InvoiceIssueRefusal? vatRateRefusal,
        CancellationToken cancellationToken)
    {
        // A package the seller reopened after a cancelled invoice (n11, Pazarama, PTT AVM) holds no invoice any more.
        var reopenedPackageIds = await MarketplaceInvoiceReopen.ReopenedPackageIdsAsync(db, tenantId, activePackageIds, cancellationToken);
        var remoteInvoicePresent = activePackages.Any(item => item.MarketplaceInvoiceStatus is MarketplaceInvoiceStatus.Invoiced or MarketplaceInvoiceStatus.Received
            && !MarketplaceInvoiceReopen.Overrides(item, reopenedPackageIds));
        var manuallyUploaded = activePackages.Any(item => MarketplaceInvoiceStatePolicy.IsManuallyUploaded(item.ManualInvoiceStatus));
        var legacyInvoiceConflict = orderInvoices.Count > 1;
        var manualDocument = await db.ManualOrderInvoiceDocuments.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.OrderId == order.Id && item.Status == "ACTIVE")
            .OrderByDescending(item => item.CreatedAt)
            .Select(item => new { item.Id, item.DocumentType, item.DocumentUrl, item.InvoiceNumber, item.IssuedAt })
            .FirstOrDefaultAsync(cancellationToken);
        var creationSwitchOff = TakesNewApproval(existing)
            && !MarketplaceInvoiceCreationPolicy.IsEnabled(marketplace.PlatformCode, marketplace.SettingsJson); // a resend is a submission too (the switch, §4.4)
        var panelInvoicesOff = existing is null && MarketplaceInvoiceCreationPolicy.PanelInvoices(marketplace.PlatformCode, marketplace.SettingsJson) == false;
        var canCreate = !remoteInvoicePresent && !manuallyUploaded && !legacyInvoiceConflict && manualDocument is null && deliveryBlockedReason is null
            && !creationSwitchOff && !panelInvoicesOff && InvoiceDeliveryEnvironmentPolicy.IsCompatible(provider.Environment, marketplace.Environment);
        string? blockedReason = canCreate ? null
            : remoteInvoicePresent ? "Pazaryeri siparişinde fatura bulundu veya işleniyor. Yeni mali fatura kesimi kapatıldı; önce platformdaki belgeyi eşitleyin."
            : manuallyUploaded ? "Sipariş fatura yüklendi olarak işaretlenmiş. Yeni mali fatura kesimi kapatıldı; önce fatura durumunu değiştirin."
            : legacyInvoiceConflict ? "Siparişte birden fazla tarihî mali fatura kaydı bulundu. Yeni kesim durduruldu; kayıtlar korunarak incelenmeli."
            : manualDocument is not null ? "Siparişe manuel fatura belgesi eklendi. İkinci mali fatura kesilmedi; aynı belgeyi platforma iletin veya yeni sürümle değiştirin."
            : deliveryBlockedReason is not null ? deliveryBlockedReason
            : creationSwitchOff ? MarketplaceInvoiceCreationPolicy.DisabledMessage
            : panelInvoicesOff ? MarketplaceInvoiceCreationPolicy.PanelInvoicesOffMessage
            : InvoiceDeliveryEnvironmentPolicy.DescribeMismatch(provider.Environment, marketplace.Environment);
        if (existing is null && InvoiceIssuePolicy.Refusal(invoiceType, order.Currency, MicroExportRule.Classify(marketplace.PlatformCode, order.StoreFrontCode, order.CustomerSnapshotJson), recipient) is { } issueRefusal)
        {
            canCreate = false;
            blockedReason = issueRefusal.Message;
        }
        else if (TakesNewApproval(existing) && recipient.Refusal == InvoiceIssuePolicy.RecipientCountryUnknown)
        {
            canCreate = false;
            blockedReason = InvoiceIssuePolicy.RecipientCountryUnknown.Message;
        }
        else if (TakesNewApproval(existing) && unreadableLine)
        {
            canCreate = false;
            blockedReason = InvoiceIssuePolicy.OrderLineUnreadableFor(marketplace.PlatformCode).Message;
        }
        else if (TakesNewApproval(existing) && vatRateRefusal is not null)
        {
            canCreate = false;
            blockedReason = vatRateRefusal.Message;
        }
        var nextAction = manualDocument is not null ? "MANUAL_DOCUMENT_PRESENT" : existing is null ? "CREATE_AND_SUBMIT"
            : ExistingInvoiceNextAction(existing.Status, existing.LastErrorCode, existing.ExternalReference);
        if (remoteInvoicePresent || legacyInvoiceConflict) nextAction = "REVIEW";
        if (existing is not null && nextAction == "REVIEW")
        {
            canCreate = false;
            blockedReason = InvoiceProblemNoticePolicy.IsBuyerRejected(existing.Status, existing.LastErrorCode) && !remoteInvoicePresent && !legacyInvoiceConflict
                ? InvoiceProblemNoticePolicy.BuyerRejectedRefusalMessage
                : "Bu paket için mevcut mali fatura kaydı var. Durumu incelenmeden yeni mali gönderim başlatılamaz.";
        }
        return (canCreate, blockedReason, nextAction, manualDocument);
    }

    // The write gates of an offered invoice: the provider's credential, its submit switch, the marketplace's delivery switch.
    private async Task<(bool CanCreate, string? BlockedReason)> PreviewWriteGatesAsync(Guid tenantId, PlatformConnection marketplace, PlatformConnection provider,
        string nextAction, bool canCreate, string? blockedReason, CancellationToken cancellationToken)
    {
        if (canCreate)
        {
            var providerHasCredential = await db.PlatformCredentials.AsNoTracking().AnyAsync(credential =>
                credential.TenantId == tenantId && credential.ConnectionId == provider.Id && credential.RevokedAt == null, cancellationToken);
            if (!providerHasCredential)
            {
                canCreate = false;
                blockedReason = "Seçilen E-Faturam bağlantısında etkin kimlik bilgisi yok.";
            }
            else if ((nextAction is "CREATE_AND_SUBMIT" or "SUBMIT_RETRY")
                     && !await jobCommands.WriteGates(tenantId, provider.Id, InvoicingCapabilities.InvoiceSubmit, cancellationToken))
            {
                canCreate = false;
                blockedReason = "E-Faturam fatura oluşturma izni kapalı veya doğrulanmamış.";
            }
            else if ((nextAction is "CREATE_AND_SUBMIT" or "DELIVERY_ONLY")
                     && !await jobCommands.WriteGates(tenantId, marketplace.Id, InvoicingCapabilities.InvoiceDeliver, cancellationToken))
            {
                canCreate = false;
                blockedReason = await jobCommands.DeliveryBlockedReasonAsync(tenantId, marketplace.Id, cancellationToken);
            }
        }
        return (canCreate, blockedReason);
    }

    // The digest of what the owner approves (PreviewDigest): the confirmation builds the preview again and compares it.
    private static string PreviewDigest(InvoiceWorkspacePreviewTarget target, Order order, List<ShipmentPackage> activePackages, PlatformConnection marketplace,
        PlatformConnection provider, List<PackageLineAllocation> allocations, List<OrderLine> sourceLines, InvoiceResolvedVatRates lineVatRates,
        InvoiceSaleChoice choice, IReadOnlyDictionary<Guid, decimal> returnedUnits, List<Invoice> orderInvoices, object? manualDocument, bool includeInternetSalesInfo,
        bool noInvoiceDueAcknowledged, decimal taxExclusive, InvoicePackageCalculation calculated, decimal taxTotal, decimal packageTotal, string invoiceType,
        EInvoiceRecipientDecision recipient)
    {
        var digestSource = JsonSerializer.Serialize(new
        {
            target.OrderId,
            target.PackageId,
            target.ProviderConnectionId,
            order.OrderNumber,
            order.OrderedAt,
            order.Currency,
            OrderNetAmount = order.NetAmount,
            order.CustomerSnapshotJson,
            order.InvoiceAddressSnapshotJson,
            order.ShipmentAddressSnapshotJson,
            Packages = activePackages.Select(item =>
                new
                {
                    item.Id,
                    item.ExternalPackageId,
                    item.NetAmount,
                    item.GrossAmount,
                    item.DiscountAmount,
                    item.Status,
                    item.StatusOccurredAt,
                    item.CargoProviderExternalId,
                    item.MarketplaceInvoiceStatus,
                    item.MarketplaceInvoiceNumber,
                    item.MarketplaceInvoiceUrl,
                    // Not when the panel last looked (MarketplaceInvoiceObservedAt): a check that found the same changes nothing the owner approved.
                    item.MarketplaceInvoiceSourceUpdatedAt
                }),
            Marketplace = new { marketplace.PlatformCode, marketplace.Environment, marketplace.SettingsJson },
            Provider = new { provider.PlatformCode, provider.Environment },
            Allocations = allocations.OrderBy(item => item.PackageId).ThenBy(item => item.OrderLineId).ThenBy(item => item.SourceEventId).Select(item => new { item.PackageId, item.OrderLineId, item.AllocatedQuantity, item.SourceEventId }),
            SourceLines = sourceLines.Select(line =>
                new
                {
                    line.Id,
                    line.TitleSnapshot,
                    line.Sku,
                    line.OrderedQuantity,
                    line.CancelledQuantity,
                    line.UnitPrice,
                    line.VatRate,
                    InvoicedVatRate = lineVatRates[line.Id],
                    Returned = returnedUnits.GetValueOrDefault(line.Id)
                }),
            Existing = orderInvoices.Select(item => new { item.Id, item.PackageId, item.Status, item.Version, item.InvoiceNumber, item.ExternalReference, item.LastErrorCode, item.OrderFiscalGuarded }),
            ManualDocument = manualDocument,
            includeInternetSalesInfo,
            noInvoiceDueAcknowledged,
            Totals = new { taxExclusive, Discount = calculated.DiscountTotal, taxTotal, Payable = packageTotal, invoiceType },
            Taxpayer = new { recipient.TaxpayerState, recipient.TargetAlias }
        });
        // The rates a pick was made between and the removed units he includes, only where there are some: every other order's digest is what it was.
        return InvoiceBillingRules.Hash(digestSource + (lineVatRates.Conflicts.Count == 0 ? "" : JsonSerializer.Serialize(lineVatRates.Conflicts))
            + InvoiceRemovedUnitChoicePolicy.Write(choice.Asked));
    }

    // A pre-provider refusal is checked before the in-progress states: it sits in Submitting with an error code.
    internal static string ExistingInvoiceNextAction(InvoiceStatus status, string? lastErrorCode, string? externalReference) => status switch
    {
        _ when InvoiceMarketplaceRetryPolicy.CanRetryDelivery(status, lastErrorCode) => "DELIVERY_ONLY",
        InvoiceStatus.Completed => "NONE",
        _ when InvoiceDeliveryPolicies.TakesNewApproval(status, lastErrorCode, externalReference) => "SUBMIT_RETRY",
        InvoiceStatus.Submitting or InvoiceStatus.UnknownResult or InvoiceStatus.Submitted or InvoiceStatus.MarketplacePending => "WAIT",
        _ => "REVIEW"
    };

    internal const string RedraftedFromOrderCode = "INVOICE_REDRAFTED_FROM_ORDER";

    // The number the invoice itself carries (TrendyolEFaturamCanonicalPayload.RecipientTaxId, one key list; scan 25 Nov
    // 2026 C-6: the preview read its own list and could show another field than the invoice used).
    internal static string ReadTaxIdentity(string customerJson, string addressJson) =>
        TrendyolEFaturamCanonicalPayload.RecipientTaxId(customerJson, addressJson) is { Length: > 0 } taxId ? taxId : "—";

    private static bool FixedDigestEquals(string first, string second)
    {
        try
        {
            var firstBytes = Convert.FromHexString(first);
            var secondBytes = Convert.FromHexString(second);
            return firstBytes.Length == secondBytes.Length && CryptographicOperations.FixedTimeEquals(firstBytes, secondBytes);
        }
        catch (FormatException) { return false; }
    }
}
