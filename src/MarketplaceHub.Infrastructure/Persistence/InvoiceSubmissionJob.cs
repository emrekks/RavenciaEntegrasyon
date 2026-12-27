using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The submission job (INVOICE_SUBMIT): it ISSUES a fiscal invoice at the provider. It reads the marketplace and the taxpayer list right
// before, keeps its attempt as STARTED before the request leaves (the fence between two runs, InvoiceRunFences), records the answer
// so that an issued invoice is never lost and an open one never sent again, and queues the read of its status. Moved out of
// InvoicingJobProcessor unchanged (slice I-h); DI builds it (AddInvoicingJobClasses) on the scope's context, ports, clock and data
// protection. A run that stops throws a JobProcessingException with its result, which the processor's ProcessAsync returns.
internal sealed class InvoiceSubmissionJob(AppDbContext db, IInvoiceProviderPort provider, IInvoiceMarketplacePort marketplace, TimeProvider timeProvider,
    IDataProtectionProvider dataProtection, InvoiceFollowUpJobs followUpJobs)
{
    private readonly IDataProtector partyProtector = dataProtection.CreateProtector("MarketplaceHub.InvoicePartySnapshot.v1");

    private static readonly TimeSpan[] SubmissionSuccessSaveDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)];

    // The note a run ended with, as in InvoicingJobProcessor; reset at the start of every RunAsync.
    private JobExecutionResult? finished;

    // The invoice of the last run while it is certain that nothing of it left: no earlier request is open and the run has not made its own.
    // It changes nothing; the request that runs the job says it when the database can no longer be read (InvoiceInlineRunner).
    internal Guid? NotSentInvoiceId { get; private set; }

    // One run of the job: what its method answered, with the note it ended with, which the processor (or the stage probe) takes over.
    internal async Task<InvoiceDeliveryRun> RunAsync(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken, bool isStageCapabilityProbe = false)
    {
        finished = null;
        var succeeded = await Submit(tenantId, connectionId, payloadJson, correlationId, cancellationToken, isStageCapabilityProbe);
        return new(succeeded, null, finished);
    }

    private bool Finished(string code, string summary)
    {
        finished = JobExecutionResult.SuccessWithNote(code, summary);
        return true;
    }

    private async Task<bool> Submit(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken, bool isStageCapabilityProbe = false)
    {
        var invoice = await InvoiceJobLookups.FindInvoice(db, tenantId, payloadJson, cancellationToken);
        if (invoice is null)
            throw new JobProcessingException(JobExecutionResult.Blocked("INVOICE_SUBMIT_INVOICE_NOT_FOUND", "Fatura gönderim isteği geçerli bir fatura kaydıyla eşleşmedi. Job payloadındaki fatura kimliğini kontrol edin."));
        if (invoice.ProviderConnectionId != connectionId)
            throw new JobProcessingException(JobExecutionResult.Blocked("INVOICE_SUBMIT_CONNECTION_MISMATCH", "Faturanın sağlayıcı bağlantısı job bağlantısıyla eşleşmiyor. Faturayı doğru e-Fatura bağlantısından yeniden kuyruğa alın."));
        if (invoice.Status != InvoiceStatus.Submitting)
            return await InvoiceRunFences.IssuedByAnotherRunAsync(db, tenantId, invoice, cancellationToken)
                ? Finished(InvoiceRunFences.AlreadySubmittedCode, InvoiceRunFences.AlreadySubmittedSummary) : throw new JobProcessingException(InvoiceRunFences.StateMismatch());
        var run = new SubmissionRun { TenantId = tenantId, ConnectionId = connectionId, CorrelationId = correlationId, IsStageCapabilityProbe = isStageCapabilityProbe, Invoice = invoice };
        await SettleOpenAttempt(run, cancellationToken);
        NotSentInvoiceId = invoice.Id;
        await ReadOrder(run, cancellationToken);
        await StopWhenInvoicingIsOff(run, cancellationToken);
        using var frozenReceiver = await ReadDraft(run, cancellationToken);
        await ReadFrozenSale(run, frozenReceiver, cancellationToken);
        await StopWithoutPackageOrStore(run, cancellationToken);
        await CheckMarketplaceInvoices(run, cancellationToken);
        await CheckIssuePolicies(run, cancellationToken);
        await CheckReplacedDrafts(run, cancellationToken);
        await SettleIssueDate(run, cancellationToken);
        // Before the STARTED attempt: an invoice of a closed tenant is not left "outcome unknown" by a request that never left.
        using var write = await TenantGate.BeginWriteAsync(db, tenantId, cancellationToken);
        await StartAttempt(run, cancellationToken);
        var result = await SendToProvider(run, cancellationToken);
        return await RecordAnswer(run, result, cancellationToken);
    }

    // The last attempt is still open: its run died with the request on its way. It is settled as unknown, its UUID is read, and nothing is sent.
    private async Task SettleOpenAttempt(SubmissionRun run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var connectionId = run.ConnectionId;
        var correlationId = run.CorrelationId;
        var invoice = run.Invoice;
        var previousAttempt = await db.InvoiceSubmissionAttempts.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id)
            .OrderByDescending(x => x.AttemptNumber)
            .FirstOrDefaultAsync(cancellationToken);
        if (previousAttempt?.Outcome == "STARTED")
        {
            var uncertainNow = timeProvider.GetUtcNow();
            var staleAttempt = await db.InvoiceSubmissionAttempts.SingleAsync(x => x.TenantId == tenantId && x.Id == previousAttempt.Id, cancellationToken);
            staleAttempt.Outcome = "UNKNOWN";
            staleAttempt.ErrorCode = InvoiceSubmissionOutcomePolicy.OutcomeUnknownCode;
            staleAttempt.CompletedAt = uncertainNow;
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.UnknownResult, staleAttempt.ErrorCode);
            invoice.UpdatedAt = uncertainNow;
            invoice.BumpVersion();
            await QueueUncertainSubmissionRead(tenantId, connectionId, invoice.Id, staleAttempt, correlationId);
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.ManualReview(InvoiceSubmissionOutcomePolicy.OutcomeUnknownCode, "Önceki mali gönderim yanıtı alınmadan kesildi. Sağlayıcıdan kesin yokluk doğrulanmadan yeni mali gönderim yapılmadı."));
        }
    }

    // The order and its store.
    private async Task ReadOrder(SubmissionRun run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var invoice = run.Invoice;
        var order = await db.Orders.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Id == invoice.OrderId, cancellationToken);
        var orderConnection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == order.ConnectionId, cancellationToken);
        run.Order = order;
        run.OrderConnection = orderConnection;
    }

    // The owner switched invoicing off for the store: the invoice keeps waiting under that code.
    private async Task StopWhenInvoicingIsOff(SubmissionRun run, CancellationToken cancellationToken)
    {
        var invoice = run.Invoice;
        var orderConnection = run.OrderConnection;
        if (orderConnection is not null
            && ActiveIntegrationScope.IsMarketplace(orderConnection.PlatformCode)
            && !MarketplaceInvoiceCreationPolicy.IsEnabled(orderConnection.PlatformCode, orderConnection.SettingsJson))
        {
            InvoiceStatusTransition.SetErrorCode(invoice, MarketplaceInvoiceCreationPolicy.DisabledErrorCode);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.Blocked(MarketplaceInvoiceCreationPolicy.DisabledErrorCode, "Bu pazaryeri için fatura oluşturma izni kapalı. Bağlantı ayarlarında izin verilmeden fatura gönderilmedi."));
        }
    }

    // The draft's lines, its package and the receiver as the draft froze it; one that cannot be read stops the submission.
    private async Task<JsonDocument?> ReadDraft(SubmissionRun run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var invoice = run.Invoice;
        var lines = await db.InvoiceLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id).OrderBy(x => x.LineSequence).ToListAsync(cancellationToken);
        var package = invoice.PackageId is null ? null : await db.ShipmentPackages.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == invoice.PackageId, cancellationToken);
        var receiverSnapshot = await db.InvoicePartySnapshots.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.Role == "RECEIVER", cancellationToken);
        JsonDocument? frozenReceiver = null;
        try
        {
            if (receiverSnapshot is not null)
                frozenReceiver = JsonDocument.Parse(partyProtector.Unprotect(receiverSnapshot.ProtectedContent));
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or JsonException)
        {
            throw new JobProcessingException(JobExecutionResult.ManualReview("INVOICE_PARTY_SNAPSHOT_INVALID", "Fatura alıcı snapshot'ı okunamadı. Güncel sipariş bilgileriyle otomatik gönderim yapılmadı."));
        }
        run.Lines = lines;
        run.Package = package;
        return frozenReceiver;
    }

    // What is sent of the order and its package: as the draft froze it, the order's own where the freeze holds nothing.
    private async Task ReadFrozenSale(SubmissionRun run, JsonDocument? frozenReceiver, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var order = run.Order;
        var package = run.Package;
        var snapshotRoot = frozenReceiver?.RootElement ?? default;
        var orderNumber = SnapshotText(snapshotRoot, "OrderNumber", order.OrderNumber);
        var orderedAt = SnapshotDate(snapshotRoot, "OrderedAt", order.OrderedAt);
        var customerSnapshotJson = SnapshotText(snapshotRoot, "CustomerSnapshotJson", order.CustomerSnapshotJson);
        var invoiceAddressSnapshotJson = SnapshotText(snapshotRoot, "InvoiceAddressSnapshotJson", order.InvoiceAddressSnapshotJson);
        var shipmentAddressSnapshotJson = SnapshotText(snapshotRoot, "ShipmentAddressSnapshotJson", order.ShipmentAddressSnapshotJson);
        var fiscalDeliveryPackage = InvoiceDeliveryPolicies.ReadFiscalDeliveryPackage(snapshotRoot)
            ?? (package is null ? null : new InvoiceFiscalDeliveryPackageSnapshot(package.ExternalPackageId, package.CargoProviderExternalId,
                await InvoiceDeliveryPolicies.FiscalSentAtAsync(db, tenantId, package.Id, package.StatusOccurredAt, cancellationToken)));
        run.OrderNumber = orderNumber;
        run.OrderedAt = orderedAt;
        run.CustomerSnapshotJson = customerSnapshotJson;
        run.InvoiceAddressSnapshotJson = invoiceAddressSnapshotJson;
        run.ShipmentAddressSnapshotJson = shipmentAddressSnapshotJson;
        run.FiscalDeliveryPackage = fiscalDeliveryPackage;
    }

    // An e-Archive names its carrier and shipping date; an order whose store cannot be read is not invoiced.
    private async Task StopWithoutPackageOrStore(SubmissionRun run, CancellationToken cancellationToken)
    {
        var invoice = run.Invoice;
        var orderConnection = run.OrderConnection;
        var fiscalDeliveryPackage = run.FiscalDeliveryPackage;
        if (invoice.InvoiceType == "EARSIVFATURA"
            && !InvoiceDeliveryPolicies.IsValidFiscalDeliveryPackage(fiscalDeliveryPackage))
        {
            await BlockFiscalSubmission(invoice, "INVOICE_DELIVERY_PACKAGE_SNAPSHOT_INVALID",
                "E-Arşiv için doğrulanmış kargo firması ve gönderim tarihi bulunamadı. Fatura sağlayıcıya gönderilmedi.", cancellationToken);
        }
        if (orderConnection is null)
            await BlockFiscalSubmission(invoice, "MARKETPLACE_INVOICE_PRECHECK_FAILED", "Siparişin pazaryeri bağlantısı okunamadı; mali kesim başlatılmadı.", cancellationToken);
    }

    // Every package is read at the marketplace right before the request: only a clear "no invoice" lets the submission go on.
    private async Task CheckMarketplaceInvoices(SubmissionRun run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var correlationId = run.CorrelationId;
        var invoice = run.Invoice;
        var order = run.Order;
        var orderConnection = run.OrderConnection!;
        if (ActiveIntegrationScope.IsMarketplace(orderConnection.PlatformCode))
        {
            // Tracked: the precheck records the marketplace invoice state on these rows.
            var packages = await MarketplaceSalesService.CurrentShipmentPackages(db, db.ShipmentPackages).Where(item => item.TenantId == tenantId
                && item.OrderId == order.Id && item.Status != ShipmentPackageStatus.Cancelled)
                .OrderBy(item => item.Id).ToListAsync(cancellationToken);
            // Every package cancelled since the approval (owner, 23 Dec 2026): that is the reason, and the invoice is never sent.
            if (packages.Count == 0 && invoice.SequencePurpose == "SALE" && invoice.OriginalInvoiceId is null
                && await InvoiceNoInvoiceDueReader.EveryPackageCancelledAsync(db, tenantId, order.Id, cancellationToken))
                await BlockFiscalSubmission(invoice, InvoiceIssuePolicy.OrderCancelledForGood.Code, InvoiceIssuePolicy.OrderCancelledForGood.Message, cancellationToken);
            if (packages.Count == 0)
                await BlockFiscalSubmission(invoice, "MARKETPLACE_INVOICE_PRECHECK_FAILED", "Sipariş için kontrol edilebilir etkin paket bulunamadı; mali kesim başlatılmadı.", cancellationToken);
            // The seller marked the invoice as uploaded in the marketplace's own panel: whatever the marketplace read
            // says (Pazarama cannot read anything back), a second fiscal invoice is never issued for it.
            if (packages.Any(item => MarketplaceInvoiceStatePolicy.IsManuallyUploaded(item.ManualInvoiceStatus)))
                await BlockFiscalSubmission(invoice, "PLATFORM_INVOICE_ALREADY_PRESENT",
                    "Sipariş fatura yüklendi olarak işaretlenmiş. Yeni mali kesim yapılmadı.", cancellationToken);
            // A package the seller reopened after a cancelled invoice (n11, Pazarama, PTT AVM): what the marketplace
            // still shows is that cancelled invoice's link, not an invoice the order holds.
            var reopenedPackageIds = await MarketplaceInvoiceReopen.ReopenedPackageIdsAsync(db, tenantId, packages.Select(item => item.Id).ToArray(), cancellationToken);

            foreach (var targetPackage in packages)
            {
                var platformRead = await marketplace.QueryDeliveryAsync(
                    Context(tenantId, targetPackage.ConnectionId, correlationId, $"invoice-precheck:{invoice.Id:N}:{targetPackage.Id:N}", IntegrationOperation.Automatic),
                    InvoiceJobReadRules.WithLookup(new(targetPackage.ExternalPackageId, order.OrderNumber, InvoiceJobReadRules.ShopifyOrderGid(order.ExternalOrderId)), order, targetPackage),
                    cancellationToken);
                // Before issuing, the same unknown is the precheck's own stop (retryable from the workspace once it reads clearly).
                if (!platformRead.IsSuccess && platformRead.Error!.Code == HepsiburadaInvoiceInfoPolicy.LineInvoiceInfoMissingCode)
                    await BlockFiscalSubmission(invoice, "MARKETPLACE_INVOICE_PRECHECK_FAILED",
                        "Hepsiburada siparişinin en az bir kaleminde fatura bilgisi yok; siparişte fatura olup olmadığı bilinmediği için mali kesim başlatılmadı.", cancellationToken);
                if (!platformRead.IsSuccess)
                    await BlockFiscalSubmission(invoice, "MARKETPLACE_INVOICE_PRECHECK_FAILED",
                        $"{orderConnection.PlatformCode} siparişindeki mevcut fatura güvenle okunamadı ({platformRead.Error!.Code}); mali kesim başlatılmadı.", cancellationToken);

                var observation = platformRead.Value!;
                if (MarketplaceInvoiceStatePolicy.IsUnverified(observation.RawStatus))
                {
                    // n11 / PTT AVM: no API invoice says nothing about the seller panel, so the package keeps its state.
                    if (MarketplaceInvoiceStatePolicy.UnverifiedReadShowsInvoice(targetPackage.MarketplaceInvoiceStatus, targetPackage.ManualInvoiceStatus)
                        && !MarketplaceInvoiceReopen.Overrides(targetPackage, reopenedPackageIds))
                        await BlockFiscalSubmission(invoice, "PLATFORM_INVOICE_ALREADY_PRESENT",
                            "Siparişte pazaryeri faturası var veya fatura yüklendi olarak işaretlenmiş. Yeni mali kesim yapılmadı.", cancellationToken);
                    continue;
                }
                var observedAt = timeProvider.GetUtcNow();
                targetPackage.MarketplaceInvoiceRawStatus = observation.RawStatus;
                targetPackage.MarketplaceInvoiceStatus = MarketplaceInvoiceStatePolicy.FromRemote(
                    observation.RawStatus, invoiceNumber: observation.VerifiedInvoiceNumber, invoiceUrl: observation.VerifiedInvoiceLink);
                var explicitlyNotInvoiced = MarketplaceInvoiceStatePolicy.FromRemote(observation.RawStatus,
                    invoiceNumber: observation.VerifiedInvoiceNumber, invoiceUrl: observation.VerifiedInvoiceLink) == MarketplaceInvoiceStatus.NotInvoiced;
                var references = explicitlyNotInvoiced
                    ? (InvoiceNumber: (string?)null, InvoiceUrl: (string?)null)
                    : MarketplaceInvoiceStatePolicy.MergeReferences(
                        targetPackage.MarketplaceInvoiceNumber,
                        targetPackage.MarketplaceInvoiceUrl,
                        observation.VerifiedInvoiceNumber,
                        observation.VerifiedInvoiceLink,
                        observation.ReferencesAreAuthoritative);
                MarketplaceInvoiceReferenceHistoryRecorder.RecordPreviousReferences(
                    db, targetPackage, references.InvoiceNumber, references.InvoiceUrl, observedAt, "FISCAL_PRECHECK");
                targetPackage.MarketplaceInvoiceNumber = references.InvoiceNumber;
                targetPackage.MarketplaceInvoiceUrl = references.InvoiceUrl;
                targetPackage.MarketplaceInvoiceObservedAt = observedAt;
                targetPackage.UpdatedAt = observedAt;
                targetPackage.BumpVersion();

                var reopenedPresent = targetPackage.MarketplaceInvoiceStatus is MarketplaceInvoiceStatus.Invoiced or MarketplaceInvoiceStatus.Received
                    && MarketplaceInvoiceReopen.Overrides(targetPackage, reopenedPackageIds);
                if (!explicitlyNotInvoiced && !reopenedPresent)
                {
                    await db.SaveChangesAsync(cancellationToken);
                    var present = targetPackage.MarketplaceInvoiceStatus is MarketplaceInvoiceStatus.Invoiced or MarketplaceInvoiceStatus.Received;
                    await BlockFiscalSubmission(invoice, present ? "PLATFORM_INVOICE_ALREADY_PRESENT" : "PLATFORM_INVOICE_STATUS_NOT_CLEAR",
                        present
                            ? "Pazaryerinde fatura bulundu veya platform faturanın var olduğunu bildiriyor. Yeni mali kesim yapılmadı."
                            : "Pazaryeri açık ve güvenilir bir 'fatura yok' durumu döndürmedi. Yeni mali kesim yapılmadı.", cancellationToken);
                }
            }
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    // The last word of the issue policies: the recipient as the taxpayer list knows it now, and the order as it is now.
    private async Task CheckIssuePolicies(SubmissionRun run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var connectionId = run.ConnectionId;
        var correlationId = run.CorrelationId;
        var invoice = run.Invoice;
        var order = run.Order;
        var orderConnection = run.OrderConnection!;
        var customerSnapshotJson = run.CustomerSnapshotJson;
        var invoiceAddressSnapshotJson = run.InvoiceAddressSnapshotJson;
        // The taxpayer lookup is asked afresh right before the request: an invoice whose type no longer matches the
        // buyer's e-Invoice registration, or a buyer whose registration cannot be read now, is not sent.
        var recipient = await EInvoiceRecipientResolver.ResolveAsync(provider,
            Context(tenantId, connectionId, correlationId, $"invoice-taxpayer:{invoice.Id:N}"),
            orderConnection.PlatformCode, customerSnapshotJson, invoiceAddressSnapshotJson, fresh: true, cancellationToken);
        if (InvoiceIssuePolicy.Refusal(invoice.InvoiceType, invoice.Currency, MicroExportRule.Classify(orderConnection.PlatformCode, order.StoreFrontCode, customerSnapshotJson), recipient) is { } recipientRefusal)
            await BlockFiscalSubmission(invoice, recipientRefusal.Code, recipientRefusal.Message, cancellationToken);
        // The last check before issuing: the draft gates again on the order as it is now. Anything changed since the
        // owner's approval stops the issue and the invoice waits for a new approval; never a recomputed amount.
        if (await InvoicePreIssueCheck.CheckAsync(db, invoice, cancellationToken) is { } preIssueRefusal)
            await BlockFiscalSubmission(invoice, preIssueRefusal.Code, preIssueRefusal.Message, cancellationToken);
        // The receiver too: what is sent is the one the draft froze, so a buyer corrected since waits for a new approval.
        if (await InvoicePreIssueCheck.CheckReceiverAsync(db, invoice, customerSnapshotJson, invoiceAddressSnapshotJson, cancellationToken) is { } receiverRefusal)
            await BlockFiscalSubmission(invoice, receiverRefusal.Code, receiverRefusal.Message, cancellationToken);
        run.Recipient = recipient;
    }

    // The order's draft set aside on the owner's "Sağlayıcıda Fatura Yok" is read at the provider once more, right before the new
    // invoice is sent under its own UUID: there after all, or not readable now, nothing is sent (InvoiceReplacedDraftRead).
    private async Task CheckReplacedDrafts(SubmissionRun run, CancellationToken cancellationToken)
    {
        var (tenantId, invoice) = (run.TenantId, run.Invoice);
        if (invoice.SequencePurpose != "SALE" || invoice.OriginalInvoiceId is not null) return;
        var sentBefore = await CheckOwnEarlierSends(invoice, cancellationToken);
        var replaced = await db.Invoices.Where(x => x.TenantId == tenantId && x.OrderId == invoice.OrderId).Where(InvoiceReplacedDraftRead.ReadBeforeTheNewInvoice).ToListAsync(cancellationToken);
        foreach (var old in replaced)
        {
            var answer = await InvoiceReplacedDraftRead.ReadAsync(db, provider,
                Context(tenantId, old.ProviderConnectionId, run.CorrelationId, $"replaced-draft-check:{old.Id:N}", IntegrationOperation.Automatic), old, cancellationToken);
            var found = InvoiceReplacedDraftRead.SeenValid(old);
            if (InvoiceReplacedDraftRead.OpensTheWay(old, answer))
            {
                // The warning may have come up after the old draft was set aside (days, when this invoice stopped before its request).
                if (answer.Outcome == InvoiceReplacedDraftRead.Outcome.NotThere && string.IsNullOrWhiteSpace(old.ExternalReference)
                    && await InvoiceReplacedDraftRead.SearchMissingAsync(db, tenantId, old.ProviderConnectionId, [old.Id, invoice.Id], cancellationToken))
                    await BlockFiscalSubmission(invoice, InvoiceReplacedDraftRead.SearchRequiredCode, InvoiceReplacedDraftRead.SearchRequiredMessage, cancellationToken);
                if (found) await InvoiceReplacedDraftRead.CloseFoundAsync(db, old, answer, timeProvider.GetUtcNow(), cancellationToken);
                continue;
            }
            if (answer.Outcome == InvoiceReplacedDraftRead.Outcome.Unread)
                await BlockFiscalSubmission(invoice, InvoiceReplacedDraftRead.UnreadCode, InvoiceReplacedDraftRead.UnreadMessage, cancellationToken);
            if (!found) await InvoiceReplacedDraftRead.RecordFoundAsync(db, old, answer, timeProvider.GetUtcNow(), cancellationToken);
            await BlockFiscalSubmission(invoice, InvoiceReplacedDraftRead.FoundCode,
                answer.Outcome == InvoiceReplacedDraftRead.Outcome.NotThere ? InvoiceReplacedDraftRead.VanishedMessage
                    : sentBefore ? InvoiceReplacedDraftRead.FoundBesideASentOneMessage : InvoiceReplacedDraftRead.FoundMessage, cancellationToken);
        }
    }

    // The same word is needed for this invoice's own earlier send of unknown result: where the provider keeps its own ids, the UUID sent again
    // need not be recognised as the same invoice. A credit refusal is such a send too (InvoiceBillingRules.MayHaveIssued).
    // Answers whether there is such a send.
    private async Task<bool> CheckOwnEarlierSends(Invoice invoice, CancellationToken cancellationToken)
    {
        var uncertain = await db.InvoiceSubmissionAttempts.AsNoTracking().Where(x => x.TenantId == invoice.TenantId && x.InvoiceId == invoice.Id)
            .AnyAsync(InvoiceBillingRules.MayHaveIssued, cancellationToken);
        if (uncertain && await InvoiceReplacedDraftRead.SearchMissingAsync(db, invoice.TenantId, invoice.ProviderConnectionId, [invoice.Id], cancellationToken))
            await BlockFiscalSubmission(invoice, InvoiceReplacedDraftRead.SearchRequiredCode, InvoiceReplacedDraftRead.SearchRequiredMessage, cancellationToken);
        return uncertain;
    }

    // The date and time the invoice is issued with, or a stop when an earlier day's attempt may have issued it.
    private async Task SettleIssueDate(SubmissionRun run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var invoice = run.Invoice;
        // Stamped after the marketplace reads, right before the request: the provider prints this as the invoice date and time.
        // B14A-06: an earlier attempt that may have created the invoice under the same UUID (MayHaveIssued) dated it with
        // its own stamp. Same Istanbul day: that stamp is kept. Older: nothing is sent, neither backdated nor with a second
        // date; the owner checks the provider portal (InvoiceIssueDatePolicy).
        var possiblyIssuingCodes = await db.InvoiceSubmissionAttempts.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id)
            .Where(InvoiceBillingRules.MayHaveIssued)
            .Select(x => x.ErrorCode)
            .ToListAsync(cancellationToken);
        var earlierAttemptMayHaveIssued = possiblyIssuingCodes.Count > 0;
        var issueNow = timeProvider.GetUtcNow();
        if (InvoiceIssueDatePolicy.NeedsOwnerReview(earlierAttemptMayHaveIssued, invoice.IssuedAt, issueNow))
        {
            // An insufficient-credit refusal is an answer, not a lost one: its own sentence (second review).
            var creditRefusalOnly = possiblyIssuingCodes.All(code => code == InvoiceSubmissionOutcomePolicy.InsufficientCreditCode);
            await BlockFiscalSubmission(invoice, InvoiceIssueDatePolicy.ReviewCode(creditRefusalOnly), InvoiceIssueDatePolicy.ReviewMessage(invoice.IssuedAt!.Value, creditRefusalOnly), cancellationToken);
        }
        StampIssueTime(invoice, issueNow, earlierAttemptMayHaveIssued);
    }

    // The whole request, and the attempt that is saved as STARTED before it leaves.
    private async Task StartAttempt(SubmissionRun run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var invoice = run.Invoice;
        var orderConnection = run.OrderConnection!;
        var recipient = run.Recipient;
        var lines = run.Lines;
        var (orderNumber, orderedAt) = (run.OrderNumber, run.OrderedAt);
        var (customerSnapshotJson, invoiceAddressSnapshotJson, shipmentAddressSnapshotJson) = (run.CustomerSnapshotJson, run.InvoiceAddressSnapshotJson, run.ShipmentAddressSnapshotJson);
        var fiscalDeliveryPackage = run.FiscalDeliveryPackage;
        // The invoice UUID is chosen here, before the request, and kept on the attempt: a lost answer is settled by
        // reading this UUID at the provider, never by sending the invoice again.
        var providerUuid = InvoiceProviderIdentityPolicy.UuidFor(invoice.Id).ToString("D");
        var canonical = JsonSerializer.Serialize(new
        {
            invoice.Id,
            InvoiceUuid = providerUuid,
            invoice.InvoiceType,
            invoice.Currency,
            invoice.PayableTotal,
            invoice.Note,
            invoice.IncludeInternetSalesInfo,
            recipient.TargetAlias,
            IssuedAt = invoice.IssuedAt ?? invoice.UpdatedAt,
            MarketplacePlatformCode = orderConnection.PlatformCode,
            MarketplaceDisplayName = orderConnection.DisplayName,
            MarketplaceExternalStoreId = orderConnection.ExternalStoreId,
            MarketplaceEnvironment = orderConnection.Environment,
            Order = new { OrderNumber = orderNumber, OrderedAt = orderedAt, CustomerSnapshotJson = customerSnapshotJson, InvoiceAddressSnapshotJson = invoiceAddressSnapshotJson, ShipmentAddressSnapshotJson = shipmentAddressSnapshotJson },
            Package = fiscalDeliveryPackage,
            Lines = lines.Select(x => new { x.LineSequence, x.DescriptionSnapshot, x.SkuSnapshot, x.UnitSnapshot, x.Quantity, x.UnitPrice, x.DiscountAmount, x.VatRate, x.VatAmount, x.LineTotal })
        });
        var hash = InvoiceJobReadRules.Hash(canonical); var started = timeProvider.GetUtcNow();
        var attempt = new InvoiceSubmissionAttempt
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            InvoiceId = invoice.Id,
            AttemptNumber = await NextAttempt(tenantId, invoice.Id, cancellationToken),
            RequestHash = hash,
            Outcome = "STARTED",
            ExternalReference = providerUuid,
            StartedAt = started
        };
        // A Submitting invoice with an error code means "refused, nothing in flight" (retryable in the
        // workspace); an automatic retry that reaches this point is in flight again, so the code goes.
        InvoiceStatusTransition.ClearError(invoice);
        db.InvoiceSubmissionAttempts.Add(attempt);
        // The fence before the request (scale plan A5, 11 Dec 2026; InvoiceRunFences): the STARTED save moves the version, so a
        // run whose invoice another run (or the owner) changed since it read it, an in-flight STARTED included, fails here.
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        run.ProviderUuid = providerUuid;
        run.Canonical = canonical;
        run.RequestHash = hash;
        run.Started = started;
        run.Attempt = attempt;
    }

    // The fiscal request. No answer, whatever the reason, leaves the invoice uncertain: its UUID is read, it is never sent again by itself.
    private async Task<AdapterResult<InvoiceSubmissionResult>> SendToProvider(SubmissionRun run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var connectionId = run.ConnectionId;
        var correlationId = run.CorrelationId;
        var invoice = run.Invoice;
        var attempt = run.Attempt;
        var isStageCapabilityProbe = run.IsStageCapabilityProbe;
        var (canonical, hash) = (run.Canonical, run.RequestHash);
        var context = Context(tenantId, connectionId, correlationId, invoice.IdempotencyKey) with { IsStageCapabilityProbe = isStageCapabilityProbe };

        NotSentInvoiceId = null;
        AdapterResult<InvoiceSubmissionResult> result;
        try
        {
            result = await provider.SubmitAsync(context, new(invoice.Id, invoice.Id.ToString("N"), invoice.InvoiceType, invoice.Currency, canonical, hash), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            MarkSubmissionUnknown(invoice, attempt, "INVOICE_SUBMISSION_CANCELLED");
            await QueueUncertainSubmissionRead(tenantId, connectionId, invoice.Id, attempt, correlationId);
            await db.SaveChangesAsync(CancellationToken.None);
            throw new JobProcessingException(JobExecutionResult.ManualReview(InvoiceSubmissionOutcomePolicy.OutcomeUnknownCode, "Mali fatura isteği sırasında bağlantı kesildi. Dış sonuç doğrulanmadan yeniden gönderilmedi."));
        }
        catch (Exception)
        {
            MarkSubmissionUnknown(invoice, attempt, "INVOICE_SUBMISSION_TRANSPORT_UNKNOWN");
            await QueueUncertainSubmissionRead(tenantId, connectionId, invoice.Id, attempt, correlationId);
            await db.SaveChangesAsync(CancellationToken.None);
            throw new JobProcessingException(JobExecutionResult.ManualReview(InvoiceSubmissionOutcomePolicy.OutcomeUnknownCode, "Mali sağlayıcı isteğinin sonucu kesinleşmedi. Dış sonuç doğrulanmadan yeniden gönderilmedi."));
        }
        return result;
    }

    // What the provider answered: issued (saved whatever happens meanwhile), still open, or refused.
    private async Task<bool> RecordAnswer(SubmissionRun run, AdapterResult<InvoiceSubmissionResult> result, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var connectionId = run.ConnectionId;
        var correlationId = run.CorrelationId;
        var invoice = run.Invoice;
        var attempt = run.Attempt;
        var (providerUuid, started) = (run.ProviderUuid, run.Started);
        attempt.CompletedAt = timeProvider.GetUtcNow();
        if (result.IsSuccess)
        {
            attempt.Outcome = "SUCCEEDED"; attempt.ExternalReference = result.Value!.ExternalReference; attempt.RemoteRequestId = result.Value.RemoteRequestId;
            ApplySubmissionSuccess(invoice, result.Value, started);
            // From here on the provider holds the invoice: nothing may be cancelled before its reference is saved.
            await QueueStatusRead(tenantId, connectionId, invoice.Id, "after-submit", correlationId);
            var saved = await SaveSubmissionSuccess(tenantId, connectionId, invoice, result.Value, started, correlationId);
            await RecordUuidMismatchAsync(tenantId, connectionId, invoice.InvoiceNumber, providerUuid, result.Value.ExternalReference);
            if (!saved)
                throw new JobProcessingException(JobExecutionResult.ManualReview(InvoiceSubmissionOutcomePolicy.StateChangedCode,
                    "Sağlayıcı faturayı oluşturdu ancak fatura kaydı bu sırada başka bir işlemle değişti. Sağlayıcı referansı gönderim denemesinde saklandı; fatura incelenmeli.", result.Value.RemoteRequestId));
            return true;
        }
        else
        {
            var error = result.Error!;
            if (InvoiceSubmissionOutcomePolicy.IsOutcomeUnknown(error))
            {
                MarkSubmissionUnknown(invoice, attempt, error.Code);
                attempt.ErrorClass = error.Class.ToString();
                attempt.RemoteRequestId = error.RemoteRequestId;
                // An unreadable 2xx answer may still name the invoice: its UUID is kept and the invoice is read by it,
                // which settles the result (accepted, refused or still pending) without sending anything again.
                if (result.Value is { } partial && !string.IsNullOrWhiteSpace(partial.ExternalReference))
                {
                    await RecordUuidMismatchAsync(tenantId, connectionId, partial.InvoiceNumber, providerUuid, partial.ExternalReference, saveNow: false);
                    attempt.ExternalReference = partial.ExternalReference;
                    InvoiceStatusTransition.SetExternalReference(invoice, partial.ExternalReference);
                    invoice.EttnUuid ??= partial.EttnUuid;
                    invoice.InvoiceNumber ??= partial.InvoiceNumber;
                    await QueueStatusRead(tenantId, connectionId, invoice.Id, "after-submit", correlationId);
                }
                else
                    await QueueUncertainSubmissionRead(tenantId, connectionId, invoice.Id, attempt, correlationId);
                await db.SaveChangesAsync(CancellationToken.None);
                throw new JobProcessingException(JobExecutionResult.ManualReview(InvoiceSubmissionOutcomePolicy.OutcomeUnknownCode,
                    "Sağlayıcı yanıtı mali faturanın oluşup oluşmadığını kesinleştirmedi. Aynı fatura yeniden gönderilmedi.", error.RemoteRequestId));
            }
            attempt.Outcome = "FAILED";
            attempt.ErrorClass = error.Class.ToString();
            attempt.ErrorCode = error.Code;
            attempt.RemoteRequestId = error.RemoteRequestId;
            InvoiceStatusTransition.Move(invoice, error.Class switch
            {
                AdapterErrorClass.Validation => InvoiceStatus.Rejected,
                AdapterErrorClass.ContractViolation or AdapterErrorClass.InternalBug => InvoiceStatus.ManualReview,
                _ => InvoiceStatus.Submitting
            }, error.Code);
        }
        invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion();
        try { await db.SaveChangesAsync(cancellationToken); }
        // Stopped here, the refusal is stored all the same, as every other answer of the provider: left STARTED, it would read as an
        // unknown outcome.
        catch (OperationCanceledException) { await db.SaveChangesAsync(CancellationToken.None); }
        if (!result.IsSuccess) throw JobProcessingException.FromAdapter(result.Error!);
        return true;
    }

    // The invoice date is the moment it is actually sent: nothing has reached the provider yet, so a date
    // left from the draft or an earlier refused try is replaced. Once the provider holds it, it never changes; nor while an
    // earlier attempt of the same Istanbul day may have created it (B14A-06; an older one is stopped before this).
    internal static void StampIssueTime(Invoice invoice, DateTimeOffset now, bool earlierAttemptMayHaveIssued = false)
    {
        if (!string.IsNullOrWhiteSpace(invoice.ExternalReference)) return;
        if (InvoiceIssueDatePolicy.KeepsEarlierStamp(earlierAttemptMayHaveIssued, invoice.IssuedAt, now)) return;
        invoice.IssuedAt = now;
        invoice.UpdatedAt = now;
    }

    private void ApplySubmissionSuccess(Invoice invoice, InvoiceSubmissionResult submitted, DateTimeOffset started)
    {
        InvoiceStatusTransition.SetExternalReference(invoice, submitted.ExternalReference); invoice.InvoiceNumber = submitted.InvoiceNumber; invoice.EttnUuid = submitted.EttnUuid;
        invoice.IssuedAt ??= started; InvoiceStatusTransition.Move(invoice, InvoiceStatus.Submitted, null);
        invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion();
    }

    // The provider has issued the invoice. If its reference, number and ETTN are not saved, the next run finds the
    // attempt STARTED and marks the invoice UnknownResult: the reference is lost and a resubmission could issue a
    // second fiscal invoice. So the save ignores cancellation and is retried on a database fault or a concurrent
    // change; each retry reloads the invoice and applies the result again only while the invoice still waits for it
    // (Submitting, or UnknownResult set meanwhile), never over another reference or a later state. False: the invoice
    // moved on, and only the attempt (which keeps the provider's reference) was saved.
    private async Task<bool> SaveSubmissionSuccess(Guid tenantId, Guid connectionId, Invoice invoice, InvoiceSubmissionResult submitted, DateTimeOffset started, string correlationId)
    {
        for (var retry = 0; ; retry++)
        {
            try
            {
                if (retry > 0)
                {
                    // A failed save keeps its changes, but the commit may still have happened: start again from the
                    // stored invoice and let the reconcile job's deduplication see whether it was already queued.
                    foreach (var queued in db.ChangeTracker.Entries<IntegrationJob>().Where(x => x.State == EntityState.Added).ToList())
                        queued.State = EntityState.Detached;
                    var entry = db.Entry(invoice);
                    await entry.ReloadAsync(CancellationToken.None);
                    if (entry.State == EntityState.Detached) return false;
                    var stored = string.Equals(invoice.ExternalReference, submitted.ExternalReference, StringComparison.Ordinal);
                    // The commit had happened: the save's outbox event is stored with the invoice, and its key would refuse it at every try.
                    if (stored)
                        foreach (var announced in db.ChangeTracker.Entries<IntegrationOutboxEvent>().Where(x => x.State == EntityState.Added).ToList())
                            announced.State = EntityState.Detached;
                    if (!stored && invoice.Status is (InvoiceStatus.Submitting or InvoiceStatus.UnknownResult) && string.IsNullOrWhiteSpace(invoice.ExternalReference))
                    {
                        ApplySubmissionSuccess(invoice, submitted, started);
                        stored = true;
                    }
                    if (stored)
                        await QueueStatusRead(tenantId, connectionId, invoice.Id, "after-submit", correlationId);
                }
                await db.SaveChangesAsync(CancellationToken.None);
                return string.Equals(invoice.ExternalReference, submitted.ExternalReference, StringComparison.Ordinal);
            }
            catch (DbUpdateException exception) when (InvoiceProviderIdentityConflict.Matches(exception))
            {
                await SaveProviderIdentityConflict(invoice, submitted);
                throw new JobProcessingException(JobExecutionResult.ManualReview(InvoiceProviderIdentityConflict.Code, InvoiceProviderIdentityConflict.Message, submitted.RemoteRequestId));
            }
            catch (Exception exception) when (retry < SubmissionSuccessSaveDelays.Length
                && exception is DbUpdateException or System.Data.Common.DbException or TimeoutException or InvalidOperationException)
            {
                await Task.Delay(SubmissionSuccessSaveDelays[retry], CancellationToken.None);
            }
        }
    }

    // The provider issued the invoice but answered with a number or ETTN another invoice holds (VERITABANI-DAGITIM-11).
    // The invoice keeps the provider's reference, so it counts as issued and is never sent again, and goes to the
    // owner's review without the number and ETTN that clash; the attempt keeps the answer. No status read is queued:
    // it would meet the same clash.
    private async Task SaveProviderIdentityConflict(Invoice invoice, InvoiceSubmissionResult submitted)
    {
        foreach (var queued in db.ChangeTracker.Entries<IntegrationJob>().Where(x => x.State == EntityState.Added).ToList())
            queued.State = EntityState.Detached;
        var entry = db.Entry(invoice);
        await entry.ReloadAsync(CancellationToken.None);
        if (entry.State == EntityState.Detached) return;
        if (string.IsNullOrWhiteSpace(invoice.ExternalReference)) InvoiceStatusTransition.SetExternalReference(invoice, submitted.ExternalReference);
        InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, InvoiceProviderIdentityConflict.Code);
        invoice.UpdatedAt = timeProvider.GetUtcNow();
        invoice.BumpVersion();
        await db.SaveChangesAsync(CancellationToken.None);
    }

    // Queues the status read of an invoice the provider holds or may hold, in the save that records the answer, never after it: a stop
    // between the two would leave the invoice without a read. Its lookups (is the key taken, which lane) never stand in the way of
    // that save: when they fail the read is queued without them. The key is this answer's own, so only a save that stored the
    // answer too can have taken it, and the unique index then refuses this one.
    private async Task QueueStatusRead(Guid tenantId, Guid connectionId, Guid invoiceId, string suffix, string correlationId)
    {
        try
        {
            await followUpJobs.EnqueueAutomaticJob(tenantId, connectionId, invoiceId, InvoicingJobTypes.InvoiceReconcile, suffix, correlationId, CancellationToken.None);
        }
        catch (Exception exception) when (exception is System.Data.Common.DbException or InvalidOperationException or TimeoutException)
        {
            followUpJobs.AddAutomaticJob(tenantId, connectionId, invoiceId, InvoicingJobTypes.InvoiceReconcile, suffix, correlationId, submitPriority: null);
        }
    }

    // Queues the read of the UUID an uncertain attempt sent (InvoiceReconcile settles it by a status read, never by
    // sending again). Only this job reads that UUID: the panel asks for a status by the provider's reference.
    private async Task QueueUncertainSubmissionRead(Guid tenantId, Guid connectionId, Guid invoiceId, InvoiceSubmissionAttempt attempt, string correlationId)
    {
        if (InvoiceProviderIdentityPolicy.UuidToRead(attempt.ExternalReference) is null) return;
        await QueueStatusRead(tenantId, connectionId, invoiceId, $"after-uncertain:{attempt.AttemptNumber}", correlationId);
    }

    // A provider reference other than the UUID sent: a lasting warning on the provider connection (scan D-2). After a
    // saved success it is saved on its own, so a failure here never stands in the way of the submission's record; on
    // the uncertain path (saveNow false) it goes with that path's own save.
    private async Task RecordUuidMismatchAsync(Guid tenantId, Guid connectionId, string? invoiceNumber, string sentUuid, string? answeredReference, bool saveNow = true)
    {
        if (InvoiceProviderIdentityPolicy.Matches(sentUuid, answeredReference)) return;
        try
        {
            var key = InvoiceProviderIdentityPolicy.UuidMismatchIssueKey(connectionId);
            var now = timeProvider.GetUtcNow();
            var summary = InvoiceProviderIdentityPolicy.UuidMismatchSummary(invoiceNumber, sentUuid, answeredReference!);
            var issue = await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.DedupeKey == key, CancellationToken.None);
            if (issue is null)
                db.OperationalIssues.Add(new OperationalIssue
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    DedupeKey = key,
                    Code = InvoiceProviderIdentityPolicy.UuidMismatchIssueCode,
                    Summary = summary,
                    Status = IssueStatus.Open,
                    FirstSeenAt = now,
                    LastSeenAt = now,
                    OccurrenceCount = 1
                });
            else
            {
                issue.Summary = summary; issue.Status = IssueStatus.Open; issue.LastSeenAt = now; issue.OccurrenceCount++;
            }
            if (saveNow) await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception exception) when (exception is System.Data.Common.DbException or DbUpdateException or InvalidOperationException)
        {
            // The submission is recorded already; the warning is raised again by the next mismatching answer.
        }
    }

    private void MarkSubmissionUnknown(Invoice invoice, InvoiceSubmissionAttempt attempt, string errorCode)
    {
        var now = timeProvider.GetUtcNow();
        attempt.Outcome = "UNKNOWN";
        attempt.ErrorCode = errorCode;
        attempt.CompletedAt = now;
        InvoiceStatusTransition.Move(invoice, InvoiceStatus.UnknownResult, errorCode);
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
    }

    private async Task BlockFiscalSubmission(Invoice invoice, string errorCode, string message, CancellationToken cancellationToken)
    {
        InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, errorCode);
        invoice.UpdatedAt = timeProvider.GetUtcNow();
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        throw new JobProcessingException(JobExecutionResult.Blocked(errorCode, message));
    }

    private async Task<int> NextAttempt(Guid tenantId, Guid invoiceId, CancellationToken cancellationToken) => await db.InvoiceSubmissionAttempts.CountAsync(x => x.TenantId == tenantId && x.InvoiceId == invoiceId, cancellationToken) + 1;

    // The adapter context of a call, as InvoicingJobProcessor.Context builds it (two minutes from the clock's now).
    private AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string idempotencyKey, IntegrationOperation operation = IntegrationOperation.Manual) =>
        new(tenantId, connectionId, correlationId, idempotencyKey, timeProvider.GetUtcNow().AddMinutes(2), Operation: operation);

    private static string SnapshotText(JsonElement root, string property, string fallback) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;

    private static DateTimeOffset SnapshotDate(JsonElement root, string property, DateTimeOffset fallback) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : fallback;

    // One submission as it moves through the steps: what the job names and what each step leaves for the next.
    private sealed class SubmissionRun
    {
        public required Guid TenantId { get; init; }
        public required Guid ConnectionId { get; init; }
        public required string CorrelationId { get; init; }
        public required bool IsStageCapabilityProbe { get; init; }
        public required Invoice Invoice { get; init; }
        public Order Order { get; set; } = null!;
        public PlatformConnection? OrderConnection { get; set; }
        public List<InvoiceLine> Lines { get; set; } = null!;
        public ShipmentPackage? Package { get; set; }
        public string OrderNumber { get; set; } = null!;
        public DateTimeOffset OrderedAt { get; set; }
        public string CustomerSnapshotJson { get; set; } = null!;
        public string InvoiceAddressSnapshotJson { get; set; } = null!;
        public string ShipmentAddressSnapshotJson { get; set; } = null!;
        public InvoiceFiscalDeliveryPackageSnapshot? FiscalDeliveryPackage { get; set; }
        public EInvoiceRecipientDecision Recipient { get; set; } = null!;
        public string ProviderUuid { get; set; } = null!;
        public string Canonical { get; set; } = null!;
        public string RequestHash { get; set; } = null!;
        public DateTimeOffset Started { get; set; }
        public InvoiceSubmissionAttempt Attempt { get; set; } = null!;
    }
}
