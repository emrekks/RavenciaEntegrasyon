using System.Data;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
// What each stage of CreateDraftAsync hands to the next.
using DraftLines = (
    System.Collections.Generic.List<MarketplaceHub.Domain.OrderLine> OrderLines,
    System.Collections.Generic.Dictionary<System.Guid, decimal>? PackageQuantities,
    System.Collections.Generic.List<MarketplaceHub.Domain.OrderLine> AllOrderLines,
    MarketplaceHub.Infrastructure.Persistence.InvoiceSaleChoice Choice,
    bool NoInvoiceDueAcknowledged,
    System.Collections.Generic.IReadOnlyDictionary<System.Guid, decimal> VatRates,
    string? VatRateChoicesJson);
using DraftSubject = (
    MarketplaceHub.Domain.Order Order,
    MarketplaceHub.Domain.ShipmentPackage? SelectedPackage,
    bool WholeSale,
    MarketplaceHub.Domain.PlatformConnection Provider,
    MarketplaceHub.Domain.PlatformConnection OrderConnection,
    System.Collections.Generic.List<MarketplaceHub.Domain.ShipmentPackage> ActivePackagesForOrder);

namespace MarketplaceHub.Infrastructure.Persistence;

// Drafts a sale invoice from an order, reads an invoice's detail and validates a draft (Draft -> Ready or ValidationFailed).
// Nothing here submits, queues or sends: the submission is queued only by the owner's confirmation (InvoiceWorkspaceWorkflow)
// through InvoiceJobCommands. Registered scoped (DependencyInjection.AddInvoicingBillingClasses) over the scope's DbContext, clock, ports and services.
internal sealed class InvoiceDraftService(AppDbContext db, TimeProvider timeProvider, IInvoiceProviderPort invoiceProvider,
    [FromKeyedServices(InvoicingBillingService.PartySnapshotProtectorPurpose)] IDataProtector partyProtector,
    InvoiceLineResolver lineResolver, InvoiceJobCommands jobCommands, InvoiceLinkRevocationService linkRevocation, InvoiceWorkspaceReader workspaceReader)
{
    // The draft of an order's sale invoice, stage by stage in the order the rules ask; a stage's refusal is the answer. The
    // request's own key and the order's one-invoice guard under the order lock; the order, its package, connections and live
    // packages; the recipient and the gates of a new invoice; the lines, returned units and VAT rates; the amounts; then the
    // invoice, its lines and the frozen receiver are saved.
    public async Task<ServiceResult<InvoiceDetailView>> CreateDraftAsync(Guid tenantId, CreateInvoiceCommand command, string idempotencyKey, CancellationToken cancellationToken, bool redraft = false)
    {
        // An adjustment would still be sent as a full SATIS e-Archive outside the order's one-invoice guard,
        // so a second fiscal invoice for the same goods could reach the tax authority. Refused until a real
        // IADE flow (IADE type, original number/date, accepted original) exists.
        if (command.OriginalInvoiceId is not null)
            return InvoicingResults.Refuse<InvoiceDetailView>(InvoiceIssuePolicy.AdjustmentFlowUnavailable);
        // The confirmation keeps one key per order; another order's draft under it would stand in that order's way.
        if (idempotencyKey.StartsWith(InvoiceWorkspaceConfirmedIssue.OrderDraftKeyPrefix, StringComparison.OrdinalIgnoreCase)
            && !idempotencyKey.Equals($"{InvoiceWorkspaceConfirmedIssue.OrderDraftKeyPrefix}{command.OrderId:N}", StringComparison.OrdinalIgnoreCase))
            return KeyReused();
        if (await ReplayAsync(tenantId, command, idempotencyKey, cancellationToken) is { } earlier) return earlier;
        await using var mutationTransaction = command.OriginalInvoiceId is null && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : null;
        if (command.OriginalInvoiceId is null)
        {
            if (!await InvoiceOrderMutationLock.AcquireAsync(db, tenantId, command.OrderId, cancellationToken))
                return ServiceResult<InvoiceDetailView>.Fail("ORDER_NOT_FOUND", "Sipariş bulunamadı.", 404);
            if (await ReplayAsync(tenantId, command, idempotencyKey, cancellationToken) is { } drafted)
            {
                if (mutationTransaction is not null) await mutationTransaction.CommitAsync(cancellationToken);
                return drafted;
            }
            if (await db.ManualOrderInvoiceDocuments.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.OrderId == command.OrderId && x.Status == "ACTIVE", cancellationToken))
                return ServiceResult<InvoiceDetailView>.Fail("MANUAL_INVOICE_DOCUMENT_ALREADY_EXISTS", "Bu sipariş için manuel fatura belgesi zaten kayıtlı. İkinci mali fatura oluşturulamaz; mevcut belgeyi platforma iletin.", 409);
            var duplicateCount = await db.Invoices.AsNoTracking().CountAsync(x => x.TenantId == tenantId
                && x.OrderId == command.OrderId && x.OriginalInvoiceId == null && x.SequencePurpose == "SALE", cancellationToken);
            if (duplicateCount > 0)
                return ServiceResult<InvoiceDetailView>.Fail("INVOICE_ALREADY_EXISTS", duplicateCount == 1
                    ? "Bu sipariş için mali satış faturası zaten kayıtlı; ikinci fatura oluşturulamaz."
                    : "Bu siparişte birden fazla eski mali fatura kaydı var. Kayıtlar korunuyor ve yeni kesim inceleme tamamlanana kadar kapalı.", 409);
        }
        var subject = await LoadDraftSubjectAsync(tenantId, command, cancellationToken);
        if (!subject.Succeeded) return Relay(subject);
        var (order, selectedPackage, wholeSale, provider, orderConnection, activePackagesForOrder) = subject.Value;
        var issue = await DraftInvoiceTypeAsync(tenantId, command, order, selectedPackage, provider, orderConnection, activePackagesForOrder, redraft, cancellationToken);
        if (!issue.Succeeded) return Relay(issue);
        var invoiceType = issue.Value!;
        var profile = await lineResolver.ProviderManagedProfile(tenantId, provider.Id, cancellationToken);
        var policy = await lineResolver.ManualPackagePolicy(tenantId, provider.Id, cancellationToken);
        if (command.OriginalInvoiceId is { } originalId && !await db.Invoices.AnyAsync(x => x.TenantId == tenantId && x.Id == originalId, cancellationToken))
            return InvoicingResults.Invalid<InvoiceDetailView>("originalInvoiceId", "Orijinal fatura bulunamadı.");

        var sale = await LoadDraftLinesAsync(tenantId, command, order, wholeSale, orderConnection.PlatformCode, activePackagesForOrder, cancellationToken);
        if (!sale.Succeeded) return Relay(sale);
        var (orderLines, packageQuantities, allOrderLines, choice, noInvoiceDueAcknowledged, vatRates, vatRateChoicesJson) = sale.Value;
        var now = timeProvider.GetUtcNow(); var invoice = new Invoice
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            OrderId = order.Id,
            PackageId = command.OriginalInvoiceId is null ? null : command.PackageId,
            OrderFiscalGuarded = command.OriginalInvoiceId is null,
            ProviderConnectionId = provider.Id,
            LegalEntityProfileId = profile.Id,
            InvoicePolicyId = policy.Id,
            InvoiceType = invoiceType,
            SequencePurpose = command.OriginalInvoiceId is null ? "SALE" : "ADJUSTMENT",
            Currency = order.Currency,
            Note = string.Empty,
            IncludeInternetSalesInfo = command.IncludeInternetSalesInfo,
            DueAt = InvoiceWorkspaceLabels.InvoiceIssueDueAt(activePackagesForOrder.Select(item => (item.Status, item.StatusOccurredAt))),
            IdempotencyKey = idempotencyKey,
            OriginalInvoiceId = command.OriginalInvoiceId,
            Status = InvoiceStatus.Draft,
            NoInvoiceDueAcknowledgedAt = noInvoiceDueAcknowledged ? now : null,
            VatRateChoicesJson = vatRateChoicesJson,
            RemovedUnitChoicesJson = InvoiceRemovedUnitChoicePolicy.Write(choice.Asked),
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        };
        var calculated = await DraftAmountsAsync(tenantId, command, orderLines, packageQuantities, choice, vatRates, cancellationToken);
        if (!calculated.Succeeded) return Relay(calculated);
        var amounts = calculated.Value;
        var lines = InvoiceLineArrangement.Computed(amounts!.Lines, allOrderLines).Select((line, index) => new InvoiceLine
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            InvoiceId = invoice.Id,
            OrderLineId = line.OrderLineId,
            LineSequence = index + 1,
            DescriptionSnapshot = line.Description,
            SkuSnapshot = line.Sku,
            UnitSnapshot = "ADET",
            Quantity = line.Quantity,
            UnitPrice = line.UnitPrice,
            DiscountAmount = line.DiscountAmount,
            VatRate = line.VatRate,
            VatAmount = line.VatAmount,
            LineTotal = line.PayableAmount
        }).ToList();
        invoice.TaxExclusiveTotal = amounts.TaxExclusiveTotal;
        invoice.DiscountTotal = amounts.DiscountTotal;
        invoice.TaxTotal = amounts.TaxTotal;
        invoice.PayableTotal = amounts.PayableTotal;
        invoice.Note = InvoiceAmounts.TurkishInvoiceNote(invoice.PayableTotal);
        db.Invoices.Add(invoice); db.InvoiceLines.AddRange(lines);
        var receiverJson = JsonSerializer.Serialize(new
        {
            order.OrderNumber,
            order.OrderedAt,
            order.CustomerSnapshotJson,
            order.InvoiceAddressSnapshotJson,
            order.ShipmentAddressSnapshotJson,
            FiscalDeliveryPackage = selectedPackage is null ? null : new InvoiceFiscalDeliveryPackageSnapshot(
                selectedPackage.ExternalPackageId,
                selectedPackage.CargoProviderExternalId,
                await InvoiceDeliveryPolicies.FiscalSentAtAsync(db, tenantId, selectedPackage.Id, selectedPackage.StatusOccurredAt, cancellationToken))
        });
        db.InvoicePartySnapshots.Add(Snapshot(invoice, "RECEIVER", receiverJson, now));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException postgres
            && postgres.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation
            && postgres.ConstraintName == "IX_invoices_TenantId_OrderId_ActiveSaleFiscal")
        {
            db.ChangeTracker.Clear();
            return ServiceResult<InvoiceDetailView>.Fail("INVOICE_ALREADY_EXISTS",
                "Bu sipariş için eşzamanlı bir mali fatura işlemi oluştu. Kayıt korunuyor; güncel durumu yenileyin ve yeni fatura oluşturmayın.", 409);
        }
        catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException postgres
            && postgres.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation
            && postgres.ConstraintName == "IX_invoices_TenantId_IdempotencyKey")
        {
            // Two requests of one order wait for each other at the order lock, so the draft that took the key meanwhile is another order's.
            db.ChangeTracker.Clear();
            return KeyReused();
        }
        if (mutationTransaction is not null) await mutationTransaction.CommitAsync(cancellationToken);
        return await GetAsync(tenantId, invoice.Id, cancellationToken);
    }

    // The draft a key already made answers its repeat, but only for the order it was drafted for: before, any invoice under the key was
    // the answer, another order's too. Null when the key is new.
    private async Task<ServiceResult<InvoiceDetailView>?> ReplayAsync(Guid tenantId, CreateInvoiceCommand command, string idempotencyKey, CancellationToken cancellationToken)
    {
        var existing = await db.Invoices.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.IdempotencyKey == idempotencyKey, cancellationToken);
        if (existing is null) return null;
        return existing.OrderId == command.OrderId ? await GetAsync(tenantId, existing.Id, cancellationToken) : KeyReused();
    }

    private static ServiceResult<InvoiceDetailView> KeyReused() =>
        ServiceResult<InvoiceDetailView>.Fail("IDEMPOTENCY_KEY_REUSED", "Bu istek anahtarı başka bir siparişin faturası için kullanılmış; fatura taslağı oluşturulmadı. Sayfayı yenileyip yeniden deneyin.", 409);

    // A stage's refusal as the draft's answer: the same error, unchanged.
    private static ServiceResult<InvoiceDetailView> Relay<T>(ServiceResult<T> refused) => new(null, refused.Error);

    // The order, the selected package of it, whether the order is drafted as its whole sale, the two connections and the
    // order's live packages; the status rules that close a new sale invoice.
    private async Task<ServiceResult<DraftSubject>> LoadDraftSubjectAsync(Guid tenantId, CreateInvoiceCommand command, CancellationToken cancellationToken)
    {
        var order = await db.Orders.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == command.OrderId, cancellationToken);
        if (order is null) return InvoicingResults.Invalid<DraftSubject>("orderId", "Sipariş bulunamadı.");
        ShipmentPackage? selectedPackage = null;
        if (command.PackageId is { } packageId)
        {
            selectedPackage = await db.ShipmentPackages.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == packageId && x.OrderId == command.OrderId, cancellationToken);
            if (selectedPackage is null) return InvoicingResults.Invalid<DraftSubject>("packageId", "Paket siparişe ait değil.");
        }
        // Owner, 1 Dec 2026 evening (InvoiceNoInvoiceDuePolicy): an order whose every line was cancelled (cancelled, no current
        // package left, or every line's quantity cancelled) is drafted only with his "Yine de Kes" on the request, and then
        // for the whole original sale (InvoiceSaleReturns.WholeSaleLines, the order's own totals).
        var wholeSale = command.OriginalInvoiceId is null
            && (!DashboardMetricPolicy.IsInvoiceEligibleOrder(order.DerivedStatus) || await workspaceReader.NoInvoiceDueCancelledAsync(tenantId, order.Id, cancellationToken));
        // Owner, 23 Dec 2026: with every package cancelled there is no invoice at all, acknowledged or not.
        if (wholeSale && await InvoiceNoInvoiceDueReader.EveryPackageCancelledAsync(db, tenantId, order.Id, cancellationToken))
            return InvoicingResults.Refuse<DraftSubject>(InvoiceIssuePolicy.OrderCancelledForGood);
        if (wholeSale && !command.AcknowledgeNoInvoiceDue)
            return InvoicingResults.Refuse<DraftSubject>(InvoiceIssuePolicy.OrderFullyCancelled);
        if (command.OriginalInvoiceId is null && !wholeSale && selectedPackage is not null && !DashboardMetricPolicy.IsInvoiceEligiblePackage(selectedPackage.Status))
            return ServiceResult<DraftSubject>.Fail("INVOICE_PACKAGE_NOT_ELIGIBLE", "İptal edilmiş sipariş/paket için satış faturası oluşturulamaz.", 422);
        // D6: an adjustment of an existing invoice stays possible; a new sale invoice is refused.
        if (command.OriginalInvoiceId is null && !wholeSale
            && (DashboardMetricPolicy.IsSaleInvoiceBlockedOrder(order.DerivedStatus)
                || selectedPackage is not null && DashboardMetricPolicy.IsSaleInvoiceBlockedPackage(selectedPackage.Status)))
            return ServiceResult<DraftSubject>.Fail(DashboardMetricPolicy.SaleInvoiceStatusBlockedCode, InvoiceWorkspaceLabels.SaleInvoiceStatusBlockedMessage, 422);
        var provider = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == command.ProviderConnectionId && x.PlatformCode == "TRENDYOL_EFATURAM", cancellationToken);
        if (provider is null) return InvoicingResults.Invalid<DraftSubject>("billing", "Aktif fatura bağlantısı bulunamadı.");
        var orderConnection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == order.ConnectionId, cancellationToken);
        if (orderConnection is null) return InvoicingResults.Invalid<DraftSubject>("billing", "Siparişin pazaryeri bağlantısı bulunamadı.");
        var orderPlatform = orderConnection.PlatformCode;
        // D5: a package superseded by a resent or split one is history, not a live package; the same current-package
        // rule as the order screens and the dashboard keeps it out of the invoice totals and allocations.
        var activePackagesForOrder = await MarketplaceSalesService.CurrentShipmentPackages(db)
            .Where(x => x.TenantId == tenantId && x.OrderId == order.Id && (wholeSale || x.Status != ShipmentPackageStatus.Cancelled))
            .ToListAsync(cancellationToken);
        if (command.OriginalInvoiceId is null && !wholeSale && activePackagesForOrder.Any(item => DashboardMetricPolicy.IsSaleInvoiceBlockedPackage(item.Status)))
            return ServiceResult<DraftSubject>.Fail(DashboardMetricPolicy.SaleInvoiceStatusBlockedCode, InvoiceWorkspaceLabels.SaleInvoiceStatusBlockedMessage, 422);
        // A package with a product line that could not be read: its lines and amounts are incomplete, so no sale invoice.
        if (command.OriginalInvoiceId is null && activePackagesForOrder.Any(item => item.UnreadableLineCount > 0))
            return InvoicingResults.Refuse<DraftSubject>(InvoiceIssuePolicy.OrderLineUnreadableFor(orderPlatform));
        return ServiceResult<DraftSubject>.Ok((order, selectedPackage, wholeSale, provider, orderConnection, activePackagesForOrder));
    }

    // The invoice type the recipient gets, and what else closes a new invoice: the issue policy, the e-Archive delivery
    // package, a package of another connection, an invoice the marketplace already holds, the connection's switch.
    private async Task<ServiceResult<string>> DraftInvoiceTypeAsync(Guid tenantId, CreateInvoiceCommand command, Order order, ShipmentPackage? selectedPackage,
        PlatformConnection provider, PlatformConnection orderConnection, List<ShipmentPackage> activePackagesForOrder, bool redraft, CancellationToken cancellationToken)
    {
        var orderPlatform = orderConnection.PlatformCode;
        var recipient = await EInvoiceRecipientResolver.ResolveAsync(invoiceProvider,
            new AdapterContext(tenantId, provider.Id, "invoice-draft", $"invoice-draft:{order.Id:N}", timeProvider.GetUtcNow().AddMinutes(1)),
            orderPlatform, order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, fresh: false, cancellationToken);
        var invoiceType = recipient.InvoiceType;
        if (InvoiceIssuePolicy.Refusal(invoiceType, order.Currency, MicroExportRule.Classify(orderPlatform, order.StoreFrontCode, order.CustomerSnapshotJson), recipient) is { } refusal)
            return InvoicingResults.Refuse<string>(refusal);
        if (command.OriginalInvoiceId is null && invoiceType == "EARSIVFATURA")
        {
            if (!InvoiceDeliveryPolicies.IsValidFiscalDeliveryPackage(selectedPackage is null ? null : new(
                    selectedPackage.ExternalPackageId,
                    selectedPackage.CargoProviderExternalId,
                    selectedPackage.StatusOccurredAt)))
                return ServiceResult<string>.Fail("INVOICE_DELIVERY_PACKAGE_REQUIRED", "E-Arşiv için gönderim tarihi ve E-Faturam kataloğunda doğrulanmış kargo firması gerekli. Sipariş paketini yeniden eşitleyin.", 422);
        }
        if (command.OriginalInvoiceId is null && activePackagesForOrder.Any(item => item.ConnectionId != order.ConnectionId))
            return ServiceResult<string>.Fail("INVOICE_PACKAGE_CONNECTION_MISMATCH", "Sipariş paketleri farklı pazaryeri bağlantılarına bağlı; yeni mali fatura kesilmedi.", 409);
        // A package the seller reopened after a cancelled invoice (n11, Pazarama, PTT AVM) holds no invoice any more.
        var reopenedPackageIds = await MarketplaceInvoiceReopen.ReopenedPackageIdsAsync(db, tenantId, activePackagesForOrder.Select(item => item.Id).ToArray(), cancellationToken);
        if (command.OriginalInvoiceId is null && activePackagesForOrder.Any(item => item.MarketplaceInvoiceStatus is MarketplaceInvoiceStatus.Invoiced or MarketplaceInvoiceStatus.Received
                && !MarketplaceInvoiceReopen.Overrides(item, reopenedPackageIds)))
            return ServiceResult<string>.Fail("MARKETPLACE_INVOICE_ALREADY_PRESENT", "Pazaryerinde fatura bulundu veya işleniyor. Yeni mali fatura kesimi kapatıldı.", 409);
        // A hand-set "Faturası yüklendi" is the seller's word that the marketplace already holds an invoice (Pazarama,
        // n11 and PTT AVM cannot show a seller-panel upload): no second fiscal invoice, whichever the platform.
        if (command.OriginalInvoiceId is null && activePackagesForOrder.Any(item => MarketplaceInvoiceStatePolicy.IsManuallyUploaded(item.ManualInvoiceStatus)))
            return ServiceResult<string>.Fail("MARKETPLACE_INVOICE_ALREADY_PRESENT", "Sipariş fatura yüklendi olarak işaretlenmiş. Yeni mali fatura kesimi kapatıldı; önce fatura durumunu değiştirin.", 409);
        if (ActiveIntegrationScope.IsMarketplace(orderPlatform) && !MarketplaceInvoiceCreationPolicy.IsEnabled(orderPlatform, orderConnection.SettingsJson))
            return ServiceResult<string>.Fail(MarketplaceInvoiceCreationPolicy.DisabledErrorCode, MarketplaceInvoiceCreationPolicy.DisabledMessage, 422);
        // redraft: a refused draft set aside and drafted again in one approval is a retry of an invoice that exists, not a new one.
        if (command.OriginalInvoiceId is null && !redraft && MarketplaceInvoiceCreationPolicy.PanelInvoices(orderPlatform, orderConnection.SettingsJson) == false)
            return ServiceResult<string>.Fail(MarketplaceInvoiceCreationPolicy.PanelInvoicesOffCode, MarketplaceInvoiceCreationPolicy.PanelInvoicesOffMessage, 422);
        return ServiceResult<string>.Ok(invoiceType);
    }

    // The order lines the invoice covers, the units returned from them and the VAT rate of each invoiced line.
    private async Task<ServiceResult<DraftLines>> LoadDraftLinesAsync(Guid tenantId, CreateInvoiceCommand command, Order order, bool wholeSale, string orderPlatform,
        List<ShipmentPackage> activePackagesForOrder, CancellationToken cancellationToken)
    {
        var orderLines = await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.OrderId == order.Id).OrderBy(x => x.Id).ToListAsync(cancellationToken);
        if (orderLines.Count == 0) return InvoicingResults.Invalid<DraftLines>("orderId", "Fatura taslağı için sipariş satırı gerekir.");
        Dictionary<Guid, decimal>? packageQuantities = null;
        if (command.OriginalInvoiceId is not null && command.PackageId is { } selectedPackageId)
        {
            var activePackageIds = await MarketplaceSalesService.CurrentShipmentPackages(db)
                .Where(x => x.TenantId == tenantId && x.OrderId == order.Id && x.Status != ShipmentPackageStatus.Cancelled)
                .Select(x => x.Id).ToListAsync(cancellationToken);
            var allPackageAllocations = await db.PackageLineAllocations.AsNoTracking()
                .Where(x => x.TenantId == tenantId && activePackageIds.Contains(x.PackageId)).ToListAsync(cancellationToken);
            if (!InvoiceLineResolver.TryResolvePackageInvoiceLines(orderLines, allPackageAllocations, selectedPackageId, activePackageIds.Count,
                    out orderLines, out packageQuantities, out var allocationError))
                return ServiceResult<DraftLines>.Fail("INVOICE_PACKAGE_LINE_ALLOCATION_INVALID", allocationError!, 422);
        }
        else if (wholeSale) orderLines = InvoiceSaleReturns.WholeSaleLines(orderLines).ToList();
        else
        {
            var allocations = await db.PackageLineAllocations.AsNoTracking()
                .Where(x => x.TenantId == tenantId && activePackagesForOrder.Select(item => item.Id).Contains(x.PackageId)).ToListAsync(cancellationToken);
            if (!InvoiceLineResolver.TryResolveWholeOrderInvoiceLines(orderLines, allocations, activePackagesForOrder.Select(item => item.Id).ToArray(), out orderLines, out var allocationError))
                return ServiceResult<DraftLines>.Fail("INVOICE_PACKAGE_LINE_ALLOCATION_INVALID", allocationError!, 422);
        }
        // In id order like orderLines: the discount's remainder and the rounding kuruş go by a line's place (InvoiceAmounts.TryCalculatePackage).
        var allOrderLines = await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.OrderId == order.Id).OrderBy(x => x.Id).ToListAsync(cancellationToken);
        // Owner's rule of 6 Nov 2026: returned units stay off a sale invoice. An order whose every unit came back gets
        // none; a partly returned one is invoiced for the units kept (InvoiceSaleReturns) and those he includes (27 Dec 2026).
        // Owner's rule of 1 Dec 2026: such an order is drafted only with his "Yine de Kes" on the request
        // (AcknowledgeNoInvoiceDue), and then for the whole sale; the acknowledgement stays on the invoice.
        IReadOnlyDictionary<Guid, decimal> returnedUnits = new Dictionary<Guid, decimal>();
        var noInvoiceDueAcknowledged = wholeSale;
        if (command.OriginalInvoiceId is null && !wholeSale)
        {
            returnedUnits = await InvoiceSaleReturns.ReturnedUnitsAsync(db, tenantId, order.Id, cancellationToken);
            if (InvoiceSaleReturnPolicy.Classify(InvoiceSaleReturns.Units(orderLines, returnedUnits)) == InvoiceSaleReturnScope.Full)
            {
                if (!command.AcknowledgeNoInvoiceDue) return InvoicingResults.Refuse<DraftLines>(InvoiceIssuePolicy.OrderFullyReturned);
                noInvoiceDueAcknowledged = true;
                returnedUnits = new Dictionary<Guid, decimal>();
            }
        }
        var resolvedTotals = InvoiceAmounts.ResolveOrderTotals(
            order.NetAmount,
            order.GrossAmount,
            order.DiscountAmount,
            activePackagesForOrder.Select(item => new InvoicePackageTotalSource(item.NetAmount, item.GrossAmount, item.DiscountAmount)).ToArray());
        // Owner, 1 Dec 2026: cancelled units are left out of the amount too; the whole sale of a cancelled order and an adjustment
        // keep the totals as they are.
        var choice = wholeSale || command.OriginalInvoiceId is not null ? InvoiceSaleChoice.Whole(orderLines, resolvedTotals)
            : await InvoiceSaleChoice.ResolveAsync(db, order, allOrderLines, orderLines, returnedUnits, resolvedTotals, command.RemovedUnitChoices, ask: !noInvoiceDueAcknowledged, cancellationToken);
        if (!InvoiceRemovedUnitChoicePolicy.Takes(command.RemovedUnitChoices, choice.Asked))
            return InvoicingResults.Refuse<DraftLines>(InvoicePreIssueCheck.Changed(InvoiceRemovedUnitChoicePolicy.ChangedDetail));
        var invoicedLines = packageQuantities is not null ? orderLines : choice.Refusal is null ? choice.Basis!.KeptLines : new InvoiceSaleBasis(orderLines, returnedUnits, resolvedTotals).KeptLines;
        // A line the marketplace reported no VAT rate for takes its product card's rate; with neither, nothing is issued. One it
        // reported another rate for than the panel holds takes the owner's pick on the request, and nothing is issued without it.
        var lineVatRates = await InvoiceLineVatRates.ResolveAsync(db, tenantId, orderPlatform, order.ConnectionId, invoicedLines, cancellationToken, command.VatRateChoices);
        if (!InvoiceLineVatRates.TryApply(invoicedLines, lineVatRates, out var vatRates))
            return InvoicingResults.Refuse<DraftLines>(lineVatRates.Refusal(orderPlatform)!);
        if (!lineVatRates.Takes(command.VatRateChoices))
            return InvoicingResults.Refuse<DraftLines>(InvoiceIssuePolicy.LineVatRateConflictFor(orderPlatform));
        return ServiceResult<DraftLines>.Ok((orderLines, packageQuantities, allOrderLines, choice, noInvoiceDueAcknowledged, vatRates, InvoiceVatRateConflictPolicy.Write(lineVatRates.Conflicts)));
    }

    // The totals the invoice carries and its lines calculated against them; a total that cannot be verified refuses the draft.
    private async Task<ServiceResult<InvoicePackageCalculation>> DraftAmountsAsync(Guid tenantId, CreateInvoiceCommand command, List<OrderLine> orderLines,
        Dictionary<Guid, decimal>? packageQuantities, InvoiceSaleChoice choice, IReadOnlyDictionary<Guid, decimal> vatRates, CancellationToken cancellationToken)
    {
        // Never a guessed amount (review 1 Dec 2026): removed units and a discount no line explains refuse the draft.
        if (choice.Refusal is { } unclear) return InvoicingResults.Refuse<InvoicePackageCalculation>(unclear);
        var orderTotals = choice.Basis!.Totals;
        var remotePayable = orderTotals.PayableAmount;
        var packageGrossAmount = orderTotals.GrossAmount;
        var packageDiscountAmount = orderTotals.DiscountAmount;
        if (command.OriginalInvoiceId is not null && command.PackageId is { } billedPackageId)
        {
            var billedPackage = await db.ShipmentPackages.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == billedPackageId).Select(x => new { x.GrossAmount, x.DiscountAmount, x.NetAmount, x.OrderId }).SingleAsync(cancellationToken);
            if (billedPackage.NetAmount > 0) remotePayable = billedPackage.NetAmount;
            packageGrossAmount = billedPackage.GrossAmount;
            packageDiscountAmount = billedPackage.DiscountAmount;
            // B14A-07 (audit 6 Dec 2026): a "provider is not SHOPIFY" exception stood here and below. The provider is always
            // the E-Faturam connection (read above), so it never applied: an amount that is not positive refuses the draft
            // on every marketplace, Shopify included, and still does. No invoice is ever drafted for zero.
            if (billedPackage.NetAmount <= 0 && await db.ShipmentPackages.AsNoTracking().CountAsync(x => x.TenantId == tenantId && x.OrderId == billedPackage.OrderId, cancellationToken) != 1)
                return InvoicingResults.Invalid<InvoicePackageCalculation>("packageId", "Paket toplamı henüz Trendyol'dan doğrulanmadı; siparişi yeniden eşitleyin.");
        }
        else if (remotePayable <= 0)
        {
            return InvoicingResults.Invalid<InvoicePackageCalculation>("orderId", "Sipariş toplamı ve paket toplamları doğrulanamadı; mali fatura kesilmeden önce siparişi yeniden eşitleyin.");
        }
        IReadOnlyList<InvoicePackageLineSource> sourceLines;
        if (packageQuantities is null)
        {
            var plan = InvoiceSaleReturns.Plan(choice.Basis.ActiveLines, choice.Basis.Returned, line => vatRates[line.Id], new(packageGrossAmount, packageDiscountAmount, remotePayable));
            sourceLines = plan.Lines;
            (packageGrossAmount, packageDiscountAmount, remotePayable) = (plan.Totals.GrossAmount, plan.Totals.DiscountAmount, plan.Totals.PayableAmount);
        }
        else
        {
            sourceLines = orderLines.Select(line => new InvoicePackageLineSource(line.Id, line.TitleSnapshot, line.Sku,
                packageQuantities.GetValueOrDefault(line.Id), line.UnitPrice, vatRates[line.Id])).ToArray();
        }
        if (!InvoiceAmounts.TryCalculatePackage(sourceLines, packageGrossAmount, packageDiscountAmount, remotePayable, out var amounts, out var calculationError))
            return InvoicingResults.Invalid<InvoicePackageCalculation>("orderId", calculationError ?? "Fatura kalemleri paket tutarıyla uyuşmuyor.");
        return ServiceResult<InvoicePackageCalculation>.Ok(amounts!);
    }

    // The invoice as the drafting and checking steps answer it: only while its store and its E-Faturam connection work.
    public async Task<ServiceResult<InvoiceDetailView>> GetAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id
            && db.Orders.Any(order => order.TenantId == tenantId && order.Id == x.OrderId
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == order.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))
            && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ProviderConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")), cancellationToken);
        return invoice is null ? InvoicingResults.NotFound<InvoiceDetailView>() : await DetailAsync(tenantId, id, invoice, working: true, cancellationToken);
    }

    // The invoice's page: it opens also while the store or E-Faturam is out of use (InvoiceReadableConnections), without any action then.
    public async Task<ServiceResult<InvoiceDetailView>> GetForPageAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        if (invoice is null) return InvoicingResults.NotFound<InvoiceDetailView>();
        var (working, readable) = await InvoiceReadableConnections.OfAsync(db, invoice, cancellationToken);
        return readable ? await DetailAsync(tenantId, id, invoice, working, cancellationToken) : InvoicingResults.NotFound<InvoiceDetailView>();
    }

    private async Task<ServiceResult<InvoiceDetailView>> DetailAsync(Guid tenantId, Guid id, Invoice invoice, bool working, CancellationToken cancellationToken)
    {
        var orderNumber = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == invoice.OrderId).Select(x => x.OrderNumber).SingleAsync(cancellationToken);
        var marketplaceInvoiceNumber = await db.ShipmentPackages.AsNoTracking()
            .Where(x => x.TenantId == tenantId && (invoice.PackageId.HasValue ? x.Id == invoice.PackageId.Value : x.OrderId == invoice.OrderId))
            .OrderByDescending(x => x.StatusOccurredAt)
            .Select(x => x.MarketplaceInvoiceNumber)
            .FirstOrDefaultAsync(cancellationToken);
        var lines = await db.InvoiceLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == id).OrderBy(x => x.LineSequence).Select(x => new InvoiceLineView(x.Id, x.LineSequence, x.DescriptionSnapshot, x.SkuSnapshot, x.UnitSnapshot, x.Quantity, x.UnitPrice, x.DiscountAmount, x.VatRate, x.VatAmount, x.LineTotal)).ToListAsync(cancellationToken);
        var documents = await db.InvoiceDocuments.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == id).OrderBy(x => x.CreatedAt).Select(x => new InvoiceDocumentView(x.Id, x.DocumentType, x.Sha256, x.CreatedAt)).ToListAsync(cancellationToken);
        var sent = await db.InvoiceSubmissionAttempts.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == id).OrderBy(x => x.AttemptNumber).Select(x => new { x.AttemptNumber, x.Outcome, x.ErrorCode, x.StartedAt, x.CompletedAt, x.ExternalReference }).ToListAsync(cancellationToken);
        var beingRead = InvoiceSubmissionOutcomePolicy.IsBeingRead(invoice.Status, invoice.LastErrorCode, sent.LastOrDefault()?.ExternalReference);
        var attempts = sent.Select(x => new InvoiceAttemptView(x.AttemptNumber, x.Outcome, InvoiceSubmissionOutcomePolicy.ShownAttemptCode(x.ErrorCode, x.ExternalReference, beingRead), x.StartedAt, x.CompletedAt)).ToList();
        var deliveries = await db.MarketplaceDeliveries.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == id).OrderBy(x => x.AttemptNumber).Select(x => new MarketplaceDeliveryView(x.Id, x.DeliveryType, x.Status, x.ExternalReference, x.ErrorCode, x.CreatedAt)).ToListAsync(cancellationToken);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == invoice.ProviderConnectionId, cancellationToken);
        return ServiceResult<InvoiceDetailView>.Ok(new(invoice.Id, invoice.OrderId, orderNumber, invoice.PackageId, invoice.ProviderConnectionId, invoice.InvoiceType, invoice.SequencePurpose, Status(invoice.Status), invoice.Currency, invoice.TaxExclusiveTotal, invoice.DiscountTotal, invoice.TaxTotal, invoice.PayableTotal, invoice.Note, InvoiceWorkspaceLabels.DetailInvoiceNumber(invoice.InvoiceNumber, marketplaceInvoiceNumber), invoice.EttnUuid, invoice.DueAt, invoice.IssuedAt, beingRead ? InvoiceSubmissionOutcomePolicy.OutcomeBeingReadCode : invoice.LastErrorCode, lines, documents, attempts, deliveries, working ? await jobCommands.AllowedActions(invoice, connection, cancellationToken) : [], invoice.Version, connection is null || IntegrationRuntimePolicy.RequiresSensitiveConfirmation(connection), await linkRevocation.LinkRevocationViewsAsync(invoice, cancellationToken), working ? await jobCommands.DeliveryRetryViewAsync(invoice, cancellationToken) : null,
            (await InvoiceAdjustmentTracking.ReturnDocumentNotesAsync(db, tenantId, [invoice.Id], cancellationToken)).GetValueOrDefault(invoice.Id))
        { IssuedAtProvider = !string.IsNullOrWhiteSpace(invoice.ExternalReference) });
    }

    public async Task<ServiceResult<InvoiceDetailView>> ValidateAsync(Guid tenantId, Guid id, long expectedVersion, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        if (invoice is null) return InvoicingResults.NotFound<InvoiceDetailView>(); if (invoice.Version != expectedVersion) return InvoicingResults.Precondition<InvoiceDetailView>(invoice.Version);
        if (await jobCommands.IsShopifyManualInvoiceAsync(tenantId, invoice, cancellationToken))
            return ServiceResult<InvoiceDetailView>.Fail("SHOPIFY_MANUAL_INVOICE_ONLY", "Shopify belge kayıtları mali taslak olarak doğrulanamaz; panelde yalnızca yüklenen belge ve manuel durum izlenir.", 422);
        if (!InvoiceStateMachine.CanTransition(invoice.Status, InvoiceStatus.Validating)) return ServiceResult<InvoiceDetailView>.Fail("INVOICE_STATE_INVALID", "Fatura mevcut durumdan doğrulanamaz.", 409);
        InvoiceStatusTransition.SetStatus(invoice, InvoiceStatus.Validating); invoice.BumpVersion(); invoice.UpdatedAt = timeProvider.GetUtcNow();
        var issueRefusal = invoice.OriginalInvoiceId is not null
            ? InvoiceIssuePolicy.AdjustmentFlowUnavailable
            : await lineResolver.SaleIssueRefusalAsync(tenantId, invoice, cancellationToken);
        if (issueRefusal is not null)
        {
            // The draft keeps the reason so the workspace shows it; nothing reaches the provider.
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.ValidationFailed, issueRefusal.Code); invoice.BumpVersion(); invoice.UpdatedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
            return InvoicingResults.Refuse<InvoiceDetailView>(issueRefusal);
        }
        var policy = await db.InvoicePolicies.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Id == invoice.InvoicePolicyId, cancellationToken);
        var lines = await db.InvoiceLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == id).ToListAsync(cancellationToken);
        var failures = new List<string>();
        if (lines.Count == 0 || lines.Any(x => x.Quantity <= 0 || x.LineTotal < 0)) failures.Add("INVOICE_LINES_INVALID");
        if (lines.Sum(x => x.LineTotal) != invoice.PayableTotal || invoice.TaxExclusiveTotal + invoice.TaxTotal != invoice.PayableTotal) failures.Add("INVOICE_TOTAL_MISMATCH");
        // A 0 TL line (a gift, owner 23 Dec 2026) carries no VAT whatever its rate; any other line with a rate must.
        if (lines.Any(x => x.UnitSnapshot == "UNSPECIFIED" || x.VatRate != 0 && (x.LineTotal == 0 ? x.VatAmount != 0 : x.VatAmount <= 0))) failures.Add("FISCAL_CALCULATION_AUTHORITY_REQUIRED");
        // D10: a 0% line carries no VAT, not even a rounding kuruş.
        if (lines.Any(x => x.VatRate == 0 && x.VatAmount != 0)) failures.Add("INVOICE_ZERO_RATE_VAT_INVALID");
        // A line whose VAT rate the marketplace did not report must not be issued at an inferred rate or at 0%: only at
        // its product card's rate (InvoiceLineVatRates), and only when the draft carries exactly that rate. One whose reported
        // rate is not the panel's only at the owner's pick kept on the invoice, while it was made between today's rates.
        var sourceLineIds = lines.Where(x => x.OrderLineId != null).Select(x => x.OrderLineId!.Value).ToList();
        var source = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == invoice.OrderId)
            .Join(db.PlatformConnections.AsNoTracking(), x => new { x.TenantId, x.ConnectionId }, x => new { x.TenantId, ConnectionId = x.Id }, (order, connection) => new { connection.PlatformCode, order.ConnectionId })
            .SingleOrDefaultAsync(cancellationToken);
        if (sourceLineIds.Count > 0 && source is not null)
        {
            var sourceLines = await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && sourceLineIds.Contains(x.Id)).ToListAsync(cancellationToken);
            var unreported = sourceLines.Where(x => InvoiceIssuePolicy.IsLineVatRateUnknown(source.PlatformCode, x.SourceSnapshotJson)).Select(x => x.Id).ToHashSet();
            var resolvedRates = await InvoiceLineVatRates.ResolveAsync(db, tenantId, source.PlatformCode, source.ConnectionId, sourceLines, cancellationToken,
                InvoiceVatRateConflictPolicy.Read(invoice.VatRateChoicesJson));
            var asked = resolvedRates.Conflicts.Select(conflict => conflict.OrderLineId).ToHashSet();
            bool OffRate(InvoiceLine line, HashSet<Guid> among) => line.OrderLineId is { } orderLineId && among.Contains(orderLineId) && resolvedRates[orderLineId] != line.VatRate;
            if (lines.Any(line => OffRate(line, asked))) failures.Insert(0, InvoiceIssuePolicy.LineVatRateConflictCode);
            if (lines.Any(line => OffRate(line, unreported))) failures.Insert(0, InvoiceIssuePolicy.LineVatRateUnknownCode);
        }
        if (invoice.Note != InvoiceAmounts.TurkishInvoiceNote(invoice.PayableTotal)) failures.Add("INVOICE_NOTE_MISMATCH");
        var providerConnection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == invoice.ProviderConnectionId, cancellationToken);
        if (providerConnection is null) failures.Add("ACTIVE_CONNECTION_REQUIRED");
        else if (!IntegrationRuntimePolicy.IsStage(providerConnection)
            && (InvoiceBillingRules.Unapproved(policy.RoundingRule) || InvoiceBillingRules.Unapproved(policy.DueRule) || InvoiceBillingRules.Unapproved(policy.AdjustmentRule))) failures.Add("FISCAL_POLICY_UNAPPROVED");
        if (invoice.InvoiceType is not ("TEMELFATURA" or "EARSIVFATURA")) failures.Add("INVOICE_TYPE_INVALID");
        InvoiceFiscalDeliveryPackageSnapshot? deliveryPackage = null;
        var receiverSnapshot = await db.InvoicePartySnapshots.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.Role == "RECEIVER", cancellationToken);
        if (receiverSnapshot is not null)
        {
            try
            {
                using var snapshot = JsonDocument.Parse(partyProtector.Unprotect(receiverSnapshot.ProtectedContent));
                deliveryPackage = InvoiceDeliveryPolicies.ReadFiscalDeliveryPackage(snapshot.RootElement);
                // The identifier checked here is the one the provider payload will carry.
                var receiverCustomer = InvoiceDeliveryPolicies.SnapshotString(snapshot.RootElement, "CustomerSnapshotJson");
                var receiverAddress = InvoiceDeliveryPolicies.SnapshotString(snapshot.RootElement, "InvoiceAddressSnapshotJson");
                if (InvoiceDeliveryPolicies.RecipientIdentityRefusal(invoice.InvoiceType, receiverCustomer, receiverAddress) is { } recipientRefusal)
                    failures.Add(recipientRefusal.Code);
                else if (!InvoiceDeliveryPolicies.RecipientTaxIdentityIsValid(invoice.InvoiceType, receiverCustomer, receiverAddress))
                    failures.Add(InvoiceIssuePolicy.RecipientTaxIdInvalidCode);
            }
            catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or JsonException)
            {
                failures.Add("INVOICE_PARTY_SNAPSHOT_INVALID");
            }
        }
        if (invoice.InvoiceType == "EARSIVFATURA")
        {
            // Order-level invoices intentionally keep PackageId null so the
            // order's one-invoice guard and all-package marketplace delivery
            // remain intact. E-Archive delivery data is frozen in the receiver
            // snapshot when the invoice is drafted.
            if (deliveryPackage is null && invoice.PackageId is { } packageId)
            {
                var package = await db.ShipmentPackages.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.Id == packageId)
                    .Select(x => new { x.ExternalPackageId, x.CargoProviderExternalId, x.StatusOccurredAt })
                    .SingleOrDefaultAsync(cancellationToken);
                if (package is not null)
                    deliveryPackage = new(package.ExternalPackageId, package.CargoProviderExternalId,
                        await InvoiceDeliveryPolicies.FiscalSentAtAsync(db, tenantId, packageId, package.StatusOccurredAt, cancellationToken));
            }

            if (deliveryPackage is null)
                failures.Add("EFATURAM_INTERNET_SALE_PACKAGE_REQUIRED");
            // B14A-09: a frozen package without a readable sent date is that, not an unknown carrier.
            else if (deliveryPackage.StatusOccurredAt is null)
                failures.Add(InvoiceDeliveryPolicies.DeliveryPackageSnapshotInvalidCode);
            else if (!InvoiceDeliveryPolicies.IsValidFiscalDeliveryPackage(deliveryPackage))
                failures.Add("EFATURAM_CARRIER_CATALOG_MISS");
        }
        InvoiceStatusTransition.Move(invoice, failures.Count == 0 ? InvoiceStatus.Ready : InvoiceStatus.ValidationFailed, failures.FirstOrDefault()); invoice.BumpVersion(); invoice.UpdatedAt = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return await GetAsync(tenantId, id, cancellationToken);
    }

    private InvoicePartySnapshot Snapshot(Invoice invoice, string role, string content, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = invoice.TenantId,
        InvoiceId = invoice.Id,
        Role = role,
        ProtectedContent = partyProtector.Protect(content),
        ContentHash = InvoiceBillingRules.Hash(content),
        CreatedAt = now
    };

    internal static string Status(InvoiceStatus value) => value.ToString().ToUpperInvariant();
}
