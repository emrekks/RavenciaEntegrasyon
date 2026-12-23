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
/// InvoiceReconcileJob). Status reads only. An old invoice that turns up keeps its own record; it never touches the new one.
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

    internal const string FoundMessage = "Bu siparişin eski faturası E-Faturam'da kesilmiş görünüyor. İki fatura oluşmasın diye yeni fatura gönderilmedi. "
        + "E-Faturam portalında eski faturayı kontrol edin; geçersizse portalda iptal edip Tekrar Dene'yi seçin.";
    internal const string UnreadMessage = "Bu siparişin eski faturasının E-Faturam'da olup olmadığı okunamadı; yeni fatura gönderilmedi. Birkaç dakika sonra Tekrar Dene'yi seçin.";

    internal enum Outcome { NotThere, Found, Unread }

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
        foreach (var reference in references)
        {
            var read = await provider.QueryStatusAsync(context, new(reference, InvoiceProviderIdentityPolicy.UuidToRead(reference), invoice.InvoiceType), cancellationToken);
            if (!read.IsSuccess)
            {
                if (read.Error!.Code == InvoiceProviderIdentityPolicy.NotFoundAtProviderCode) continue;
                return new(Outcome.Unread, reference, Error: read.Error);
            }
            // Cancelled, or a document the provider calls faulty for certain: no valid invoice. Every other answer is one.
            var remote = read.Value!;
            if (string.Equals(remote.CanonicalStatus, "CANCELLED", StringComparison.Ordinal)
                || InvoiceProviderRejectionPolicy.AllowsReissue(remote.CanonicalStatus, remote.RawStatus, remote.GibStatus, invoice.InvoiceType)) continue;
            return new(Outcome.Found, reference, remote);
        }
        return new(Outcome.NotThere);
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
