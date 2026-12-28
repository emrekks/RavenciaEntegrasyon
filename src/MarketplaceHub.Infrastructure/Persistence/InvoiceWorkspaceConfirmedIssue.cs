using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MarketplaceHub.Infrastructure.Persistence;

// What "Onayla ve Faturayı Kes" does with one package once its fresh preview matched what the owner saw and may be confirmed
// (InvoiceWorkspaceWorkflow.ConfirmWorkspaceInvoicesAsync holds the order lock and the item's transaction, and answers a
// concurrent write): an issued invoice gets only its marketplace delivery queued; a draft the provider refused before
// creating anything is sent again, or set aside and drafted again when the order outgrew it; otherwise the invoice is
// drafted, checked against the preview, validated and its submission queued. Each step that stops the item ends the
// transaction itself and returns the item's answer. Nothing here submits to the provider or writes to a marketplace: it
// queues the jobs that do (InvoiceJobCommands).
internal sealed class InvoiceWorkspaceConfirmedIssue(AppDbContext db, TimeProvider timeProvider, IDataProtector partyProtector, InvoiceJobCommands jobCommands, InvoiceDraftService drafts,
    IInvoiceProviderPort invoiceProvider)
{
    // The confirmation's own draft key, one per order (InvoiceDraftService.CreateDraftAsync refuses it for any other order).
    internal const string OrderDraftKeyPrefix = "invoice-workspace-order:";

    public async Task<InvoiceWorkspaceConfirmItemResult> IssueAsync(Guid tenantId, InvoiceWorkspacePreviewConfirmation confirmation, InvoiceWorkspacePreviewItem preview,
        IDbContextTransaction transaction, string idempotencyKey, string correlationId, bool bulk, CancellationToken cancellationToken)
    {
        var invoice = preview.ExistingInvoiceId is { } existingId
            ? await db.Invoices.SingleAsync(item => item.TenantId == tenantId && item.Id == existingId, cancellationToken)
            : null;
        if (invoice?.Status == InvoiceStatus.Completed)
        {
            await transaction.CommitAsync(cancellationToken);
            return new(confirmation.PackageId, invoice.Id, null, "COMPLETED", "NONE", "Fatura ve pazaryeri iletimi zaten doğrulanmış.");
        }

        var itemKey = $"{idempotencyKey}:order:{confirmation.OrderId:N}";
        if (invoice is not null && InvoiceMarketplaceRetryPolicy.CanRetryDelivery(invoice.Status, invoice.LastErrorCode))
            return await QueueDeliveryOnlyAsync(tenantId, confirmation, invoice, transaction, itemKey, correlationId, bulk, cancellationToken);

        // Checked before the in-progress rule: a submission the provider refused before creating
        // anything sits in Submitting with an error code and is retryable, not in progress.
        Guid? redraftedInvoiceId = null;
        if (invoice is not null && InvoiceDeliveryPolicies.TakesNewApproval(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference))
        {
            var resent = await ResendOrRetireRefusedDraftAsync(tenantId, confirmation, preview, invoice, transaction, itemKey, correlationId, bulk, cancellationToken);
            if (resent.Stops) return resent.Answer;
            redraftedInvoiceId = invoice.Id;
            invoice = null;
        }

        if (invoice is not null && invoice.Status is InvoiceStatus.Submitting or InvoiceStatus.UnknownResult or InvoiceStatus.Submitted or InvoiceStatus.MarketplacePending)
        {
            await transaction.CommitAsync(cancellationToken);
            return new(confirmation.PackageId, invoice.Id, null, "IN_PROGRESS", "WAIT", "Fatura işlemi zaten sürüyor veya sonucu uzlaştırılıyor; yeni mali gönderim yapılmadı.");
        }

        if (invoice is null)
        {
            var drafted = await DraftFromPreviewAsync(tenantId, confirmation, preview, transaction, redraftedInvoiceId, cancellationToken);
            if (drafted.Stops) return drafted.Answer;
            invoice = drafted.Value;
        }

        // The owner's "Yine de Kes" of this confirmation stays on the invoice: the last check before issuing reads it.
        if (preview.NoInvoiceDueAcknowledged && invoice.NoInvoiceDueAcknowledgedAt is null)
        {
            invoice.NoInvoiceDueAcknowledgedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
        }

        return await ValidateAndQueueAsync(tenantId, confirmation, invoice, transaction, redraftedInvoiceId, itemKey, correlationId, bulk, cancellationToken);
    }

    // An issued invoice waiting for its marketplace delivery: only the delivery is queued.
    private async Task<InvoiceWorkspaceConfirmItemResult> QueueDeliveryOnlyAsync(Guid tenantId, InvoiceWorkspacePreviewConfirmation confirmation, Invoice invoice,
        IDbContextTransaction transaction, string itemKey, string correlationId, bool bulk, CancellationToken cancellationToken)
    {
        var queuedDelivery = await jobCommands.EnqueueDeliveryAsync(tenantId, invoice.Id, $"{itemKey}:delivery", correlationId, bulk, cancellationToken);
        if (!queuedDelivery.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new(confirmation.PackageId, invoice.Id, null, "BLOCKED", "DELIVERY", queuedDelivery.Error!.Message);
        }
        await transaction.CommitAsync(cancellationToken);
        return new(confirmation.PackageId, invoice.Id, queuedDelivery.Value, "QUEUED", "DELIVERY_ONLY", "Mali fatura mevcut. Yalnızca pazaryeri iletimi kuyruğa alındı.");
    }

    // A draft the provider refused before creating anything. Stops with its answer when it is held or sent again; goes on when
    // it was set aside (RetireUnsentDraftAsync), so the caller drafts the invoice again from the order.
    private async Task<StageOutcome<InvoiceWorkspaceConfirmItemResult>> ResendOrRetireRefusedDraftAsync(Guid tenantId, InvoiceWorkspacePreviewConfirmation confirmation,
        InvoiceWorkspacePreviewItem preview, Invoice invoice, IDbContextTransaction transaction, string itemKey, string correlationId, bool bulk, CancellationToken cancellationToken)
    {
        // A provider number or ETTN means the provider may hold the invoice: it is reconciled, never sent again.
        if (!string.IsNullOrWhiteSpace(invoice.EttnUuid) || !string.IsNullOrWhiteSpace(invoice.InvoiceNumber))
        {
            await transaction.RollbackAsync(cancellationToken);
            return StageOutcome.Stop(new InvoiceWorkspaceConfirmItemResult(confirmation.PackageId, invoice.Id, null, "BLOCKED", "REVIEW", "Faturanın sağlayıcıda numarası veya ETTN'si var; yeniden gönderilmedi. Durumu uzlaştırın."));
        }

        // Its own check failed: the frozen data itself is what is wrong, so there is nothing to compare or send of it.
        if (invoice.Status == InvoiceStatus.ValidationFailed)
        {
            if (await ProviderRefusedEveryAttemptAsync(invoice, cancellationToken))
            {
                await RetireUnsentDraftAsync(tenantId, invoice, preview.PayableTotal, afterStatement: false, correlationId, cancellationToken);
                return StageOutcome.Continue();
            }
            await transaction.RollbackAsync(cancellationToken);
            return StageOutcome.Stop(new InvoiceWorkspaceConfirmItemResult(confirmation.PackageId, invoice.Id, null, "BLOCKED", "REVIEW",
                "Bu faturanın önceki bir gönderiminin sonucu kesin değil; yeniden hazırlanmadı. Önce E-Faturam portalında faturayı arayın."));
        }

        // The preview is computed from the order as it is now; the refused draft froze the lines, totals and
        // receiver of its own day (a line cancelled since, a tax number corrected since). Sent as it is, the
        // provider would issue what the order no longer says.
        var (amountsDiffer, receiverDiffers, receiverChange) = await UnsentDraftDriftAsync(tenantId, invoice, preview, cancellationToken);
        if (amountsDiffer || receiverDiffers)
        {
            if (await ProviderRefusedEveryAttemptAsync(invoice, cancellationToken))
            {
                // Never created at the provider: the draft is set aside and drafted again below from the
                // order, checked against the preview like any new draft.
                await RetireUnsentDraftAsync(tenantId, invoice, preview.PayableTotal, afterStatement: false, correlationId, cancellationToken);
                return StageOutcome.Continue();
            }
            else if (invoice.LastErrorCode == InvoiceDeliveryPolicies.OperatorConfirmedNoRemoteInvoiceCode && (amountsDiffer || receiverChange is not null))
            {
                // Owner, 23 Dec 2026: he looked in the portal and said the earlier send issued nothing (nothing was sent since: a send
                // replaces that code), and he is approving the new content now. The provider is asked once more before the new identity.
                if (await StopRedraftAfterStatementAsync(tenantId, invoice, correlationId, cancellationToken) is { } stop)
                {
                    if (stop.Keep) await transaction.CommitAsync(cancellationToken);
                    else await transaction.RollbackAsync(cancellationToken);
                    return StageOutcome.Stop(new InvoiceWorkspaceConfirmItemResult(confirmation.PackageId, invoice.Id, null, "BLOCKED", "REVIEW", stop.Message));
                }
                await RetireUnsentDraftAsync(tenantId, invoice, preview.PayableTotal, afterStatement: true, correlationId, cancellationToken);
                return StageOutcome.Continue();
            }
            else if (amountsDiffer)
            {
                await transaction.RollbackAsync(cancellationToken);
                return StageOutcome.Stop(new InvoiceWorkspaceConfirmItemResult(confirmation.PackageId, invoice.Id, null, "BLOCKED", "REVIEW",
                    $"Kayıtlı fatura tutarları güncel önizlemeyle eşleşmiyor ve önceki gönderimin sonucu kesin değil; fatura eski tutarla gönderilmedi. {StatementWayOut}"));
            }
            else if (receiverChange is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return StageOutcome.Stop(new InvoiceWorkspaceConfirmItemResult(confirmation.PackageId, invoice.Id, null, "BLOCKED", "REVIEW",
                    $"{receiverChange} Önceki gönderimin sonucu kesin olmadığı için fatura yeni alıcıyla baştan kurulmadı, eski alıcıyla da gönderilmedi. {StatementWayOut}"));
            }
        }

        invoice.IncludeInternetSalesInfo = preview.IncludeInternetSalesInfo;
        if (preview.NoInvoiceDueAcknowledged) invoice.NoInvoiceDueAcknowledgedAt ??= timeProvider.GetUtcNow();
        // The VAT rates picked in this confirmation replace the earlier ones, for the last check before issuing.
        invoice.VatRateChoicesJson = InvoiceVatRateConflictPolicy.Write(preview.VatRateConflicts);
        // So do the returned or cancelled units he included; the draft's lines were compared with them above.
        invoice.RemovedUnitChoicesJson = InvoiceRemovedUnitChoicePolicy.Write(preview.RemovedUnits);
        invoice.UpdatedAt = timeProvider.GetUtcNow();
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        var queuedRetry = await jobCommands.EnqueueSubmitAsync(tenantId, invoice.Id, invoice.Version, $"{itemKey}:submit-retry", correlationId, bulk, cancellationToken);
        if (!queuedRetry.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);
            return StageOutcome.Stop(new InvoiceWorkspaceConfirmItemResult(confirmation.PackageId, invoice.Id, null, "BLOCKED", "SUBMIT", queuedRetry.Error!.Message));
        }
        await transaction.CommitAsync(cancellationToken);
        return StageOutcome.Stop(new InvoiceWorkspaceConfirmItemResult(confirmation.PackageId, invoice.Id, queuedRetry.Value, "QUEUED", "SUBMIT_RETRY", "Sağlayıcıdan kesin ret alınmış mevcut fatura güvenli biçimde tekrar sıraya alındı."));
    }

    // The new draft of the order, checked against the amounts the owner reviewed.
    private async Task<StageOutcome<InvoiceWorkspaceConfirmItemResult, Invoice>> DraftFromPreviewAsync(Guid tenantId, InvoiceWorkspacePreviewConfirmation confirmation,
        InvoiceWorkspacePreviewItem preview, IDbContextTransaction transaction, Guid? redraftedInvoiceId, CancellationToken cancellationToken)
    {
        // An invoice that was replaced earlier still carries this order's draft key; free it so a new draft can be created.
        var orderDraftKey = $"{OrderDraftKeyPrefix}{confirmation.OrderId:N}";
        var replacedWithKey = await db.Invoices.Where(item => item.TenantId == tenantId && item.IdempotencyKey == orderDraftKey && item.SequencePurpose == "REPLACED").ToListAsync(cancellationToken);
        foreach (var replaced in replacedWithKey) replaced.IdempotencyKey = $"replaced:{replaced.Id:N}";
        if (replacedWithKey.Count > 0) await db.SaveChangesAsync(cancellationToken);
        var created = await drafts.CreateDraftAsync(tenantId,
            new(confirmation.OrderId, confirmation.PackageId, confirmation.ProviderConnectionId, null, preview.IncludeInternetSalesInfo, preview.NoInvoiceDueAcknowledged,
                InvoiceVatRateConflictPolicy.Choices(preview.VatRateConflicts), InvoiceRemovedUnitChoicePolicy.Choices(preview.RemovedUnits)),
            orderDraftKey, cancellationToken, redraft: redraftedInvoiceId is not null);
        if (!created.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);
            if (redraftedInvoiceId is not null) db.ChangeTracker.Clear();
            return StageOutcome.Stop(new InvoiceWorkspaceConfirmItemResult(confirmation.PackageId, redraftedInvoiceId, null, "BLOCKED", "CREATE", created.Error!.Message));
        }
        var invoice = await db.Invoices.SingleAsync(item => item.TenantId == tenantId && item.Id == created.Value!.Id, cancellationToken);
        // The fiscal document must carry exactly the amounts the user just reviewed.
        if (invoice.TaxExclusiveTotal != preview.TaxExclusiveTotal || invoice.DiscountTotal != preview.DiscountTotal || invoice.TaxTotal != preview.TaxTotal || invoice.PayableTotal != preview.PayableTotal)
        {
            await transaction.RollbackAsync(cancellationToken);
            if (redraftedInvoiceId is not null) db.ChangeTracker.Clear();
            return StageOutcome.Stop(new InvoiceWorkspaceConfirmItemResult(confirmation.PackageId, redraftedInvoiceId, null, "BLOCKED", "REFRESH_PREVIEW",
                "Oluşturulan fatura tutarları önizlemeyle eşleşmedi; fatura kesilmedi. Önizlemeyi yenileyip tekrar deneyin."));
        }
        return StageOutcome.Continue(invoice);
    }

    // A draft is validated, then its submission is queued.
    private async Task<InvoiceWorkspaceConfirmItemResult> ValidateAndQueueAsync(Guid tenantId, InvoiceWorkspacePreviewConfirmation confirmation, Invoice invoice,
        IDbContextTransaction transaction, Guid? redraftedInvoiceId, string itemKey, string correlationId, bool bulk, CancellationToken cancellationToken)
    {
        if (invoice.Status is InvoiceStatus.Draft or InvoiceStatus.ValidationFailed)
        {
            var validated = await drafts.ValidateAsync(tenantId, invoice.Id, invoice.Version, cancellationToken);
            if (!validated.Succeeded || validated.Value!.Status != InvoiceStatus.Ready.ToString().ToUpperInvariant())
            {
                // A redraft that fails validation is undone: the refused draft stays retryable instead of a new one stuck in review.
                if (redraftedInvoiceId is not null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    db.ChangeTracker.Clear();
                }
                else await transaction.CommitAsync(cancellationToken);
                return new(confirmation.PackageId, redraftedInvoiceId ?? invoice.Id, null, "VALIDATION_FAILED", "REVIEW",
                    validated.Succeeded ? InvoiceIssuePolicy.DescribeValidationCode(validated.Value!.LastErrorCode)
                    : validated.Error!.Message);
            }
            invoice = await db.Invoices.SingleAsync(item => item.TenantId == tenantId && item.Id == invoice.Id, cancellationToken);
        }

        var queued = await jobCommands.EnqueueSubmitAsync(tenantId, invoice.Id, invoice.Version, $"{itemKey}:submit", correlationId, bulk, cancellationToken);
        if (!queued.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);
            if (redraftedInvoiceId is not null) db.ChangeTracker.Clear();
            return new(confirmation.PackageId, redraftedInvoiceId ?? invoice.Id, null, "BLOCKED", "SUBMIT", queued.Error!.Message);
        }
        await transaction.CommitAsync(cancellationToken);
        return redraftedInvoiceId is null
            ? new(confirmation.PackageId, invoice.Id, queued.Value, "QUEUED", "CREATE_AND_SUBMIT", "Fatura sağlayıcıya güvenli kuyruğa alındı. Kabul ve PDF hazır olduğunda platform iletimi başlayacak.")
            : new(confirmation.PackageId, invoice.Id, queued.Value, "QUEUED", "SUBMIT_RETRY", "Sağlayıcıya ulaşmamış fatura güncel siparişten yeniden kuruldu ve önizlemedeki tutarla tekrar sıraya alındı.");
    }

    // Whether a draft that was never sent still says what the preview says: its document type, totals and lines,
    // and the order's party data frozen in its receiver (ReceiverChange: what differs in the receiver the invoice carries, in words).
    private async Task<(bool AmountsDiffer, bool ReceiverDiffers, string? ReceiverChange)> UnsentDraftDriftAsync(Guid tenantId, Invoice invoice, InvoiceWorkspacePreviewItem preview, CancellationToken cancellationToken)
    {
        var lines = await InvoiceLineArrangement.StoredInPreviewOrderAsync(db, invoice, cancellationToken);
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
        string? receiverChange = null;
        try
        {
            using var snapshot = JsonDocument.Parse(receiver is null ? "{}" : partyProtector.Unprotect(receiver.ProtectedContent));
            var customer = InvoiceDeliveryPolicies.SnapshotString(snapshot.RootElement, "CustomerSnapshotJson");
            var address = InvoiceDeliveryPolicies.SnapshotString(snapshot.RootElement, "InvoiceAddressSnapshotJson");
            receiverDiffers = customer != order.CustomerSnapshotJson || address != order.InvoiceAddressSnapshotJson
                || InvoiceDeliveryPolicies.SnapshotString(snapshot.RootElement, "ShipmentAddressSnapshotJson") != order.ShipmentAddressSnapshotJson;
            // Without a frozen receiver the submission carries the order's own, the one the preview shows.
            if (receiver is not null)
                receiverChange = InvoicePreIssueCheck.DescribeReceiver(invoice.InvoiceType, customer, address, order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson);
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            // Submit stops on an unreadable receiver anyway; a fresh one from the order is the way out.
            receiverDiffers = true;
        }
        return (amountsDiffer, receiverDiffers, receiverChange);
    }

    private const string StatementWayOut = "E-Faturam portalında arayın; fatura yoksa “Sağlayıcıda Fatura Yok, Yeniden Gönder”i seçip yeni bilgilerle onaylayın.";

    // Why the owner's statement does not open the redraft after all; null when it does. Keep: what was found is stored. The
    // provider must answer "no such invoice" now, for every reference the record was sent under: found, unreadable or asked too soon after
    // the send, nothing is drafted and the record keeps its place.
    private async Task<(string Message, bool Keep)?> StopRedraftAfterStatementAsync(Guid tenantId, Invoice invoice, string correlationId, CancellationToken cancellationToken)
    {
        const string unread = "Eski faturanın E-Faturam'da olup olmadığı okunamadı; yeni fatura hazırlanmadı. Birkaç dakika sonra yeniden onaylayın.";
        var now = timeProvider.GetUtcNow();
        var attempts = await db.InvoiceSubmissionAttempts.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id)
            .Where(InvoiceBillingRules.MayHaveIssued).Select(x => new { x.Outcome, x.StartedAt }).ToListAsync(cancellationToken);
        if (attempts.Any(attempt => attempt.Outcome == "SUCCEEDED"))
            return ("Bu fatura için başarılı bir gönderim kaydı var; yeni fatura hazırlanmadı.", false);
        if (attempts.Any(attempt => !InvoiceProviderIdentityPolicy.NotFoundIsSettled(attempt.StartedAt, now)))
            return ("Önceki gönderimin üzerinden henüz beş dakika geçmedi; E-Faturam faturayı geç gösterebilir. Birkaç dakika sonra yeniden onaylayın.", false);
        if (!await jobCommands.ReadGate(tenantId, invoice.ProviderConnectionId, InvoicingCapabilities.InvoiceStatusRead, cancellationToken)) return (unread, false);
        var answer = await InvoiceReplacedDraftRead.ReadAsync(db, invoiceProvider,
            new AdapterContext(tenantId, invoice.ProviderConnectionId, correlationId, $"redraft-check:{invoice.Id:N}", now.AddMinutes(1)), invoice, cancellationToken);
        if (answer.Outcome == InvoiceReplacedDraftRead.Outcome.Unread) return (unread, false);
        if (InvoiceReplacedDraftRead.OpensTheWay(invoice, answer))
            return answer.Outcome == InvoiceReplacedDraftRead.Outcome.NotThere && await InvoiceReplacedDraftRead.SearchMissingAsync(db, tenantId, invoice.ProviderConnectionId, [invoice.Id], cancellationToken) ? (SearchFirst, false) : null;
        // The earlier send had issued it: this record is that invoice and goes on as one found by its UUID (InvoiceReconcileJob),
        // or waits for the owner when its date is not certain (InvoiceIssueDatePolicy).
        InvoiceStatusTransition.SetExternalReference(invoice, answer.Reference);
        invoice.EttnUuid ??= answer.Remote!.EttnUuid ?? InvoiceProviderIdentityPolicy.UuidToRead(answer.Reference);
        invoice.InvoiceNumber ??= answer.Remote!.InvoiceNumber;
        var dateCertain = invoice.IssuedAt is { } stamp && attempts.All(attempt => InvoiceIssueDatePolicy.SameDay(attempt.StartedAt, stamp));
        if (dateCertain) InvoiceStatusTransition.Move(invoice, InvoiceStatus.UnknownResult, InvoiceSubmissionOutcomePolicy.OutcomeUnknownCode);
        else InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, InvoiceIssueDatePolicy.IssueDateUnverifiedCode);
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        if (dateCertain) await jobCommands.AddJob(invoice, InvoicingJobTypes.InvoiceReconcile, $"found-before-redraft:{now:yyyyMMddHHmmss}", correlationId, cancellationToken);
        return ("Bu fatura E-Faturam'da kesilmiş görünüyor; yeni fatura hazırlanmadı. Mevcut faturanın durumunu bu satırdan izleyin.", true);
    }

    private const string SearchFirst = "Bu bağlantıda panel, faturanın E-Faturam'da olup olmadığını okuyamıyor; yeni fatura hazırlanmadı. "
        + "“Sağlayıcıda Fatura Yok, Yeniden Gönder”i yeniden seçin ve portalda sipariş numarasıyla aradığınızı onaylayın.";

    // Only a refusal proves the provider created nothing. An unknown or unfinished attempt may have left an invoice there
    // under this draft's local reference, so such a draft is redrafted only on the owner's statement (above).
    private async Task<bool> ProviderRefusedEveryAttemptAsync(Invoice invoice, CancellationToken cancellationToken) =>
        invoice.LastErrorCode != InvoiceDeliveryPolicies.OperatorConfirmedNoRemoteInvoiceCode
        // B14A-04: an insufficient-credit refusal counts as possibly issued too (MayHaveIssued), so it never opens a
        // redraft under a new UUID.
        && !await InvoiceBillingRules.MayBeAtProviderAsync(db, invoice, cancellationToken);

    // Sets a draft the provider holds nothing of aside (never created there, or stated by the owner and read again) so the order's one fiscal slot can take a draft built from the order as it is now.
    // Its frozen lines and receiver stay for audit (they are immutable); it leaves the sale slot like a replaced
    // invoice, and a submission still waiting for it is stopped. A running one fails on the version change.
    private async Task RetireUnsentDraftAsync(Guid tenantId, Invoice invoice, decimal previewPayable, bool afterStatement, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var needle = invoice.Id.ToString();
        var waiting = await db.IntegrationJobs
            .Where(job => job.TenantId == tenantId && (job.JobType == InvoicingJobTypes.InvoiceSubmit || job.JobType == InvoicingJobTypes.StageCapabilityProbe)
                && job.PayloadJson.Contains(needle) && (job.Status == JobStatus.Pending || job.Status == JobStatus.RetryScheduled))
            .ToListAsync(cancellationToken);
        foreach (var job in waiting)
            Jobs.JobStateMachine.Cancel(db, job, now, InvoiceWorkspaceWorkflow.RedraftedFromOrderCode, "Fatura güncel siparişten yeniden kurulduğu için eski taslağın gönderimi durduruldu.", Jobs.JobEvent.Publish);
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            Action = afterStatement ? InvoiceReplacedDraftRead.AuditAction : "INVOICE_UNSENT_DRAFT_REDRAFTED",
            TargetType = "Invoice",
            TargetId = invoice.Id.ToString("D"),
            Reason = string.Create(CultureInfo.InvariantCulture, $"{(afterStatement ? "owner-statement" : "pre-provider")}:{invoice.LastErrorCode}:payable:{invoice.PayableTotal:0.00}->{previewPayable:0.00}"),
            CorrelationId = correlationId,
            CreatedAt = now
        });
        invoice.SequencePurpose = "REPLACED";
        invoice.IdempotencyKey = $"replaced:{invoice.Id:N}";
        invoice.OrderFiscalGuarded = false;
        InvoiceStatusTransition.Move(invoice, InvoiceStatus.CancelledLocal, afterStatement ? InvoiceReplacedDraftRead.RedraftedCode : InvoiceWorkspaceWorkflow.RedraftedFromOrderCode);
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
    }
}
