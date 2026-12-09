using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// E-Faturam 105 (InvoiceProblemNoticePolicy.BuyerRejectedCode): the buyer rejected the commercial invoice. The panel cuts no new
// one; the owner settles it with the buyer and adds the new invoice as a manual document (Faturalar › Manuel Fatura Ekle).
// That document is the order's sale invoice from then on, so the rejected record steps aside as a refused record replaced by
// the owner does (InvoicingWorkspaceWorkflow.ReplaceCancelledInvoiceAsync, B14A-05): SequencePurpose REPLACED, the order's
// fiscal slot freed, its status and the provider's code kept (it was never accepted, so it is not recorded as cancelled),
// with an audit row. A REPLACED record is no sale invoice for the lists, counters, reports and the "invoiced" state.
public static class BuyerRejectedInvoices
{
    public const string SetAsideAuditAction = "INVOICE_SET_ASIDE_AFTER_BUYER_REJECTION";
    // A manual document that would set such a record aside is the owner's or an administrator's decision.
    public const string ElevatedRequiredCode = "PERMISSION_DENIED";
    public const string ElevatedRequiredMessage = "Alıcının reddettiği faturanın yerine manuel belge eklemek yalnız sahip ve yöneticiler içindir; belge kaydedilmedi.";

    /// <summary>The order's sale records that are a buyer's rejection (they do not block a manual document).</summary>
    public static IQueryable<Invoice> OfOrder(AppDbContext db, Guid tenantId, Guid orderId) =>
        db.Invoices.Where(x => x.TenantId == tenantId && x.OrderId == orderId && x.OriginalInvoiceId == null && x.SequencePurpose == "SALE"
            && x.Status == InvoiceStatus.Rejected && x.LastErrorCode == InvoiceProblemNoticePolicy.BuyerRejectedCode);

    /// <summary>Sets the order's buyer-rejected sale records aside in the caller's unit of work; returns them.</summary>
    public static async Task<IReadOnlyList<Invoice>> SetAsideAsync(AppDbContext db, Guid tenantId, Guid orderId, Guid? actorUserId, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var rejected = await OfOrder(db, tenantId, orderId).ToListAsync(cancellationToken);
        foreach (var invoice in rejected)
        {
            invoice.SequencePurpose = "REPLACED";
            invoice.IdempotencyKey = $"replaced:{invoice.Id:N}";
            invoice.OrderFiscalGuarded = false;
            invoice.UpdatedAt = now;
            invoice.BumpVersion();
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = actorUserId,
                Action = SetAsideAuditAction,
                TargetType = "Invoice",
                TargetId = invoice.Id.ToString("D"),
                Reason = $"buyer-rejected-manual-document:{invoice.InvoiceNumber}",
                CorrelationId = correlationId,
                CreatedAt = now
            });
        }
        return rejected;
    }

    /// <summary>After the save: the set-aside records' "could not be issued" notices close (they left the sale slot, so no later
    /// save of theirs closes them), as the owner's replacement of a refused invoice closes its notice.</summary>
    public static Task CloseNoticesAsync(AppDbContext db, IReadOnlyList<Invoice> setAside) =>
        setAside.Count == 0 ? Task.CompletedTask
            : InvoiceProblemNotices.RecordAsync(db, setAside.Select(invoice => new InvoiceProblemNotices.Change(invoice.TenantId, invoice.Id, invoice.OrderId, null, default, null, null,
                [(InvoiceProblemNoticePolicy.State.CreationRefused, new InvoiceProblemNoticePolicy.Closing("Manuel Fatura Eklendi",
                    "Alıcının reddettiği fatura kenara alındı; siparişin faturası artık eklenen manuel belge.", PanelNotificationSeverities.Info))])).ToList());
}
