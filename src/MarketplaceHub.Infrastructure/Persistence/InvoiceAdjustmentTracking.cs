using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

/// <summary>
/// Follow-up work once a sale invoice no longer matches the order: the order was cancelled or a return was
/// accepted after issuing, or the invoice was cancelled at the provider while the marketplace still holds
/// its link. Nothing here writes to a provider or marketplace; it records what the operator must do.
/// </summary>
internal static class InvoiceAdjustmentTracking
{
    public const string AdjustmentRequiredCode = "INVOICE_ADJUSTMENT_REQUIRED";
    public const string LinkRevocationRequiredCode = "INVOICE_MARKETPLACE_LINK_REVOCATION_REQUIRED";
    // Delivery state of a link that a cancelled invoice left on the marketplace. Nothing removes it on its own:
    // the operator removes a Trendyol link from the invoice detail ("Fatura Linkini Kaldır"), and removes the other
    // marketplaces' links in their seller panels (MarketplaceInvoiceLinkRevocationPolicy).
    public const string RevocationRequiredStatus = MarketplaceInvoiceLinkRevocationPolicy.Required;

    private const string AdjustmentIssueKeyPrefix = "invoice-adjustment:";
    public static string AdjustmentIssueKey(Guid invoiceId) => $"{AdjustmentIssueKeyPrefix}{invoiceId:N}";
    public static string LinkRevocationIssueKey(Guid invoiceId) => $"invoice-link-revocation:{invoiceId:N}";
    public static string ReturnDocumentIssueKey(Guid invoiceId) => $"invoice-return-document:{invoiceId:N}";

    /// <summary>
    /// Issued sale invoices whose order changed after issuing (owner's rules of 5 Nov 2026):
    /// - the order was cancelled, or every invoiced line was returned (approved): AdjustmentRequired as before
    ///   (e-Arşiv cancellation or a return invoice), which also stops the invoice's delivery;
    /// - only some lines were returned (an approved claim, or the approved lines of a claim decided in part): the
    ///   invoice keeps its status and is still delivered; the returned lines get their own note, "İade Belgesi
    ///   Gerekli", shown on the invoice. Nothing is cancelled and nothing is written to a provider or marketplace.
    /// </summary>
    public static async Task<int> FlagAdjustmentsAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var returnedStatuses = DashboardRevenuePolicy.ReturnedStatuses;
        // A withdrawn return leaves no trace on the order (its claim is deleted): the invoices with an open note are looked at all the same.
        var noted = (await db.OperationalIssues.AsNoTracking()
                .Where(issue => issue.TenantId == tenantId && issue.Status != IssueStatus.Resolved
                    && (issue.Code == AdjustmentRequiredCode || issue.Code == InvoiceReturnAdjustmentPolicy.ReturnDocumentRequiredCode))
                .Select(issue => issue.DedupeKey).ToListAsync(cancellationToken))
            .Select(key => Guid.TryParseExact(key[(key.LastIndexOf(':') + 1)..], "N", out var id) ? id : Guid.Empty).ToArray();
        var candidates = await (from invoice in db.Invoices
                                join order in db.Orders on new { invoice.TenantId, Id = invoice.OrderId } equals new { order.TenantId, order.Id }
                                where invoice.TenantId == tenantId
                                    && invoice.SequencePurpose == "SALE"
                                    && invoice.OriginalInvoiceId == null
                                    && invoice.ExternalReference != null
                                    && (invoice.Status == InvoiceStatus.Accepted || invoice.Status == InvoiceStatus.MarketplacePending
                                        || invoice.Status == InvoiceStatus.MarketplaceFailed || invoice.Status == InvoiceStatus.Completed
                                        || invoice.Status == InvoiceStatus.ManualReview)
                                    && (order.DerivedStatus == "CANCELLED" || order.DerivedStatus == "CANCELED" || noted.Contains(invoice.Id)
                                        || returnedStatuses.Contains(order.DerivedStatus)
                                        || db.ReturnClaims.Any(claim => claim.TenantId == tenantId && claim.OrderId == order.Id && claim.Status != ReturnClaimStatus.Cancelled)
                                        // D-1: a line cancelled in part or returned on the marketplace (no claim needed), or a
                                        // package that came back, also changes what the invoice should hold.
                                        || db.OrderLines.Any(line => line.TenantId == tenantId && line.OrderId == order.Id && (line.CancelledQuantity > 0 || line.ReturnedQuantity > 0))
                                        || db.ShipmentPackages.Any(package => package.TenantId == tenantId && package.OrderId == order.Id && package.Status == ShipmentPackageStatus.Returned)
                                        || db.PackageLineAllocations.Any(allocation => allocation.TenantId == tenantId && allocation.ReturnedQuantity > 0
                                            && db.OrderLines.Any(line => line.TenantId == tenantId && line.Id == allocation.OrderLineId && line.OrderId == order.Id)))
                                select new { Invoice = invoice, order.OrderNumber })
            .ToListAsync(cancellationToken);
        var flagged = 0;
        foreach (var candidate in candidates)
        {
            var invoice = candidate.Invoice;
            var sale = await InvoiceSaleMeasure.ReadAsync(db, invoice, cancellationToken);
            if (sale.Ended)
            {
                if (InvoiceStateMachine.CanTransition(invoice.Status, InvoiceStatus.AdjustmentRequired) && invoice.Status != InvoiceStatus.AdjustmentRequired)
                {
                    InvoiceStatusTransition.Move(invoice, InvoiceStatus.AdjustmentRequired, AdjustmentRequiredCode);
                    invoice.UpdatedAt = now;
                    invoice.BumpVersion();
                    await UpsertIssueAsync(db, tenantId, AdjustmentIssueKey(invoice.Id), AdjustmentRequiredCode,
                        AdjustmentSummary(candidate.OrderNumber, EndedWords(sale), invoice), now, cancellationToken);
                    await ResolveIssueAsync(db, tenantId, ReturnDocumentIssueKey(invoice.Id), now, cancellationToken);
                    flagged++;
                    continue;
                }
                // An invoice in review belongs to the owner (InvoiceDeliveryGuardPolicy.BackgroundMayMove): it keeps its
                // status, and the issued invoice (it has its provider reference) gets the adjustment notice instead.
                if (invoice.Status == InvoiceStatus.ManualReview)
                {
                    if (await UpsertIssueIfChangedAsync(db, tenantId, AdjustmentIssueKey(invoice.Id), AdjustmentRequiredCode,
                            $"{candidate.OrderNumber} siparişi fatura kesildikten sonra {EndedWords(sale)}. {invoice.InvoiceNumber ?? "Kesilen"} faturası incelemede; e-Arşiv iptali veya iade faturası gerekli.", now, cancellationToken))
                        flagged++;
                    continue;
                }
                if (sale.Cancelled) continue;
            }
            if (await NoteReturnedPartAsync(db, invoice, candidate.OrderNumber, sale, now, cancellationToken)) flagged++;
        }
        return flagged;
    }

    /// <summary>
    /// L06-1 (26 Dec 2026): an invoice that waits in AdjustmentRequired has its open "Fatura Düzeltme Gerekli" record. FlagAdjustmentsAsync
    /// writes the record only as it moves the invoice, so one closed for its age by the rule before 24 Dec 2026 (or lost since) never came back.
    /// It goes back to how it stood, not up as a new problem: the same record, with the owner's "Görüldü", its first sighting and its open
    /// count kept (IssueRecorder.Reopen would clear the mark and count another open), and nothing is written to the bell or the phone. A record
    /// the owner closed (ResolvedUser, or his mark on the invoice under İncelenecekler) stays closed. Run after LiftAdjustmentsAsync: an invoice that
    /// is valid again needs none. Says how many records it put back.
    /// </summary>
    public static async Task<int> KeepAdjustmentNotesOpenAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // The unsaved moves of the same scan count: an invoice just lifted is still AdjustmentRequired in the database.
        var waiting = (await db.Invoices
                .Where(invoice => invoice.TenantId == tenantId && invoice.SequencePurpose == "SALE" && invoice.OriginalInvoiceId == null && invoice.Status == InvoiceStatus.AdjustmentRequired)
                .ToListAsync(cancellationToken))
            .Where(invoice => invoice.Status == InvoiceStatus.AdjustmentRequired).ToList();
        if (waiting.Count == 0) return 0;
        var ids = waiting.Select(invoice => (Guid?)invoice.Id).ToArray();
        var reason = InvoiceProblemNoticePolicy.StateCode(InvoiceProblemNoticePolicy.State.AdjustmentRequired);
        var marked = (await db.InvoiceReviewMarks.AsNoTracking()
                .Where(mark => mark.TenantId == tenantId && ids.Contains(mark.InvoiceId)).Select(mark => new { mark.InvoiceId, mark.ReasonKey }).ToListAsync(cancellationToken))
            .Where(mark => InvoiceReviewPolicy.ReasonOf(mark.ReasonKey) == reason).Select(mark => mark.InvoiceId!.Value).ToHashSet();
        var notes = await new IssueRecorder(db).ByPrefixAsync(tenantId, AdjustmentRequiredCode, AdjustmentIssueKeyPrefix, cancellationToken);
        var restored = 0;
        foreach (var invoice in waiting.Where(invoice => !marked.Contains(invoice.Id)))
        {
            if (notes.TryGetValue(AdjustmentIssueKey(invoice.Id), out var note))
            {
                if (note.Status != IssueStatus.Resolved || note.ResolutionKind == OperationalIssueKinds.ResolvedUser) continue;
                note.Status = IssueStatus.Open;
                note.ResolutionKind = null;
                note.ResolvedAt = null;
                note.LastSeenAt = now;
            }
            else
            {
                // Written anew only with a reason that can be read now: a sale that cannot be measured gets no invented one.
                var sale = await InvoiceSaleMeasure.ReadAsync(db, invoice, cancellationToken);
                if (!sale.Ended) continue;
                var orderNumber = await db.Orders.AsNoTracking().Where(order => order.TenantId == tenantId && order.Id == invoice.OrderId).Select(order => order.OrderNumber).SingleAsync(cancellationToken);
                await UpsertIssueAsync(db, tenantId, AdjustmentIssueKey(invoice.Id), AdjustmentRequiredCode,
                    AdjustmentSummary(orderNumber, EndedWords(sale), invoice), now, cancellationToken);
            }
            restored++;
        }
        return restored;
    }

    private static string EndedWords(InvoiceSaleMeasure sale) =>
        sale.Cancelled ? "iptal edildi" : sale.CancelledUnits > 0 ? "tüm ürünleri iptal ya da iade edildi" : "tüm ürünlerinin iadesi kabul edildi";

    private static string AdjustmentSummary(string orderNumber, string reason, Invoice invoice) =>
        $"{orderNumber} siparişi fatura kesildikten sonra {reason}. {invoice.InvoiceNumber ?? "Kesilen"} faturası için e-Arşiv iptali veya iade faturası gerekli.";

    private const string DeliveryGoesOnWords = "pazaryerine iletilmeye devam ediyor";
    private const string DeliveredWords = "pazaryerine iletildi";

    // The note's words without the difference between "on its way" and "delivered": the delivery finishing is no new return, so a
    // note the owner marked handled (InvoiceWorkspaceReader.ReturnDocumentKey) stays handled. The words are those of the notes
    // written before "delivered" was said, so their marks hold too.
    internal static string SameSituation(string summary) =>
        summary.Replace($"faturası iptal edilmedi ve {DeliveredWords};", $"faturası iptal edilmedi ve {DeliveryGoesOnWords};", StringComparison.Ordinal);

    // The notes of an invoice whose order still sells (part of) it: what an earlier scan noted of more than that no longer holds, and the
    // returned part gets "İade Belgesi Gerekli". While a return cannot be read (InvoiceSaleMeasure.Clear) an earlier note stays as it is
    // and none is opened beside it; a return that is known opens the first one all the same. True when a note opened or changed.
    private static async Task<bool> NoteReturnedPartAsync(AppDbContext db, Invoice invoice, string orderNumber, InvoiceSaleMeasure sale, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (tenantId, adjustmentKey, returnKey) = (invoice.TenantId, AdjustmentIssueKey(invoice.Id), ReturnDocumentIssueKey(invoice.Id));
        if (!sale.Clear)
        {
            if (sale.Scope == InvoiceReturnScope.None
                || await db.OperationalIssues.AsNoTracking().AnyAsync(issue => issue.TenantId == tenantId && (issue.DedupeKey == adjustmentKey || issue.DedupeKey == returnKey), cancellationToken)) return false;
        }
        else if (sale.Scope != InvoiceReturnScope.Full) await ResolveIssueAsync(db, tenantId, adjustmentKey, now, cancellationToken);
        if (sale.Scope == InvoiceReturnScope.None)
        {
            await ResolveIssueAsync(db, tenantId, returnKey, now, cancellationToken);
            return false;
        }
        var what = sale.CancelledUnits > 0
            ? $"{sale.Titles.Count} ürün iptal ya da iade edildi ({sale.CancelledUnits.ToString("0.##", System.Globalization.CultureInfo.GetCultureInfo("tr-TR"))} adet iptal)"
            : $"{sale.Titles.Count} ürünün iadesi kabul edildi";
        // Units the owner knowingly included came back before the invoice (InvoiceRemovedUnitChoicePolicy): the note does not say "after".
        var summary = $"{orderNumber} siparişinde {(invoice.RemovedUnitChoicesJson is null ? "fatura kesildikten sonra " : string.Empty)}{what}"
            + (sale.Titles.Count > 0 ? $" ({string.Join(", ", sale.Titles.Take(5))}{(sale.Titles.Count > 5 ? ", …" : string.Empty)})" : string.Empty)
            + $". {invoice.InvoiceNumber ?? "Kesilen"} faturası iptal edilmedi ve {(invoice.Status switch { InvoiceStatus.ManualReview => "incelemede", InvoiceStatus.Completed => DeliveredWords, _ => DeliveryGoesOnWords })}; iade edilen ürünler için iade belgesi (gider pusulası veya iade faturası) gerekli.";
        // An open note that differs only in whether the marketplace has the link yet gets the current words; it is the same situation,
        // so it is not recorded as seen again.
        if (await db.OperationalIssues.FirstOrDefaultAsync(issue => issue.TenantId == tenantId && issue.DedupeKey == returnKey, cancellationToken) is { Status: IssueStatus.Open } open
            && open.Code == InvoiceReturnAdjustmentPolicy.ReturnDocumentRequiredCode && SameSituation(open.Summary) == SameSituation(summary))
        {
            open.Summary = summary;
            return false;
        }
        // The owner marked this very note handled (Faturalar › İncelenecekler, InvoiceReviewPolicy): it stays resolved while
        // it says the same; a new return changes the note, which is a new situation and opens it again. The mark outlives the
        // note: retention deletes a resolved note after a month, and the same situation is still the one he handled.
        var markedKey = InvoiceWorkspaceReader.ReturnDocumentKey(summary);
        if (await db.InvoiceReviewMarks.AsNoTracking().AnyAsync(mark => mark.TenantId == tenantId && mark.InvoiceId == invoice.Id && mark.ReasonKey == markedKey, cancellationToken)
            && (await db.OperationalIssues.AsNoTracking().Where(issue => issue.TenantId == tenantId && issue.DedupeKey == returnKey)
                    .Select(issue => new { issue.Status, issue.Summary }).FirstOrDefaultAsync(cancellationToken) is not { } note
                || note.Status == IssueStatus.Resolved && SameSituation(note.Summary) == SameSituation(summary)))
            return false;
        return await UpsertIssueIfChangedAsync(db, tenantId, returnKey, InvoiceReturnAdjustmentPolicy.ReturnDocumentRequiredCode, summary, now, cancellationToken);
    }

    /// <summary>
    /// What becomes of a link the marketplace dropped (16 Dec 2026). Off: E-Faturam or the buyer refused the invoice, or its sale has ended
    /// (what FlagAdjustmentsAsync moves an invoice to AdjustmentRequired for, true here also before its next scan). Waits: what the order
    /// says cannot be read (InvoiceSaleMeasure.Clear). Due: the sale stands; also the link of a partial return (owner, 5 Nov 2026). Reads
    /// the saved order.
    /// </summary>
    public static async Task<DroppedLink> DroppedLinkAsync(AppDbContext db, Invoice invoice, CancellationToken cancellationToken)
    {
        if (invoice.Status == InvoiceStatus.Rejected) return DroppedLink.Off;
        var sale = await InvoiceSaleMeasure.ReadAsync(db, invoice, cancellationToken);
        return sale.Ended ? DroppedLink.Off : sale.Clear ? DroppedLink.Due : DroppedLink.Waits;
    }

    /// <summary>
    /// The way back from FlagAdjustmentsAsync, by the same measure (16 Dec 2026): the order sells at least part of the invoice again (the
    /// return was rejected or withdrawn after it was accepted), so the invoice is valid and goes back to what its deliveries say. Answers
    /// the invoices whose link the marketplace dropped meanwhile and an order read held back (DroppedLinkAsync): the caller queues it.
    /// The invoice of a refused cancellation kept its own status while its link was held back; it is here for that link only. An order that
    /// cannot be read (InvoiceSaleMeasure.Clear) and an invoice with a line that names no order line leave the invoice as it is. A return
    /// that shrank to a part of the invoice gets its "İade Belgesi Gerekli" here, in the same scan.
    /// InvoiceStateMachine names no such move: it would let the status read and the delivery jobs make it as well.
    /// </summary>
    public static async Task<IReadOnlyList<Invoice>> LiftAdjustmentsAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var waiting = await db.Invoices
            .Where(invoice => invoice.TenantId == tenantId && invoice.SequencePurpose == "SALE" && invoice.OriginalInvoiceId == null
                && (invoice.Status == InvoiceStatus.AdjustmentRequired
                    || invoice.Status == InvoiceStatus.CancellationRejected
                        && db.MarketplaceDeliveryStates.Any(state => state.TenantId == tenantId && state.InvoiceId == invoice.Id && state.Status == "REVOKED"))
                && db.InvoiceLines.Any(line => line.TenantId == tenantId && line.InvoiceId == invoice.Id)
                && !db.InvoiceLines.Any(line => line.TenantId == tenantId && line.InvoiceId == invoice.Id && line.OrderLineId == null))
            .ToListAsync(cancellationToken);
        var dropped = new List<Invoice>();
        foreach (var invoice in waiting)
        {
            var sale = await InvoiceSaleMeasure.ReadAsync(db, invoice, cancellationToken);
            if (sale.Ended || !sale.Clear) continue;
            var packageIds = await InvoiceDeliveryRecoveryRules.DeliveryTargetPackages(db, tenantId, invoice).Select(package => package.Id).ToListAsync(cancellationToken);
            var deliveries = await db.MarketplaceDeliveryStates.AsNoTracking()
                .Where(state => state.TenantId == tenantId && state.InvoiceId == invoice.Id && state.PackageId != null && packageIds.Contains(state.PackageId.Value))
                .Select(state => new { PackageId = state.PackageId!.Value, state.Status, state.ErrorCode, state.UpdatedAt }).ToListAsync(cancellationToken);
            var revoked = deliveries.Any(state => state.Status == "REVOKED");
            if (invoice.Status == InvoiceStatus.CancellationRejected && !revoked) continue;
            var open = deliveries.Where(state => state.Status != "CONFIRMED").ToList();
            var failed = open.FirstOrDefault(state => state.Status is "FAILED" or "RETRYABLE_FAILURE");
            var (status, code) =
                MarketplaceInvoiceDeliveryEvidencePolicy.AllTargetsConfirmed(packageIds, deliveries.Where(state => state.Status == "CONFIRMED").Select(state => state.PackageId)) ? (InvoiceStatus.Completed, null)
                : revoked ? (InvoiceStatus.MarketplacePending, InvoiceDeliveryRecoveryPolicy.MarketplaceInvoiceNotPresentErrorCode)
                : deliveries.Count == 0 ? (InvoiceStatus.Accepted, null)
                : failed is not null ? (InvoiceStatus.MarketplaceFailed, failed.ErrorCode)
                : (InvoiceStatus.MarketplacePending, open.FirstOrDefault()?.ErrorCode);
            // A tried link that was unsent when the tenant was closed is the owner's to send, from his review (TenantReopening). So is a package
            // of a partly sent invoice whose own send never began.
            var tried = deliveries.Where(state => TenantReopening.TriedStates.Contains(state.Status)).ToList();
            var held = (tried.Count > 0 || deliveries.Count > 0 && packageIds.Except(deliveries.Select(state => state.PackageId)).Any())
                && await TenantReopening.LeftUnsentAsync(db, invoice, tried.Count > 0 ? tried.Min(state => state.UpdatedAt) : invoice.CreatedAt, cancellationToken);
            if (held) TenantReopening.ToReview(invoice, now);
            else
            {
                InvoiceStatusTransition.Move(invoice, status, code);
                invoice.UpdatedAt = now;
                invoice.BumpVersion();
            }
            var orderNumber = await db.Orders.AsNoTracking().Where(order => order.TenantId == tenantId && order.Id == invoice.OrderId).Select(order => order.OrderNumber).SingleAsync(cancellationToken);
            await NoteReturnedPartAsync(db, invoice, orderNumber, sale, now, cancellationToken);
            if (revoked && !held) dropped.Add(invoice);
        }
        return dropped;
    }

    // The note is written once and again only when it says something new (a scan every half hour would otherwise
    // count it up on every run).
    private static async Task<bool> UpsertIssueIfChangedAsync(AppDbContext db, Guid tenantId, string key, string code, string summary, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var issue = db.OperationalIssues.Local.FirstOrDefault(item => item.TenantId == tenantId && item.DedupeKey == key)
            ?? await db.OperationalIssues.SingleOrDefaultAsync(item => item.TenantId == tenantId && item.DedupeKey == key, cancellationToken);
        if (issue is not null && issue.Status == IssueStatus.Open && issue.Code == code && issue.Summary == summary) return false;
        await UpsertIssueAsync(db, tenantId, key, code, summary, now, cancellationToken);
        return true;
    }

    // The open "İade Belgesi Gerekli" notes of the given invoices, by invoice id (shown on the invoice detail and row).
    public static async Task<IReadOnlyDictionary<Guid, string>> ReturnDocumentNotesAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid> invoiceIds, CancellationToken cancellationToken)
    {
        if (invoiceIds.Count == 0) return new Dictionary<Guid, string>();
        var keys = invoiceIds.Distinct().ToDictionary(ReturnDocumentIssueKey, id => id);
        var keyList = keys.Keys.ToArray();
        var issues = await db.OperationalIssues.AsNoTracking()
            .Where(issue => issue.TenantId == tenantId && keyList.Contains(issue.DedupeKey) && issue.Status != IssueStatus.Resolved)
            .Select(issue => new { issue.DedupeKey, issue.Summary })
            .ToListAsync(cancellationToken);
        return issues.ToDictionary(issue => keys[issue.DedupeKey], issue => issue.Summary);
    }

    /// <summary>
    /// After the provider cancelled an invoice, every marketplace link that was sent (or may have been sent)
    /// for it must be removed; until then a new invoice is blocked by the marketplace precheck.
    /// </summary>
    public static async Task<int> MarkLinkRevocationRequiredAsync(AppDbContext db, Invoice invoice, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var states = await db.MarketplaceDeliveryStates
            .Where(state => state.TenantId == invoice.TenantId && state.InvoiceId == invoice.Id
                && (state.Status == "CONFIRMED" || state.Status == "SUBMITTED" || state.Status == "CONFIRMATION_RETRYABLE" || state.Status == "UNKNOWN" || state.Status == "STARTED"
                    // An uncertain delivery reopened for its resend (SettleUncertainDeliveryAsync) whose resend a gate
                    // stopped: the first send may have reached the marketplace (scan 2 Dec 2026, SF-4). Not on PTT AVM,
                    // which reopens it only after its order read said the invoice is not there.
                    || state.Status == "RETRYABLE_FAILURE" && state.ErrorCode == InvoiceDeliveryAutoRetryPolicy.UncertainResendCode
                        && !db.PlatformConnections.Any(connection => connection.TenantId == state.TenantId && connection.Id == state.ConnectionId && connection.PlatformCode == PlatformCodes.PttAvm)))
            .ToListAsync(cancellationToken);
        foreach (var state in states)
            AppendDeliveryHistory(db, state, RevocationRequiredStatus, state.ExternalReference, LinkRevocationRequiredCode, now);
        await CancelPendingDeliveryJobsAsync(db, invoice.TenantId, invoice.Id, now, cancellationToken);
        if (states.Count > 0)
            await UpsertIssueAsync(db, invoice.TenantId, LinkRevocationIssueKey(invoice.Id), LinkRevocationRequiredCode,
                $"{invoice.InvoiceNumber ?? "Fatura"} sağlayıcıda iptal edildi ancak pazaryerine iletilen fatura bağlantısı duruyor. Fatura detayındaki “Pazaryeri Fatura Linkleri” bölümünden kaldırın veya oradaki adımları izleyin; kaldırılmadan yeni fatura iletilemez.", now, cancellationToken);
        await ResolveIssueAsync(db, invoice.TenantId, AdjustmentIssueKey(invoice.Id), now, cancellationToken);
        // A cancelled invoice needs no return document either, and the scan no longer looks at it to close the note.
        await ResolveIssueAsync(db, invoice.TenantId, ReturnDocumentIssueKey(invoice.Id), now, cancellationToken);
        return states.Count;
    }

    /// <summary>
    /// Cancels the invoice's marketplace delivery jobs that have not started (Pending or RetryScheduled) once the invoice
    /// is being cancelled or its links must come off. A leased job keeps its lease (the worker owns it); the delivery
    /// itself refuses a cancelled invoice and a state in link removal (InvoiceDeliveryGuardPolicy).
    /// </summary>
    public static async Task<int> CancelPendingDeliveryJobsAsync(AppDbContext db, Guid tenantId, Guid invoiceId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Every delivery job is keyed "{type}:{invoiceId}:..." (panel, automatic, recovery), so the key prefix finds them.
        var keyPrefix = $"{InvoicingJobTypes.MarketplaceDelivery}:{invoiceId}:";
        var jobs = await db.IntegrationJobs
            .Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery
                && job.JobDedupKey.StartsWith(keyPrefix)
                && (job.Status == JobStatus.Pending || job.Status == JobStatus.RetryScheduled))
            .ToListAsync(cancellationToken);
        foreach (var job in jobs)
            Jobs.JobStateMachine.Cancel(db, job, now, InvoiceDeliveryGuardPolicy.CancelledJobCode, "Fatura iptal sürecine girdiği için pazaryeri teslimi durduruldu.", Jobs.JobEvent.Publish);
        return jobs.Count;
    }

    // Closes the link revocation issue once no link of the invoice is left to remove (tracked changes included).
    public static async Task ResolveLinkRevocationIfDoneAsync(AppDbContext db, Guid tenantId, Guid invoiceId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var states = await db.MarketplaceDeliveryStates.Where(state => state.TenantId == tenantId && state.InvoiceId == invoiceId).ToListAsync(cancellationToken);
        if (states.Any(state => MarketplaceInvoiceLinkRevocationPolicy.IsOpen(state.Status))) return;
        await ResolveIssueAsync(db, tenantId, LinkRevocationIssueKey(invoiceId), now, cancellationToken);
    }
    public static MarketplaceDelivery AppendDeliveryHistory(AppDbContext db, MarketplaceDeliveryState state, string status, string? externalReference, string? errorCode, DateTimeOffset now)
    {
        var sequence = state.AttemptNumber + 1;
        var entry = new MarketplaceDelivery
        {
            Id = Guid.CreateVersion7(),
            TenantId = state.TenantId,
            InvoiceId = state.InvoiceId,
            ConnectionId = state.ConnectionId,
            PackageId = state.PackageId,
            AttemptNumber = sequence,
            IdempotencyKey = $"delivery-event:{state.Id:N}:{sequence}",
            ExternalIdempotencyKey = state.ExternalIdempotencyKey,
            RequestHash = state.RequestHash,
            DeliveryType = state.DeliveryType,
            Status = status,
            ExternalReference = externalReference ?? state.ExternalReference,
            ErrorCode = errorCode,
            CreatedAt = now,
            CompletedAt = status == "STARTED" ? null : now
        };
        db.MarketplaceDeliveries.Add(entry);
        state.AttemptNumber = sequence;
        state.Status = status;
        state.ExternalReference = entry.ExternalReference;
        state.ErrorCode = errorCode;
        state.CompletedAt = status is "FAILED" or "CONFIRMED" ? now : null;
        state.UpdatedAt = now;
        state.BumpVersion();
        return entry;
    }

    // ISLEYICI-12 point 5: the shared IssueRecorder. A resolve here stamps LastSeenAt only, as it always did.
    private static Task UpsertIssueAsync(AppDbContext db, Guid tenantId, string key, string code, string summary, DateTimeOffset now, CancellationToken cancellationToken) =>
        new IssueRecorder(db).RecordAsync(tenantId, key, code, summary, now, cancellationToken);

    private static Task ResolveIssueAsync(AppDbContext db, Guid tenantId, string key, DateTimeOffset now, CancellationToken cancellationToken) =>
        new IssueRecorder(db).ResolveAsync(tenantId, key, now, cancellationToken, IssueResolveStamps.LastSeenAt);
}

internal enum DroppedLink { Due, Off, Waits }
