using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingBillingService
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

    // InvoiceNoInvoiceDuePolicy's "cancelled" from the order's lines and packages (its status is checked by the caller).
    private async Task<bool> NoInvoiceDueCancelledAsync(Guid tenantId, Guid orderId, CancellationToken cancellationToken) =>
        (await NoInvoiceDueCancelledOrderIdsAsync(tenantId, [orderId], cancellationToken)).Contains(orderId);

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
            NoInvoiceDueMayBeTemporary: error.Code == InvoiceNoInvoiceDuePolicy.CancelledCode && await SplitChildPendingAsync(tenantId, target.OrderId, cancellationToken));
    }

    // The order holds a package the marketplace reports as a split parent (ShipmentPackageSupersession: Trendyol / n11
    // "UnPacked", stored as Cancelled) that no read package names as its origin yet: the new package of the split is not
    // synced, so "every line cancelled" may only be temporary. Read from the stored statuses only, never inferred.
    private async Task<bool> SplitChildPendingAsync(Guid tenantId, Guid orderId, CancellationToken cancellationToken)
    {
        var packages = await db.ShipmentPackages.AsNoTracking().Where(x => x.TenantId == tenantId && x.OrderId == orderId)
            .Select(x => new { x.ExternalPackageId, x.RawStatus, x.OriginExternalPackageId }).ToListAsync(cancellationToken);
        return packages.Any(parent => ShipmentPackageSupersession.IsSplitParentRawStatus(parent.RawStatus)
            && !packages.Any(child => child.OriginExternalPackageId == parent.ExternalPackageId && child.ExternalPackageId != parent.ExternalPackageId));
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
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            if (!await InvoiceOrderMutationLock.AcquireAsync(db, tenantId, confirmation.OrderId, cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                results.Add(new(confirmation.PackageId, null, null, "BLOCKED", "NONE", "Sipariş bulunamadı."));
                continue;
            }
            var fresh = await BuildWorkspacePreviewAsync(tenantId,
                new(confirmation.OrderId, confirmation.PackageId, confirmation.ProviderConnectionId, confirmation.AcknowledgeNoInvoiceDue), request.IncludeInternetSalesInfo, cancellationToken);
            if (!fresh.Succeeded)
            {
                await transaction.RollbackAsync(cancellationToken);
                results.Add(new(confirmation.PackageId, null, null, "BLOCKED", "NONE", fresh.Error!.Message));
                continue;
            }
            var preview = fresh.Value!;
            if (!FixedDigestEquals(preview.PreviewDigest, confirmation.PreviewDigest))
            {
                await transaction.RollbackAsync(cancellationToken);
                results.Add(new(confirmation.PackageId, preview.ExistingInvoiceId, null, "PREVIEW_STALE", "REFRESH_PREVIEW", "Sipariş veya fatura verileri önizlemeden sonra değişti. Güncel bilgileri yeniden açıp kontrol edin."));
                continue;
            }
            if (!preview.CanConfirm)
            {
                await transaction.RollbackAsync(cancellationToken);
                results.Add(new(confirmation.PackageId, preview.ExistingInvoiceId, null, "BLOCKED", "NONE", preview.BlockedReason ?? "Bu paket için fatura işlemi uygun değil."));
                continue;
            }

            try
            {
                var invoice = preview.ExistingInvoiceId is { } existingId
                    ? await db.Invoices.SingleAsync(item => item.TenantId == tenantId && item.Id == existingId, cancellationToken)
                    : null;
                if (invoice?.Status == InvoiceStatus.Completed)
                {
                    await transaction.CommitAsync(cancellationToken);
                    results.Add(new(confirmation.PackageId, invoice.Id, null, "COMPLETED", "NONE", "Fatura ve pazaryeri iletimi zaten doğrulanmış."));
                    continue;
                }

                var itemKey = $"{idempotencyKey}:order:{confirmation.OrderId:N}";
                if (invoice is not null && InvoiceMarketplaceRetryPolicy.CanRetryDelivery(invoice.Status, invoice.LastErrorCode))
                {
                    var queuedDelivery = await _jobCommands.EnqueueDeliveryAsync(tenantId, invoice.Id, $"{itemKey}:delivery", correlationId, bulk, cancellationToken);
                    if (!queuedDelivery.Succeeded)
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        results.Add(new(confirmation.PackageId, invoice.Id, null, "BLOCKED", "DELIVERY", queuedDelivery.Error!.Message));
                        continue;
                    }
                    await transaction.CommitAsync(cancellationToken);
                    results.Add(new(confirmation.PackageId, invoice.Id, queuedDelivery.Value, "QUEUED", "DELIVERY_ONLY", "Mali fatura mevcut. Yalnızca pazaryeri iletimi kuyruğa alındı."));
                    continue;
                }

                // Checked before the in-progress rule: a submission the provider refused before creating
                // anything sits in Submitting with an error code and is retryable, not in progress.
                Guid? redraftedInvoiceId = null;
                if (invoice is not null && InvoiceDeliveryPolicies.CanRetryPreProviderFailure(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference))
                {
                    // A provider number or ETTN means the provider may hold the invoice: it is reconciled, never sent again.
                    if (!string.IsNullOrWhiteSpace(invoice.EttnUuid) || !string.IsNullOrWhiteSpace(invoice.InvoiceNumber))
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        results.Add(new(confirmation.PackageId, invoice.Id, null, "BLOCKED", "REVIEW", "Faturanın sağlayıcıda numarası veya ETTN'si var; yeniden gönderilmedi. Durumu uzlaştırın."));
                        continue;
                    }

                    // The preview is computed from the order as it is now; the refused draft froze the lines, totals and
                    // receiver of its own day (a line cancelled since, a tax number corrected since). Sent as it is, the
                    // provider would issue what the order no longer says.
                    var (amountsDiffer, receiverDiffers) = await UnsentDraftDriftAsync(tenantId, invoice, preview, cancellationToken);
                    if (amountsDiffer || receiverDiffers)
                    {
                        if (await ProviderRefusedEveryAttemptAsync(tenantId, invoice, cancellationToken))
                        {
                            // Never created at the provider: the draft is set aside and drafted again below from the
                            // order, checked against the preview like any new draft.
                            await RetireUnsentDraftAsync(tenantId, invoice, preview.PayableTotal, correlationId, cancellationToken);
                            redraftedInvoiceId = invoice.Id;
                            invoice = null;
                        }
                        else if (amountsDiffer)
                        {
                            await transaction.RollbackAsync(cancellationToken);
                            results.Add(new(confirmation.PackageId, invoice.Id, null, "BLOCKED", "REVIEW",
                                "Kayıtlı fatura tutarları güncel önizlemeyle eşleşmiyor ve önceki gönderimin sonucu kesin değil; fatura eski tutarla gönderilmedi. Sağlayıcıdaki durumu uzlaştırın."));
                            continue;
                        }
                    }

                    if (invoice is not null)
                    {
                        invoice.IncludeInternetSalesInfo = preview.IncludeInternetSalesInfo;
                        if (preview.NoInvoiceDueAcknowledged) invoice.NoInvoiceDueAcknowledgedAt ??= timeProvider.GetUtcNow();
                        invoice.UpdatedAt = timeProvider.GetUtcNow();
                        invoice.BumpVersion();
                        await db.SaveChangesAsync(cancellationToken);
                        var queuedRetry = await _jobCommands.EnqueueSubmitAsync(tenantId, invoice.Id, invoice.Version, $"{itemKey}:submit-retry", correlationId, bulk, cancellationToken);
                        if (!queuedRetry.Succeeded)
                        {
                            await transaction.RollbackAsync(cancellationToken);
                            results.Add(new(confirmation.PackageId, invoice.Id, null, "BLOCKED", "SUBMIT", queuedRetry.Error!.Message));
                            continue;
                        }
                        await transaction.CommitAsync(cancellationToken);
                        results.Add(new(confirmation.PackageId, invoice.Id, queuedRetry.Value, "QUEUED", "SUBMIT_RETRY", "Sağlayıcıdan kesin ret alınmış mevcut fatura güvenli biçimde tekrar sıraya alındı."));
                        continue;
                    }
                }

                if (invoice is not null && invoice.Status is InvoiceStatus.Submitting or InvoiceStatus.UnknownResult or InvoiceStatus.Submitted or InvoiceStatus.MarketplacePending)
                {
                    await transaction.CommitAsync(cancellationToken);
                    results.Add(new(confirmation.PackageId, invoice.Id, null, "IN_PROGRESS", "WAIT", "Fatura işlemi zaten sürüyor veya sonucu uzlaştırılıyor; yeni mali gönderim yapılmadı."));
                    continue;
                }

                if (invoice is null)
                {
                    // An invoice that was replaced earlier still carries this order's draft key; free it so a new draft can be created.
                    var orderDraftKey = $"invoice-workspace-order:{confirmation.OrderId:N}";
                    var replacedWithKey = await db.Invoices.Where(item => item.TenantId == tenantId && item.IdempotencyKey == orderDraftKey && item.SequencePurpose == "REPLACED").ToListAsync(cancellationToken);
                    foreach (var replaced in replacedWithKey) replaced.IdempotencyKey = $"replaced:{replaced.Id:N}";
                    if (replacedWithKey.Count > 0) await db.SaveChangesAsync(cancellationToken);
                    var created = await CreateDraftAsync(tenantId,
                        new(confirmation.OrderId, confirmation.PackageId, confirmation.ProviderConnectionId, null, preview.IncludeInternetSalesInfo, preview.NoInvoiceDueAcknowledged),
                        $"invoice-workspace-order:{confirmation.OrderId:N}", cancellationToken);
                    if (!created.Succeeded)
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        if (redraftedInvoiceId is not null) db.ChangeTracker.Clear();
                        results.Add(new(confirmation.PackageId, redraftedInvoiceId, null, "BLOCKED", "CREATE", created.Error!.Message));
                        continue;
                    }
                    invoice = await db.Invoices.SingleAsync(item => item.TenantId == tenantId && item.Id == created.Value!.Id, cancellationToken);
                    // The fiscal document must carry exactly the amounts the user just reviewed.
                    if (invoice.TaxExclusiveTotal != preview.TaxExclusiveTotal || invoice.DiscountTotal != preview.DiscountTotal || invoice.TaxTotal != preview.TaxTotal || invoice.PayableTotal != preview.PayableTotal)
                    {
                        await transaction.RollbackAsync(cancellationToken);
                        if (redraftedInvoiceId is not null) db.ChangeTracker.Clear();
                        results.Add(new(confirmation.PackageId, redraftedInvoiceId, null, "BLOCKED", "REFRESH_PREVIEW", "Oluşturulan fatura tutarları önizlemeyle eşleşmedi; fatura kesilmedi. Önizlemeyi yenileyip tekrar deneyin."));
                        continue;
                    }
                }

                // The owner's "Yine de Kes" of this confirmation stays on the invoice: the last check before issuing reads it.
                if (preview.NoInvoiceDueAcknowledged && invoice.NoInvoiceDueAcknowledgedAt is null)
                {
                    invoice.NoInvoiceDueAcknowledgedAt = timeProvider.GetUtcNow();
                    await db.SaveChangesAsync(cancellationToken);
                }

                if (invoice.Status is InvoiceStatus.Draft or InvoiceStatus.ValidationFailed)
                {
                    var validated = await ValidateAsync(tenantId, invoice.Id, invoice.Version, cancellationToken);
                    if (!validated.Succeeded || validated.Value!.Status != InvoiceStatus.Ready.ToString().ToUpperInvariant())
                    {
                        // A redraft that fails validation is undone: the refused draft stays retryable instead of a new one stuck in review.
                        if (redraftedInvoiceId is not null)
                        {
                            await transaction.RollbackAsync(cancellationToken);
                            db.ChangeTracker.Clear();
                        }
                        else await transaction.CommitAsync(cancellationToken);
                        results.Add(new(confirmation.PackageId, redraftedInvoiceId ?? invoice.Id, null, "VALIDATION_FAILED", "REVIEW",
                            validated.Succeeded ? InvoiceIssuePolicy.DescribeValidationCode(validated.Value!.LastErrorCode)
                            : validated.Error!.Message));
                        continue;
                    }
                    invoice = await db.Invoices.SingleAsync(item => item.TenantId == tenantId && item.Id == invoice.Id, cancellationToken);
                }

                var queued = await _jobCommands.EnqueueSubmitAsync(tenantId, invoice.Id, invoice.Version, $"{itemKey}:submit", correlationId, bulk, cancellationToken);
                if (!queued.Succeeded)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    if (redraftedInvoiceId is not null) db.ChangeTracker.Clear();
                    results.Add(new(confirmation.PackageId, redraftedInvoiceId ?? invoice.Id, null, "BLOCKED", "SUBMIT", queued.Error!.Message));
                    continue;
                }
                await transaction.CommitAsync(cancellationToken);
                results.Add(redraftedInvoiceId is null
                    ? new(confirmation.PackageId, invoice.Id, queued.Value, "QUEUED", "CREATE_AND_SUBMIT", "Fatura sağlayıcıya güvenli kuyruğa alındı. Kabul ve PDF hazır olduğunda platform iletimi başlayacak.")
                    : new(confirmation.PackageId, invoice.Id, queued.Value, "QUEUED", "SUBMIT_RETRY", "Sağlayıcıya ulaşmamış fatura güncel siparişten yeniden kuruldu ve önizlemedeki tutarla tekrar sıraya alındı."));
            }
            catch (DbUpdateException)
            {
                await transaction.RollbackAsync(cancellationToken);
                // The failed item's entities are still tracked as Added/Modified; without this the next
                // item's SaveChanges would write them again (and fail, so every remaining item became CONFLICT).
                db.ChangeTracker.Clear();
                results.Add(new(confirmation.PackageId, null, null, "CONFLICT", "REFRESH_PREVIEW", "Bu paket için eşzamanlı bir fatura işlemi oluştu. Güncel durumu yenileyin; tekrar mali fatura oluşturulmadı."));
            }
        }
        return ServiceResult<InvoiceWorkspaceConfirmResult>.Ok(new(results));
    }

    private async Task<ServiceResult<InvoiceWorkspacePreviewItem>> BuildWorkspacePreviewAsync(
        Guid tenantId,
        InvoiceWorkspacePreviewTarget target,
        bool includeInternetSalesInfo,
        CancellationToken cancellationToken)
    {
        var order = await db.Orders.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == target.OrderId, cancellationToken);
        if (order is null) return ServiceResult<InvoiceWorkspacePreviewItem>.Fail("ORDER_NOT_FOUND", "Sipariş bulunamadı.", 404);
        var package = await db.ShipmentPackages.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == target.PackageId && x.OrderId == order.Id, cancellationToken);
        if (package is null) return ServiceResult<InvoiceWorkspacePreviewItem>.Fail("PACKAGE_NOT_FOUND", "Seçilen paket bu siparişe ait değil.", 404);
        // Owner, 1 Dec 2026 evening: an order whose every line was cancelled can be invoiced after the warning; without the
        // acknowledgement on the request it is refused. With it the invoice is the whole original sale (WholeSaleLines).
        var orderCancelled = !DashboardMetricPolicy.IsInvoiceEligibleOrder(order.DerivedStatus) || await NoInvoiceDueCancelledAsync(tenantId, order.Id, cancellationToken);
        if (orderCancelled && !target.AcknowledgeNoInvoiceDue)
            return InvoicingResults.Refuse<InvoiceWorkspacePreviewItem>(InvoiceIssuePolicy.OrderFullyCancelled);
        var wholeSale = orderCancelled;
        if (!wholeSale && !DashboardMetricPolicy.IsInvoiceEligiblePackage(package.Status))
            return ServiceResult<InvoiceWorkspacePreviewItem>.Fail("INVOICE_PACKAGE_NOT_ELIGIBLE", "İptal edilmiş sipariş veya paket için satış faturası oluşturulamaz.", 422);
        if (!wholeSale && (DashboardMetricPolicy.IsSaleInvoiceBlockedOrder(order.DerivedStatus) || DashboardMetricPolicy.IsSaleInvoiceBlockedPackage(package.Status)))
            return ServiceResult<InvoiceWorkspacePreviewItem>.Fail(DashboardMetricPolicy.SaleInvoiceStatusBlockedCode, InvoiceWorkspaceLabels.SaleInvoiceStatusBlockedMessage, 422);
        var marketplace = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == package.ConnectionId, cancellationToken);
        var provider = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == target.ProviderConnectionId, cancellationToken);
        if (marketplace is null || provider is null || provider.PlatformCode != "TRENDYOL_EFATURAM" || provider.Status is not ("ACTIVE" or "VERIFIED"))
            return ServiceResult<InvoiceWorkspacePreviewItem>.Fail("INVOICE_CONNECTION_INVALID", "Aktif E-Faturam sağlayıcısı ve pazaryeri sipariş bağlantısı gerekli.", 422);

        var sourceLines = await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.OrderId == order.Id).OrderBy(x => x.Id).ToListAsync(cancellationToken);
        if (sourceLines.Count == 0) return ServiceResult<InvoiceWorkspacePreviewItem>.Fail("INVOICE_LINES_MISSING", "Fatura önizlemesi için sipariş ürün satırları bulunamadı.", 422);
        // The whole sale of a cancelled order takes every current package (cancelled ones too) for its totals and targets.
        var activePackages = await MarketplaceSalesService.CurrentShipmentPackages(db)
            .Where(x => x.TenantId == tenantId && x.OrderId == order.Id && (wholeSale || x.Status != ShipmentPackageStatus.Cancelled))
            .OrderBy(x => x.Id).ToListAsync(cancellationToken);
        if (activePackages.Count == 0)
            return ServiceResult<InvoiceWorkspacePreviewItem>.Fail("INVOICE_PACKAGE_NOT_ELIGIBLE", "Siparişte faturalanabilir paket bulunamadı.", 422);
        if (!wholeSale && activePackages.Any(item => DashboardMetricPolicy.IsSaleInvoiceBlockedPackage(item.Status)))
            return ServiceResult<InvoiceWorkspacePreviewItem>.Fail(DashboardMetricPolicy.SaleInvoiceStatusBlockedCode, InvoiceWorkspaceLabels.SaleInvoiceStatusBlockedMessage, 422);
        if (activePackages.Any(item => item.ConnectionId != order.ConnectionId))
            return ServiceResult<InvoiceWorkspacePreviewItem>.Fail("INVOICE_PACKAGE_CONNECTION_MISMATCH", "Sipariş paketleri farklı pazaryeri bağlantılarına bağlı. Tek belge güvenli hedeflere ayrıştırılamadığı için fatura kesilmedi.", 422);
        var activePackageIds = activePackages.Select(item => item.Id).ToList();
        var allocations = await db.PackageLineAllocations.AsNoTracking()
            .Where(x => x.TenantId == tenantId && activePackageIds.Contains(x.PackageId)).ToListAsync(cancellationToken);
        IReadOnlyList<OrderLine> activeLines;
        if (wholeSale) activeLines = InvoiceSaleReturns.WholeSaleLines(sourceLines);
        else if (!InvoiceLineResolver.TryResolveWholeOrderInvoiceLines(sourceLines, allocations, activePackageIds, out var resolvedLines, out var allocationError))
            return ServiceResult<InvoiceWorkspacePreviewItem>.Fail("INVOICE_PACKAGE_LINE_ALLOCATION_INVALID", allocationError!, 422);
        else activeLines = resolvedLines;
        // Owner's rule of 6 Nov 2026: returned units never go on a sale invoice; an order returned in full gets none. Owner's
        // rule of 1 Dec 2026: the warning "Bu Sipariş İçin Fatura Gerekmiyor" comes first; with his "Yine de Kes" on the request
        // the order is previewed (and later issued) for the whole sale.
        var returnedUnits = wholeSale ? new Dictionary<Guid, decimal>() : await InvoiceSaleReturns.ReturnedUnitsAsync(db, tenantId, order.Id, cancellationToken);
        var lineUnits = InvoiceSaleReturns.Units(activeLines, returnedUnits);
        var noInvoiceDueAcknowledged = wholeSale;
        if (InvoiceSaleReturnPolicy.Classify(lineUnits) == InvoiceSaleReturnScope.Full)
        {
            if (!target.AcknowledgeNoInvoiceDue) return InvoicingResults.Refuse<InvoiceWorkspacePreviewItem>(InvoiceIssuePolicy.OrderFullyReturned);
            noInvoiceDueAcknowledged = true;
            returnedUnits = new Dictionary<Guid, decimal>();
            lineUnits = InvoiceSaleReturns.Units(activeLines, returnedUnits);
        }
        var keptLines = activeLines.Zip(lineUnits).Where(pair => pair.Second.KeptQuantity > 0).Select(pair => pair.First).ToList();

        var orderInvoices = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.OrderId == order.Id && x.OriginalInvoiceId == null && x.SequencePurpose == "SALE")
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(cancellationToken);
        var existing = orderInvoices.Count == 1 ? orderInvoices[0] : null;
        if (existing is not null && existing.ProviderConnectionId != provider.Id)
            return ServiceResult<InvoiceWorkspacePreviewItem>.Fail("INVOICE_PROVIDER_MISMATCH", "Mevcut faturanın sağlayıcısı kullanılmalıdır. Başka sağlayıcıyla yeniden mali fatura oluşturulamaz.", 409);
        var resolvedTotals = InvoiceAmounts.ResolveOrderTotals(
            order.NetAmount,
            order.GrossAmount,
            order.DiscountAmount,
            activePackages.Select(item => new InvoicePackageTotalSource(item.NetAmount, item.GrossAmount, item.DiscountAmount)).ToArray());
        // Owner, 1 Dec 2026: cancelled units are left out of the amount (totals that still hold them lose them at their share;
        // totals the marketplace already lowered stay); the whole sale of a cancelled order keeps the order's own totals.
        // Never a guessed amount (review 1 Dec 2026): units that must leave totals holding a discount no line explains stop it.
        if (!wholeSale && InvoiceSaleReturns.CancelledAmbiguous(sourceLines, resolvedTotals))
            return InvoicingResults.Refuse<InvoiceWorkspacePreviewItem>(InvoiceIssuePolicy.DiscountNotAllocatable);
        var orderTotals = wholeSale ? resolvedTotals : InvoiceSaleReturns.WithoutCancelled(sourceLines, resolvedTotals);
        if (InvoiceSaleReturnPolicy.IsAmbiguous(InvoiceSaleReturns.Units(activeLines, returnedUnits), orderTotals))
            return InvoicingResults.Refuse<InvoiceWorkspacePreviewItem>(InvoiceIssuePolicy.DiscountNotAllocatable);
        // A line the marketplace reported no VAT rate for takes its product card's rate (InvoiceLineVatRates); with
        // neither, the preview still shows the line but cannot be confirmed ("KDV Oranı Bilinmiyor"). A line returned
        // in full is not on the invoice, so its rate does not matter.
        var lineVatRates = await InvoiceLineVatRates.ResolveAsync(db, tenantId, marketplace.PlatformCode, order.ConnectionId, keptLines, cancellationToken);
        var vatRateKnown = InvoiceLineVatRates.TryApply(keptLines, lineVatRates, out _);
        // A partly returned order is invoiced for its kept units, at their share of the order total (InvoiceSaleReturns.Plan).
        var plan = InvoiceSaleReturns.Plan(activeLines, returnedUnits, line => lineVatRates.GetValueOrDefault(line.Id) ?? line.VatRate, orderTotals);
        var packageTotal = plan.Totals.PayableAmount;
        // A package holding a product line that could not be read: the preview shows what is known but cannot be
        // confirmed ("Okunamayan Ürün Satırı"); when the known lines do not even add up to the order, that is the reason.
        var unreadableLine = activePackages.Any(item => item.UnreadableLineCount > 0);
        if (!InvoiceAmounts.TryCalculatePackage(plan.Lines, plan.Totals.GrossAmount, plan.Totals.DiscountAmount, packageTotal, out var calculated, out var calculationError))
            return unreadableLine
                ? ServiceResult<InvoiceWorkspacePreviewItem>.Fail(InvoiceIssuePolicy.OrderLineUnreadableCode, InvoiceIssuePolicy.OrderLineUnreadableFor(marketplace.PlatformCode).Message, 422)
                : ServiceResult<InvoiceWorkspacePreviewItem>.Fail("INVOICE_TOTAL_MISMATCH", calculationError ?? "Sipariş ürün toplamı ile sipariş/paket toplamı eşleşmiyor.", 422);

        var lines = calculated!.Lines.Select(line => new InvoiceWorkspacePreviewLine(line.Description, line.Sku, line.Quantity, "ADET", line.VatRate,
            line.UnitPrice, line.DiscountAmount, line.VatAmount, line.PayableAmount)).ToArray();

        // A new invoice, or an unsent one that may be drafted again, takes the type the taxpayer lookup gives (cached
        // here; the issuing request asks again). A type that changed redrafts an unsent invoice (UnsentDraftDriftAsync).
        var recipient = existing is null || InvoiceDeliveryPolicies.CanRetryPreProviderFailure(existing.Status, existing.LastErrorCode, existing.ExternalReference)
            ? await EInvoiceRecipientResolver.ResolveAsync(invoiceProvider,
                new AdapterContext(tenantId, provider.Id, "invoice-preview", $"invoice-preview:{order.Id:N}", timeProvider.GetUtcNow().AddMinutes(1)),
                marketplace.PlatformCode, order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, fresh: false, cancellationToken)
            : EInvoiceRecipientDecision.WithoutLookup(existing.InvoiceType);
        var invoiceType = recipient.InvoiceType;
        // A new invoice for a Hepsiburada buyer of unknown kind waits for the owner (16 Nov 2026); an invoice already on the
        // order is still shown as it is.
        if (TrendyolEFaturamCanonicalPayload.IsRecipientKindAmbiguous(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson) && existing is null)
            return ServiceResult<InvoiceWorkspacePreviewItem>.Fail(InvoiceIssuePolicy.RecipientKindUnknownCode, InvoiceIssuePolicy.RecipientKindUnknown.Message, 422);
        var taxIdentity = ReadTaxIdentity(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson);
        var corporate = TrendyolEFaturamCanonicalPayload.IsCorporateRecipient(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, taxIdentity);
        var customerType = corporate ? "Kurumsal" : "Bireysel";
        if (!corporate) taxIdentity = "11111111111";
        else if (!TurkishTaxIdentity.IsValid(taxIdentity))
            return ServiceResult<InvoiceWorkspacePreviewItem>.Fail("EFATURAM_CORPORATE_TAX_ID_REQUIRED", "Kurumsal müşteri için geçerli 10 haneli vergi numarası veya 11 haneli T.C. kimlik numarası eksik ya da kontrol hanesi hatalı.", 422);
        // The name the invoice is issued to (the invoice address before the account holder), as E-Faturam receives it.
        var customerName = TrendyolEFaturamCanonicalPayload.ResolveRecipientName(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, invoiceType)
            ?? InvoiceWorkspaceLabels.InvoiceWorkspaceCustomerName(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, order.ShipmentAddressSnapshotJson);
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
        // Report item 18: the E-Arşiv internet sale info is filled the same way on every marketplace; when it cannot be
        // filled yet the option is turned off here with the reason, so the invoice is never refused for it later.
        string? internetSalesInfoBlockedReason = null;
        if (existing is null && invoiceType == "EARSIVFATURA")
        {
            if (deliveryBlockedReason is not null)
                internetSalesInfoBlockedReason = "Taşıyıcı henüz belli değil (PttAVM'de takip numarası, Shopify'da gönderim gelmeden bulunamaz); internet satış bilgisi gönderimden sonra eklenebilir.";
            else if (TrendyolEFaturamCanonicalPayload.InternetSalePayment(marketplace.PlatformCode, order.CustomerSnapshotJson, order.OrderedAt, out _) is null)
                internetSalesInfoBlockedReason = string.Equals(marketplace.PlatformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase)
                    ? "Shopify mağaza adresi veya siparişin ödeme yöntemi okunamadı; sipariş yeniden eşitlendikten sonra internet satış bilgisi eklenebilir."
                    : "Bu pazaryeri için internet satış bilgisi doldurulamıyor.";
        }
        if (internetSalesInfoBlockedReason is not null) includeInternetSalesInfo = false;
        var taxTotal = calculated.TaxTotal;
        var taxExclusive = calculated.TaxExclusiveTotal;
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
        var creationSwitchOff = (existing is null || InvoiceDeliveryPolicies.CanRetryPreProviderFailure(existing.Status, existing.LastErrorCode, existing.ExternalReference))
            && !MarketplaceInvoiceCreationPolicy.IsEnabled(marketplace.PlatformCode, marketplace.SettingsJson); // a resend is a submission too (the switch, §4.4)
        var canCreate = !remoteInvoicePresent && !manuallyUploaded && !legacyInvoiceConflict && manualDocument is null && deliveryBlockedReason is null
            && !creationSwitchOff && InvoiceDeliveryEnvironmentPolicy.IsCompatible(provider.Environment, marketplace.Environment);
        string? blockedReason = canCreate ? null
            : remoteInvoicePresent ? "Pazaryeri siparişinde fatura bulundu veya işleniyor. Yeni mali fatura kesimi kapatıldı; önce platformdaki belgeyi eşitleyin."
            : manuallyUploaded ? "Sipariş fatura yüklendi olarak işaretlenmiş. Yeni mali fatura kesimi kapatıldı; önce fatura durumunu değiştirin."
            : legacyInvoiceConflict ? "Siparişte birden fazla tarihî mali fatura kaydı bulundu. Yeni kesim durduruldu; kayıtlar korunarak incelenmeli."
            : manualDocument is not null ? "Siparişe manuel fatura belgesi eklendi. İkinci mali fatura kesilmedi; aynı belgeyi platforma iletin veya yeni sürümle değiştirin."
            : deliveryBlockedReason is not null ? deliveryBlockedReason
            : creationSwitchOff ? MarketplaceInvoiceCreationPolicy.DisabledMessage
            : InvoiceDeliveryEnvironmentPolicy.DescribeMismatch(provider.Environment, marketplace.Environment);
        if (existing is null && InvoiceIssuePolicy.Refusal(invoiceType, order.Currency, MicroExportRule.Classify(marketplace.PlatformCode, order.StoreFrontCode, order.CustomerSnapshotJson), recipient) is { } issueRefusal)
        {
            canCreate = false;
            blockedReason = issueRefusal.Message;
        }
        else if ((existing is null || InvoiceDeliveryPolicies.CanRetryPreProviderFailure(existing.Status, existing.LastErrorCode, existing.ExternalReference)) && unreadableLine)
        {
            canCreate = false;
            blockedReason = InvoiceIssuePolicy.OrderLineUnreadableFor(marketplace.PlatformCode).Message;
        }
        else if ((existing is null || InvoiceDeliveryPolicies.CanRetryPreProviderFailure(existing.Status, existing.LastErrorCode, existing.ExternalReference)) && !vatRateKnown)
        {
            canCreate = false;
            blockedReason = InvoiceIssuePolicy.LineVatRateUnknownFor(marketplace.PlatformCode).Message;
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
                     && !await _jobCommands.WriteGates(tenantId, provider.Id, InvoicingCapabilities.InvoiceSubmit, cancellationToken))
            {
                canCreate = false;
                blockedReason = "E-Faturam fatura oluşturma izni kapalı veya doğrulanmamış.";
            }
            else if ((nextAction is "CREATE_AND_SUBMIT" or "DELIVERY_ONLY")
                     && !await _jobCommands.WriteGates(tenantId, marketplace.Id, InvoicingCapabilities.InvoiceDeliver, cancellationToken))
            {
                canCreate = false;
                blockedReason = await _jobCommands.DeliveryBlockedReasonAsync(tenantId, marketplace.Id, cancellationToken);
            }
        }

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
                    item.MarketplaceInvoiceSourceUpdatedAt,
                    item.MarketplaceInvoiceObservedAt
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
                    InvoicedVatRate = lineVatRates.GetValueOrDefault(line.Id),
                    Returned = returnedUnits.GetValueOrDefault(line.Id)
                }),
            Existing = orderInvoices.Select(item => new { item.Id, item.PackageId, item.Status, item.Version, item.InvoiceNumber, item.ExternalReference, item.LastErrorCode, item.OrderFiscalGuarded }),
            ManualDocument = manualDocument,
            includeInternetSalesInfo,
            noInvoiceDueAcknowledged,
            Totals = new { taxExclusive, Discount = calculated.DiscountTotal, taxTotal, Payable = packageTotal, invoiceType },
            Taxpayer = new { recipient.TaxpayerState, recipient.TargetAlias }
        });
        var digest = InvoiceBillingRules.Hash(digestSource);
        var canConfirm = canCreate && (nextAction is "DELIVERY_ONLY" or "SUBMIT_RETRY" or "CREATE_AND_SUBMIT");
        if (existing is not null && existing.PackageId is not null && existing.OrderFiscalGuarded)
        {
            canCreate = false;
            canConfirm = false;
            nextAction = "REVIEW";
            blockedReason = "Sipariş düzeyinde korunan eski bir mali fatura kaydı paketle ilişkili. Kayıt eşlemesi incelenmeden yeni işlem başlatılmadı.";
        }
        var view = new InvoiceWorkspacePreviewItem(order.Id, package.Id, provider.Id, order.OrderNumber, marketplace.PlatformCode,
            marketplace.DisplayName, marketplace.Environment, customerType, customerName, taxIdentity,
            string.IsNullOrWhiteSpace(order.InvoiceAddressSnapshotJson) ? "{}" : order.InvoiceAddressSnapshotJson,
            invoiceType, order.Currency, taxExclusive, calculated.DiscountTotal, taxTotal, packageTotal, lines,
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
            plan.ReturnedLines.Select(line => new InvoiceWorkspacePreviewReturnedLine(line.Description, line.Sku, line.ActiveQuantity, line.ReturnedQuantity)).ToArray(),
            noInvoiceDueAcknowledged ? InvoiceNoInvoiceDuePolicy.Wire(wholeSale ? NoInvoiceDueKind.Cancelled : NoInvoiceDueKind.Returned) : null,
            noInvoiceDueAcknowledged,
            wholeSale && await SplitChildPendingAsync(tenantId, order.Id, cancellationToken),
            deliverySentAtNote);
        return ServiceResult<InvoiceWorkspacePreviewItem>.Ok(view);
    }

    // A pre-provider refusal is checked before the in-progress states: it sits in Submitting with an error code.
    internal static string ExistingInvoiceNextAction(InvoiceStatus status, string? lastErrorCode, string? externalReference) => status switch
    {
        _ when InvoiceMarketplaceRetryPolicy.CanRetryDelivery(status, lastErrorCode) => "DELIVERY_ONLY",
        InvoiceStatus.Completed => "NONE",
        _ when InvoiceDeliveryPolicies.CanRetryPreProviderFailure(status, lastErrorCode, externalReference) => "SUBMIT_RETRY",
        InvoiceStatus.Submitting or InvoiceStatus.UnknownResult or InvoiceStatus.Submitted or InvoiceStatus.MarketplacePending => "WAIT",
        _ => "REVIEW"
    };

    internal const string RedraftedFromOrderCode = "INVOICE_REDRAFTED_FROM_ORDER";

    // Whether a draft that was never sent still says what the preview says: its document type, totals and lines,
    // and the order's party data frozen in its receiver.
    private async Task<(bool AmountsDiffer, bool ReceiverDiffers)> UnsentDraftDriftAsync(Guid tenantId, Invoice invoice, InvoiceWorkspacePreviewItem preview, CancellationToken cancellationToken)
    {
        var lines = await db.InvoiceLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id).OrderBy(x => x.LineSequence).ToListAsync(cancellationToken);
        var amountsDiffer = invoice.InvoiceType != preview.InvoiceType || invoice.Currency != preview.Currency
            || invoice.TaxExclusiveTotal != preview.TaxExclusiveTotal || invoice.DiscountTotal != preview.DiscountTotal || invoice.TaxTotal != preview.TaxTotal || invoice.PayableTotal != preview.PayableTotal
            || lines.Count != preview.Lines.Count
            || lines.Zip(preview.Lines).Any(pair => pair.First.DescriptionSnapshot != pair.Second.Description || pair.First.SkuSnapshot != pair.Second.Sku
                || pair.First.Quantity != pair.Second.Quantity || pair.First.UnitPrice != pair.Second.UnitPrice || pair.First.DiscountAmount != pair.Second.DiscountAmount
                || pair.First.VatRate != pair.Second.VatRate || pair.First.VatAmount != pair.Second.VatAmount || pair.First.LineTotal != pair.Second.Total);

        var order = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == invoice.OrderId)
            .Select(x => new { x.CustomerSnapshotJson, x.InvoiceAddressSnapshotJson, x.ShipmentAddressSnapshotJson }).SingleAsync(cancellationToken);
        var receiver = await db.InvoicePartySnapshots.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.Role == "RECEIVER", cancellationToken);
        bool receiverDiffers;
        try
        {
            using var snapshot = JsonDocument.Parse(receiver is null ? "{}" : _partyProtector.Unprotect(receiver.ProtectedContent));
            receiverDiffers = InvoiceDeliveryPolicies.SnapshotString(snapshot.RootElement, "CustomerSnapshotJson") != order.CustomerSnapshotJson
                || InvoiceDeliveryPolicies.SnapshotString(snapshot.RootElement, "InvoiceAddressSnapshotJson") != order.InvoiceAddressSnapshotJson
                || InvoiceDeliveryPolicies.SnapshotString(snapshot.RootElement, "ShipmentAddressSnapshotJson") != order.ShipmentAddressSnapshotJson;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            // Submit stops on an unreadable receiver anyway; a fresh one from the order is the way out.
            receiverDiffers = true;
        }
        return (amountsDiffer, receiverDiffers);
    }

    // Only a refusal proves the provider created nothing. An unknown or unfinished attempt, or the operator's word after
    // one, may have left an invoice there under this draft's local reference, so such a draft is never redrafted.
    private async Task<bool> ProviderRefusedEveryAttemptAsync(Guid tenantId, Invoice invoice, CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(invoice.ExternalReference) && string.IsNullOrWhiteSpace(invoice.EttnUuid) && string.IsNullOrWhiteSpace(invoice.InvoiceNumber)
        && invoice.LastErrorCode != InvoiceDeliveryPolicies.OperatorConfirmedNoRemoteInvoiceCode
        // B14A-04: an insufficient-credit refusal counts as possibly issued too (MayHaveIssued), so it never opens a
        // redraft under a new UUID.
        && !await db.InvoiceSubmissionAttempts.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id)
            .AnyAsync(InvoiceBillingRules.MayHaveIssued, cancellationToken);

    // Sets a never-sent draft aside so the order's one fiscal slot can take a draft built from the order as it is now.
    // Its frozen lines and receiver stay for audit (they are immutable); it leaves the sale slot like a replaced
    // invoice, and a submission still waiting for it is stopped. A running one fails on the version change.
    private async Task RetireUnsentDraftAsync(Guid tenantId, Invoice invoice, decimal previewPayable, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var needle = invoice.Id.ToString();
        var waiting = await db.IntegrationJobs
            .Where(job => job.TenantId == tenantId && (job.JobType == InvoicingJobTypes.InvoiceSubmit || job.JobType == InvoicingJobTypes.StageCapabilityProbe)
                && job.PayloadJson.Contains(needle) && (job.Status == JobStatus.Pending || job.Status == JobStatus.RetryScheduled))
            .ToListAsync(cancellationToken);
        foreach (var job in waiting)
            Jobs.JobStateMachine.Cancel(db, job, now, RedraftedFromOrderCode, "Fatura güncel siparişten yeniden kurulduğu için eski taslağın gönderimi durduruldu.", Jobs.JobEvent.Publish);
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            Action = "INVOICE_UNSENT_DRAFT_REDRAFTED",
            TargetType = "Invoice",
            TargetId = invoice.Id.ToString("D"),
            Reason = string.Create(CultureInfo.InvariantCulture, $"pre-provider:{invoice.LastErrorCode}:payable:{invoice.PayableTotal:0.00}->{previewPayable:0.00}"),
            CorrelationId = correlationId,
            CreatedAt = now
        });
        invoice.SequencePurpose = "REPLACED";
        invoice.IdempotencyKey = $"replaced:{invoice.Id:N}";
        invoice.OrderFiscalGuarded = false;
        InvoiceStatusTransition.Move(invoice, InvoiceStatus.CancelledLocal, RedraftedFromOrderCode);
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
    }

    // The operator saw this invoice on the platform's own seller panel; the platform cannot report which invoice a package holds, so this is the proof.
    public async Task<ServiceResult<bool>> ConfirmMarketplaceDeliveredAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.Where(item => item.TenantId == tenantId && item.OrderId == orderId && item.SequencePurpose == "SALE" && item.OriginalInvoiceId == null)
            .OrderByDescending(item => item.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        if (invoice is null) return InvoicingResults.NotFound<bool>();
        if (invoice.Status is not (InvoiceStatus.Accepted or InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed or InvoiceStatus.ManualReview) || string.IsNullOrWhiteSpace(invoice.InvoiceNumber))
            return ServiceResult<bool>.Fail("INVOICE_STATE_INVALID", "Bu fatura için platform teslimi doğrulanamaz; fatura sağlayıcıda kabul edilmiş ve numaralı olmalıdır.", 409);
        var needle = invoice.Id.ToString();
        // A delivery job of the invoice that only waits does not hold the owner's confirmation back: it is closed with it
        // (InvoiceDeliveryJobHygiene). A running job, or any other job of the invoice still open, does.
        var deliveryPrefix = InvoiceDeliveryJobHygiene.KeyPrefix(invoice.Id);
        if (await db.IntegrationJobs.AsNoTracking().AnyAsync(job => job.TenantId == tenantId && job.PayloadJson.Contains(needle)
            && (job.Status == JobStatus.Leased
                || (job.Status == JobStatus.Pending || job.Status == JobStatus.RetryScheduled)
                    && !(job.JobType == InvoicingJobTypes.MarketplaceDelivery && job.JobDedupKey.StartsWith(deliveryPrefix))), cancellationToken))
            return ServiceResult<bool>.Fail("INVOICE_JOB_STILL_RUNNING", "Bu fatura için işlem hâlâ sürüyor. Birkaç dakika bekleyip tekrar deneyin.", 409);
        var packages = await db.ShipmentPackages.Where(item => item.TenantId == tenantId && (invoice.PackageId == null
                ? item.OrderId == invoice.OrderId && item.Status != ShipmentPackageStatus.Cancelled
                : item.Id == invoice.PackageId.Value)).ToListAsync(cancellationToken);
        if (packages.Count == 0) return ServiceResult<bool>.Fail("INVOICE_PACKAGE_NOT_ELIGIBLE", "Faturaya bağlı etkin paket bulunamadı.", 409);
        var now = timeProvider.GetUtcNow();
        foreach (var package in packages)
        {
            var state = await db.MarketplaceDeliveryStates.SingleOrDefaultAsync(item => item.TenantId == tenantId && item.InvoiceId == invoice.Id && item.PackageId == package.Id, cancellationToken);
            if (state is null)
            {
                state = new MarketplaceDeliveryState
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    InvoiceId = invoice.Id,
                    ConnectionId = package.ConnectionId,
                    PackageId = package.Id,
                    ExternalIdempotencyKey = $"operator-confirmed:{invoice.Id:N}:{package.Id:N}",
                    RequestHash = InvoiceBillingRules.Hash($"operator-confirmed:{invoice.Id:N}:{package.Id:N}:{invoice.InvoiceNumber}"),
                    DeliveryType = "LINK",
                    Status = "UNKNOWN",
                    ExternalReference = package.ExternalPackageId,
                    CreatedAt = now,
                    UpdatedAt = now,
                    Version = 1
                };
                db.MarketplaceDeliveryStates.Add(state);
            }
            var sequence = state.AttemptNumber + 1;
            db.MarketplaceDeliveries.Add(new MarketplaceDelivery
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                InvoiceId = invoice.Id,
                ConnectionId = state.ConnectionId,
                PackageId = package.Id,
                AttemptNumber = sequence,
                IdempotencyKey = $"delivery-operator-confirmed:{state.Id:N}:{sequence}",
                ExternalIdempotencyKey = state.ExternalIdempotencyKey,
                RequestHash = state.RequestHash,
                DeliveryType = state.DeliveryType,
                Status = "CONFIRMED",
                ExternalReference = package.ExternalPackageId,
                CreatedAt = now,
                CompletedAt = now
            });
            state.AttemptNumber = sequence;
            state.Status = "CONFIRMED";
            state.ErrorCode = null;
            state.ExternalReference = package.ExternalPackageId;
            state.UpdatedAt = now;
            state.CompletedAt = now;
            state.BumpVersion();
            // A hand-set "Fatura Bekliyor" (a package reopened after a cancelled invoice) is answered by this invoice.
            if (string.Equals(package.ManualInvoiceStatus, "PENDING", StringComparison.OrdinalIgnoreCase))
            {
                package.ManualInvoiceStatus = null;
                package.UpdatedAt = now;
                package.BumpVersion();
            }
        }
        InvoiceStatusTransition.Move(invoice, InvoiceStatus.Completed, null);
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            Action = "INVOICE_MARKETPLACE_DELIVERY_OPERATOR_CONFIRMED",
            TargetType = "Invoice",
            TargetId = invoice.Id.ToString("D"),
            Reason = $"operator-saw-invoice-on-platform:{invoice.InvoiceNumber}",
            CorrelationId = correlationId,
            CreatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        // The invoice's delivery jobs that wait or stopped have nothing left to do once the owner confirmed the delivery.
        await InvoiceDeliveryJobHygiene.CloseWaitingJobsAsync(db, tenantId, invoice.Id, now, cancellationToken, ownerConfirmed: true);
        return ServiceResult<bool>.Ok(true);
    }

    // The operator cancelled the issued invoice in the provider portal. The record is kept for audit but leaves the sale slot, so a new invoice can be issued.
    public async Task<ServiceResult<bool>> ReplaceCancelledInvoiceAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.Where(item => item.TenantId == tenantId && item.OrderId == orderId && item.SequencePurpose == "SALE" && item.OriginalInvoiceId == null)
            .OrderByDescending(item => item.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        if (invoice is null) return InvoicingResults.NotFound<bool>();
        // E-Faturam 105: a commercial invoice the buyer rejected is never read as cancelled (only an e-Archive is cancelled on
        // the portal): refused before any provider read.
        if (InvoiceProblemNoticePolicy.IsBuyerRejected(invoice.Status, invoice.LastErrorCode)) return InvoicingResults.BuyerRejected<bool>();
        if (invoice.Status is InvoiceStatus.Draft or InvoiceStatus.Validating or InvoiceStatus.Ready or InvoiceStatus.Submitting or InvoiceStatus.CancellationPending)
            return ServiceResult<bool>.Fail("INVOICE_STATE_INVALID", "Bu faturanın gönderimi tamamlanmadı; önce sonucunu netleştirin.", 409);
        if (string.IsNullOrWhiteSpace(invoice.ExternalReference) && string.IsNullOrWhiteSpace(invoice.InvoiceNumber))
            return ServiceResult<bool>.Fail("INVOICE_NOT_ISSUED", "Bu fatura sağlayıcıda oluşturulmamış; yeniden gönderim işlemini kullanın.", 409);
        var needle = invoice.Id.ToString();
        var now = timeProvider.GetUtcNow();
        var activeJob = await db.IntegrationJobs.AsNoTracking().AnyAsync(job => job.TenantId == tenantId && job.PayloadJson.Contains(needle)
            && (job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled), cancellationToken);
        if (activeJob) return ServiceResult<bool>.Fail("INVOICE_JOB_STILL_RUNNING", "Bu fatura için işlem hâlâ sürüyor. Birkaç dakika bekleyip tekrar deneyin.", 409);
        // Freeing the order's fiscal slot on the operator's word alone could issue a second invoice for goods
        // whose first invoice is still valid: when the provider can be asked, it must report the cancellation.
        // B14A-05: an invoice the provider refused (Rejected) is replaced only on a fresh read of a document error (29) or
        // a faulty document (405) (providerRejected), or of a cancellation as before; anything else is refused.
        var wasRejected = invoice.Status == InvoiceStatus.Rejected;
        var (refusal, providerRejected) = await VerifyProviderCancellationAsync(invoice, correlationId, now, cancellationToken);
        if (refusal is not null) return refusal;
        invoice.SequencePurpose = "REPLACED";
        invoice.IdempotencyKey = $"replaced:{invoice.Id:N}";
        invoice.OrderFiscalGuarded = false;
        // A refused invoice keeps its status and the provider's code (REMOTE_STATUS_29 / _405): it was never a valid
        // document, so it is not recorded as cancelled.
        if (!providerRejected)
        {
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.Cancelled, "OPERATOR_CONFIRMED_CANCELLED_AT_PROVIDER");
        }
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        db.AuditLogs.Add(providerRejected
            ? new AuditLog
            {
                TenantId = tenantId,
                Action = InvoiceProviderRejectionPolicy.ReplacedAuditAction,
                TargetType = "Invoice",
                TargetId = invoice.Id.ToString("D"),
                Reason = $"provider-rejected:{invoice.LastErrorCode}:{invoice.InvoiceNumber}",
                CorrelationId = correlationId,
                CreatedAt = now
            }
            : new AuditLog
            {
                TenantId = tenantId,
                Action = "INVOICE_REPLACED_AFTER_PROVIDER_CANCELLATION",
                TargetType = "Invoice",
                TargetId = invoice.Id.ToString("D"),
                Reason = $"operator-cancelled-in-provider-portal:{invoice.InvoiceNumber}",
                CorrelationId = correlationId,
                CreatedAt = now
            });
        await InvoiceAdjustmentTracking.MarkLinkRevocationRequiredAsync(db, invoice, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        // Its delivery jobs stopped for review, blocked or dead have nothing left to do.
        await InvoiceDeliveryJobHygiene.CloseStoppedJobsAfterCancellationAsync(db, tenantId, invoice.Id, invoice.Status, now, correlationId, cancellationToken);
        // A refused invoice's "could not be issued" notice: the record left the sale slot, so no later save of it closes the
        // notice (InvoiceProblemNotices watches sale invoices only); it is closed here.
        if (wasRejected)
            await InvoiceProblemNotices.RecordAsync(db, [new InvoiceProblemNotices.Change(tenantId, invoice.Id, invoice.OrderId, null, default, null, null,
                [(InvoiceProblemNoticePolicy.State.CreationRefused, new InvoiceProblemNoticePolicy.Closing("Yeni Fatura Kesimi Açıldı",
                    providerRejected
                        ? "E-Faturam faturayı hatalı bildirdi, geçerli bir belge oluşmadı; kayıt kapatıldı ve sipariş için yeni fatura kesilebilir."
                        : "Fatura E-Faturam'da iptal görünüyor; kayıt kapatıldı ve sipariş için yeni fatura kesilebilir.", PanelNotificationSeverities.Info))])]);
        return ServiceResult<bool>.Ok(true);
    }

    // Refusal: why the record stays. ProviderRejected: the read found a refused invoice's document faulty (B14A-05), so it
    // is set aside as refused, not as cancelled.
    private async Task<(ServiceResult<bool>? Refusal, bool ProviderRejected)> VerifyProviderCancellationAsync(Invoice invoice, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (invoice.Status == InvoiceStatus.Cancelled) return (null, false);
        var remoteId = !string.IsNullOrWhiteSpace(invoice.ExternalReference) ? invoice.ExternalReference : invoice.EttnUuid;
        // A refused invoice is replaced only on the provider's own word: without an identifier to read it by, never.
        if (string.IsNullOrWhiteSpace(remoteId) && invoice.Status == InvoiceStatus.Rejected)
            return (ServiceResult<bool>.Fail("INVOICE_PROVIDER_STATUS_UNAVAILABLE", "Faturanın sağlayıcı kimliği yok; reddedildiği E-Faturam'dan doğrulanamadığı için kayıt değiştirilmedi.", 409), false);
        // Without any provider identifier the existing operator confirmation is all there is.
        if (string.IsNullOrWhiteSpace(remoteId)) return (null, false);
        if (!await _jobCommands.ReadGate(invoice.TenantId, invoice.ProviderConnectionId, InvoicingCapabilities.InvoiceStatusRead, cancellationToken))
            return (ServiceResult<bool>.Fail("INVOICE_PROVIDER_STATUS_UNAVAILABLE", "Fatura sağlayıcısı bağlantısı durum sorgusuna uygun değil; iptal doğrulanamadığı için kayıt değiştirilmedi.", 409), false);
        var remote = await invoiceProvider.QueryStatusAsync(
            new AdapterContext(invoice.TenantId, invoice.ProviderConnectionId, correlationId, $"replace-cancelled-check:{invoice.Id:N}", now.AddMinutes(1)),
            new ExternalInvoiceReference(remoteId, invoice.EttnUuid, invoice.InvoiceType), cancellationToken);
        if (!remote.IsSuccess)
            return (ServiceResult<bool>.Fail("INVOICE_PROVIDER_STATUS_UNAVAILABLE", $"Faturanın sağlayıcıdaki durumu okunamadı ({remote.Error!.Code}); iptal doğrulanamadığı için kayıt değiştirilmedi.", 409), false);
        if (string.Equals(remote.Value!.CanonicalStatus, "CANCELLED", StringComparison.Ordinal)) return (null, false);
        if (invoice.Status == InvoiceStatus.Rejected)
        {
            if (InvoiceProviderRejectionPolicy.AllowsReissue(remote.Value.CanonicalStatus, remote.Value.RawStatus, remote.Value.GibStatus, invoice.InvoiceType))
                return (null, true);
            // B14A-05 (second review): the order's one refused invoice reads as accepted now (this record is still the
            // order's sale invoice, so it is the only one): no new invoice, and a status read is queued that takes it on
            // the accepted path (Reconcile), never silently left refused.
            if (string.Equals(remote.Value.CanonicalStatus, "ACCEPTED", StringComparison.Ordinal))
            {
                await _jobCommands.AddJob(invoice, InvoicingJobTypes.InvoiceReconcile, $"rejected-read-accepted:{now:yyyyMMddHHmmss}", correlationId, cancellationToken);
                return (ServiceResult<bool>.Fail(InvoiceProviderRejectionPolicy.RejectedNowAcceptedCode, InvoiceProviderRejectionPolicy.NowAcceptedRefusal, 409), false);
            }
            return (ServiceResult<bool>.Fail(InvoiceProviderRejectionPolicy.NotReissuableCode,
                InvoiceProviderRejectionPolicy.NotReissuableMessage(remote.Value.RawStatus, remote.Value.GibStatus, invoice.InvoiceType), 409), false);
        }
        return (ServiceResult<bool>.Fail("INVOICE_NOT_CANCELLED_AT_PROVIDER", "E-Faturam bu faturayı iptal edilmiş göstermiyor. Portalda iptal tamamlanmadan yeni fatura kesilemez.", 409), false);
    }

    // The operator checked the provider portal and saw no invoice for a submission whose result was lost; only then may it be sent again.
    public async Task<ServiceResult<bool>> ConfirmNoRemoteInvoiceAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken, bool searchedByOrderNumber = false)
    {
        var invoice = await db.Invoices.Where(item => item.TenantId == tenantId && item.OrderId == orderId && item.SequencePurpose == "SALE")
            .OrderByDescending(item => item.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        if (invoice is null) return InvoicingResults.NotFound<bool>();
        // E-Faturam holds a commercial invoice the buyer rejected (105): "no invoice at the provider" is false there.
        if (InvoiceProblemNoticePolicy.IsBuyerRejected(invoice.Status, invoice.LastErrorCode)) return InvoicingResults.BuyerRejected<bool>();
        if (invoice.Status is not (InvoiceStatus.Submitting or InvoiceStatus.UnknownResult or InvoiceStatus.ManualReview))
            return ServiceResult<bool>.Fail("INVOICE_STATE_INVALID", "Bu faturanın gönderim sonucu belirsiz değil; yeniden gönderim açılamaz.", 409);
        if (!string.IsNullOrWhiteSpace(invoice.ExternalReference) || !string.IsNullOrWhiteSpace(invoice.EttnUuid) || !string.IsNullOrWhiteSpace(invoice.InvoiceNumber))
            return ServiceResult<bool>.Fail("INVOICE_REMOTE_REFERENCE_EXISTS", "Faturanın sağlayıcıda kaydı var; yeniden gönderilemez. Durumu uzlaştırın.", 409);
        var attempts = await db.InvoiceSubmissionAttempts.Where(item => item.TenantId == tenantId && item.InvoiceId == invoice.Id).ToListAsync(cancellationToken);
        if (attempts.Any(item => item.Outcome == "SUCCEEDED"))
            return ServiceResult<bool>.Fail("INVOICE_REMOTE_REFERENCE_EXISTS", "Bu fatura için başarılı bir gönderim kaydı var; yeniden gönderilemez.", 409);
        // E-Faturam took the request (2xx) and only its answer was lost: the invoice may exist, so its result is awaited.
        if (invoice.LastErrorCode == InvoiceSubmissionOutcomePolicy.UnreadableAnswerCode || attempts.Any(item => item.ErrorCode == InvoiceSubmissionOutcomePolicy.UnreadableAnswerCode))
            return ServiceResult<bool>.Fail("INVOICE_PROVIDER_ANSWER_AWAITED", "E-Faturam bu fatura isteğini kabul etti ancak yanıtı okunamadı; fatura oluşmuş olabilir. Sonuç E-Faturam'dan okunana kadar yeniden gönderim açılamaz.", 409);
        // D-2: where the provider keeps its own reference, a lost answer cannot be read back by our UUID; the resend opens
        // only on the operator's statement that the portal shows no invoice for the order number.
        if (!searchedByOrderNumber
            && (invoice.LastErrorCode == InvoiceProviderIdentityPolicy.UuidNotHonouredCode
                || await db.OperationalIssues.AsNoTracking().AnyAsync(issue => issue.TenantId == tenantId && issue.DedupeKey == InvoiceProviderIdentityPolicy.UuidMismatchIssueKey(invoice.ProviderConnectionId), cancellationToken)))
        {
            var orderNumber = await db.Orders.AsNoTracking().Where(order => order.TenantId == tenantId && order.Id == orderId).Select(order => order.OrderNumber).SingleOrDefaultAsync(cancellationToken) ?? "bu";
            return ServiceResult<bool>.Fail(InvoiceProviderIdentityPolicy.OrderNumberSearchRequiredCode, InvoiceProviderIdentityPolicy.OrderNumberSearchRequiredMessage(orderNumber), 409);
        }
        var now = timeProvider.GetUtcNow();
        var needle = invoice.Id.ToString();
        var activeJob = await db.IntegrationJobs.AsNoTracking().AnyAsync(job => job.TenantId == tenantId && job.PayloadJson.Contains(needle)
            && (job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled), cancellationToken);
        if (activeJob || invoice.UpdatedAt > now.AddMinutes(-2))
            return ServiceResult<bool>.Fail("INVOICE_SUBMISSION_STILL_RUNNING", "Bu fatura için işlem hâlâ sürüyor olabilir. Birkaç dakika bekleyip tekrar deneyin.", 409);
        foreach (var attempt in attempts.Where(item => item.Outcome == "STARTED"))
        {
            attempt.Outcome = "FAILED";
            attempt.ErrorCode = InvoiceDeliveryPolicies.OperatorConfirmedNoRemoteInvoiceCode;
            attempt.CompletedAt = now;
        }
        // B14A-06: the owner states the portal shows no invoice under the UUID. A stamp of an earlier day goes (whether or
        // not the send already stopped for it), and the next send is dated when it is sent. Should an earlier attempt have
        // issued it after all, the read that then finds it holds the invoice for the owner (IssueDateUnverifiedCode).
        if (invoice.IssuedAt is { } stamp && InvoiceIssueDatePolicy.IsEarlierDay(stamp, now)) invoice.IssuedAt = null;
        InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, InvoiceDeliveryPolicies.OperatorConfirmedNoRemoteInvoiceCode);
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            Action = "EFATURAM_NO_REMOTE_INVOICE_CONFIRMED",
            TargetType = "Invoice",
            TargetId = invoice.Id.ToString("D"),
            Reason = searchedByOrderNumber ? "operator-searched-provider-portal-by-order-number"
            : "operator-checked-provider-portal",
            CorrelationId = correlationId,
            CreatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<bool>.Ok(true);
    }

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
