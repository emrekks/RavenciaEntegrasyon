using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

/// <summary>
/// Owner, 23 Dec 2026 ("Onayımla Yeniden Açılsın"): an invoice whose earlier send has no certain result and whose order changed
/// since is drafted again, under a new record and so a new UUID, only after his "Sağlayıcıda Fatura Yok" and his new approval.
/// His word may be wrong or too early, so the provider is read by everything the old record was sent or answered under: before
/// the old draft is set aside (InvoiceWorkspaceConfirmedIssue), right before the new invoice is sent (InvoiceSubmissionJob), and
/// once a day for InvoiceProviderRejectionPolicy.RejectedReplacementWatch afterwards (InvoiceRejectedReplacementWatch,
/// InvoiceReconcileJob). Status reads only. An old invoice that turns up keeps its own record; it never touches the new one. Once
/// found, only a read that says it is cancelled or faulty opens the way again (Outcome.Void); a later "not found" does not.
/// </summary>
internal static class InvoiceReplacedDraftRead
{
    // The audit action of such a replacement (its time starts the daily watch) and the code the set-aside draft keeps.
    internal const string AuditAction = "INVOICE_REDRAFTED_AFTER_OWNER_STATEMENT";
    internal const string RedraftedCode = "INVOICE_REDRAFTED_AFTER_OWNER_STATEMENT";
    // The provider holds the set-aside draft's invoice after all: on that record (the owner's review) and on the new one it stopped.
    internal const string FoundCode = InvoiceReplacedDraftPolicy.FoundCode;
    // The read right before the new invoice's request failed: nothing was sent, the owner tries again.
    internal const string UnreadCode = InvoiceReplacedDraftPolicy.UnreadCode;
    internal const string SearchRequiredCode = InvoiceReplacedDraftPolicy.SearchRequiredCode;

    internal const string FoundMessage = "Bu siparişin eski faturası E-Faturam'da kesilmiş görünüyor. İki fatura oluşmasın diye yeni fatura gönderilmedi. "
        + "Eski fatura işinizi görüyorsa Faturalar'da Eski Faturayı Kullan'ı seçin; geçersizse E-Faturam portalında iptal edip Tekrar Dene'yi seçin.";
    // The new invoice was sent once too: "Eski Faturayı Kullan" is not offered (InvoiceOldInvoiceAdoption).
    internal const string FoundBesideASentOneMessage = "Bu siparişin eski faturası E-Faturam'da kesilmiş görünüyor ve yeni fatura da gönderilmiş olabilir. Yeni fatura yeniden gönderilmedi. "
        + "E-Faturam portalında iki faturaya bakın; fazla olanı portalda iptal edin, sonra Tekrar Dene'yi seçin.";
    internal const string UnreadMessage = "Bu siparişin eski faturasının E-Faturam'da olup olmadığı okunamadı; yeni fatura gönderilmedi. Birkaç dakika sonra Tekrar Dene'yi seçin.";

    internal const string VanishedMessage = "Bu siparişin eski faturası daha önce E-Faturam'da görünmüştü, şimdi bulunamıyor. İptal edildiği okunmadığı için yeni fatura gönderilmedi. "
        + "E-Faturam portalında eski faturayı kontrol edin.";

    internal const string SearchRequiredMessage = "E-Faturam bu bağlantıda faturaları kendi kimliğiyle kaydediyor; önceki gönderimin fatura oluşturup oluşturmadığını panel okuyamaz. "
        + "Fatura gönderilmedi. E-Faturam portalında sipariş numarasıyla arayın; fatura yoksa “Sağlayıcıda Fatura Yok, Yeniden Gönder”i, ardından Tekrar Dene'yi seçin.";

    // NotThere: the provider knows none of the references. Void: it holds the invoice cancelled, or a document it calls faulty for
    // certain; no valid invoice. Found: any other answer.
    internal enum Outcome { NotThere, Void, Found, Unread }

    // The provider showed the replaced record as a valid invoice: a set-aside draft that turned up, or a refused one it reads as accepted now.
    internal static bool SeenValid(Invoice invoice) => invoice.LastErrorCode is FoundCode or InvoiceProviderRejectionPolicy.RejectedNowAcceptedCode;

    // Whether the record may give way to a new invoice: never by "not found" once the provider showed the invoice.
    internal static bool OpensTheWay(Invoice invoice, Answer answer) =>
        answer.Outcome == Outcome.Void || answer.Outcome == Outcome.NotThere && !SeenValid(invoice);

    // The replaced records of an order read once more right before its new invoice is sent: the set-aside drafts, and the documents
    // E-Faturam called faulty (29, 405), since nothing says that answer is final. A cancelled or buyer-rejected (105) one is not read.
    internal static readonly System.Linq.Expressions.Expression<Func<Invoice, bool>> ReadBeforeTheNewInvoice = x => x.SequencePurpose == "REPLACED"
        && (x.LastErrorCode == RedraftedCode || x.LastErrorCode == FoundCode || x.LastErrorCode == InvoiceProviderRejectionPolicy.RejectedNowAcceptedCode
            || x.Status == InvoiceStatus.Rejected && x.ExternalReference != null && (x.LastErrorCode == "REMOTE_STATUS_29" || x.LastErrorCode == "REMOTE_STATUS_405"));

    // K2-5: where E-Faturam keeps its own ids "not found" is no proof, so the way rests on the owner's word alone, and that word must be a
    // search by the order number (it may have been given before the panel learned this of the connection). One such last word on any of the
    // order's given records is enough.
    internal static async Task<bool> SearchMissingAsync(AppDbContext db, Guid tenantId, Guid providerConnectionId, IReadOnlyList<Guid> invoiceIds, CancellationToken cancellationToken)
    {
        if (!await InvoiceBillingRules.ProviderKeepsOwnIdAsync(db, tenantId, providerConnectionId, cancellationToken)) return false;
        foreach (var target in invoiceIds.Select(id => id.ToString("D")))
            if (await db.AuditLogs.AsNoTracking().Where(log => log.TenantId == tenantId && log.Action == InvoiceOwnerStatements.NoRemoteInvoiceAuditAction && log.TargetId == target)
                    .OrderByDescending(log => log.Id).Select(log => log.Reason).FirstOrDefaultAsync(cancellationToken) == InvoiceOwnerStatements.SearchedByOrderNumberReason) return false;
        return true;
    }

    internal sealed record Answer(Outcome Outcome, string? Reference = null, InvoiceRemoteStatus? Remote = null, AdapterError? Error = null);

    internal static async Task<Answer> ReadAsync(AppDbContext db, IInvoiceProviderPort provider, AdapterContext context, Invoice invoice, CancellationToken cancellationToken)
    {
        // The UUID every send of the record carries, and what the provider answered under instead, if it did.
        var answered = await db.InvoiceSubmissionAttempts.AsNoTracking()
            .Where(attempt => attempt.TenantId == invoice.TenantId && attempt.InvoiceId == invoice.Id && attempt.ExternalReference != null)
            .Select(attempt => attempt.ExternalReference!).ToListAsync(cancellationToken);
        var references = answered.Append(InvoiceProviderIdentityPolicy.UuidFor(invoice.Id).ToString("D"))
            .Append(invoice.ExternalReference ?? string.Empty)
            .Where(reference => !string.IsNullOrWhiteSpace(reference)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Answer? voided = null;
        foreach (var reference in references)
        {
            var read = await provider.QueryStatusAsync(context, new(reference, InvoiceProviderIdentityPolicy.UuidToRead(reference), invoice.InvoiceType), cancellationToken);
            if (!read.IsSuccess)
            {
                if (read.Error!.Code == InvoiceProviderIdentityPolicy.NotFoundAtProviderCode) continue;
                return new(Outcome.Unread, reference, Error: read.Error);
            }
            var remote = read.Value!;
            if (string.Equals(remote.CanonicalStatus, "CANCELLED", StringComparison.Ordinal)
                || InvoiceProviderRejectionPolicy.AllowsReissue(remote.CanonicalStatus, remote.RawStatus, remote.GibStatus, invoice.InvoiceType))
            {
                // A record that has the provider's own reference is settled by that invoice only, not by another of its references.
                if (string.IsNullOrWhiteSpace(invoice.ExternalReference) || string.Equals(reference, invoice.ExternalReference, StringComparison.OrdinalIgnoreCase)) voided ??= new(Outcome.Void, reference, remote);
                continue;
            }
            return new(Outcome.Found, reference, remote);
        }
        return voided ?? new(Outcome.NotThere);
    }

    // A found old invoice the provider now reads as cancelled (or faulty): its record leaves the owner's review, and its notice closes.
    internal static async Task CloseFoundAsync(AppDbContext db, Invoice invoice, Answer voided, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (string.Equals(voided.Remote!.CanonicalStatus, "CANCELLED", StringComparison.Ordinal)) InvoiceStatusTransition.Move(invoice, InvoiceStatus.Cancelled, null);
        else InvoiceStatusTransition.Move(invoice, InvoiceStatus.Rejected, $"REMOTE_STATUS_{voided.Remote.RawStatus}");
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        await InvoiceProblemNotices.RecordAsync(db, [new InvoiceProblemNotices.Change(invoice.TenantId, invoice.Id, invoice.OrderId, null, invoice.Status, invoice.LastErrorCode, invoice.ExternalReference,
            [(InvoiceProblemNoticePolicy.State.ReviewRequired, new InvoiceProblemNoticePolicy.Closing("Eski Fatura Artık Geçerli Değil", "Eski fatura E-Faturam'da iptal ya da hatalı görünüyor.", PanelNotificationSeverities.Success))])]);
    }

    // The set-aside draft's invoice turned up: its own record takes the provider's reference and goes to the owner's review with
    // a notice (the record left the order's sale slot, so the bell does not watch it by itself). The new invoice is not touched.
    internal static async Task RecordFoundAsync(AppDbContext db, Invoice invoice, Answer found, DateTimeOffset now, CancellationToken cancellationToken)
    {
        InvoiceStatusTransition.SetExternalReference(invoice, found.Reference);
        invoice.EttnUuid ??= found.Remote!.EttnUuid ?? InvoiceProviderIdentityPolicy.UuidToRead(found.Reference);
        invoice.InvoiceNumber ??= found.Remote!.InvoiceNumber;
        InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, FoundCode);
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        await InvoiceProblemNotices.RecordAsync(db, [new InvoiceProblemNotices.Change(invoice.TenantId, invoice.Id, invoice.OrderId, InvoiceProblemNoticePolicy.State.ReviewRequired,
            invoice.Status, invoice.LastErrorCode, invoice.ExternalReference, [], EnteredProblem: true)]);
    }
}
