using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MarketplaceHub.Infrastructure.Persistence;

// The append-only and immutable rows a save may add but not change or delete (audit log, order status history, invoice snapshots,
// delivery attempts, …), checked by the AppendOnlyGuard step of every save (SaveHooks.Pipeline) before anything is written. Moved out
// of AppDbContext on 17 Dec 2026 with its single-pass rewrite.
internal static class AppendOnlyRows
{
    // The messages of the append-only rules, in the order the rules are checked: when a save breaks several, the first rule's message
    // is the one thrown (AppendOnlyGuardTests pins every rule, state and message).
    private static readonly string[] AppendOnlyMessages =
    [
        "Audit log is append-only.",
        "Order status history is append-only.",
        "Product change entries are append-only.",
        "Invoice lines are immutable snapshots.",
        "Invoice party snapshots are immutable.",
        "Invoice documents are immutable.",
        "Invoice submission attempts are append-only.",
        "Marketplace delivery attempts are append-only.",
        "Marketplace invoice reference history is append-only.",
    ];

    // One pass over the tracker (one change detection when it is on) instead of one Entries<T>() scan per rule: a save tracking
    // thousands of rows paid nine full scans here (17 Dec 2026, up to 338 ms on live). Only changed and deleted rows can break a
    // rule; the lowest broken rule is thrown after the pass, so the message is the one the rule order gives.
    public static void Check(ChangeTracker changeTracker)
    {
        var broken = int.MaxValue;
        foreach (var entry in changeTracker.Entries())
        {
            if (entry.State is not (EntityState.Modified or EntityState.Deleted)) continue;
            var rule = BrokenRule(entry);
            if (rule < broken) broken = rule;
        }
        if (broken != int.MaxValue) throw new InvalidOperationException(AppendOnlyMessages[broken]);

        // The rule a changed or deleted row breaks (its index in AppendOnlyMessages), else int.MaxValue.
        static int BrokenRule(EntityEntry entry) => entry.Entity switch
        {
            AuditLog _ => 0,
            OrderStatusHistory _ => 1,
            // A product change entry may be deleted, never changed.
            ProductChangeEntry _ when entry.State == EntityState.Modified => 2,
            // ReturnDecision is the mutable lifecycle snapshot for a queued external
            // action. Its evidence and audit records remain immutable; the decision
            // itself must transition through its processing states.
            InvoiceLine _ => 3,
            InvoicePartySnapshot _ => 4,
            InvoiceDocument _ when entry.State == EntityState.Deleted || !IsMissingLinkFill(entry) => 5,
            // An attempt is written as STARTED before the provider call and completed exactly once with its outcome; after that it is immutable.
            InvoiceSubmissionAttempt _ when entry.State == EntityState.Deleted || !WasStarted(entry) => 6,
            MarketplaceDelivery _ => 7,
            MarketplaceInvoiceReferenceHistory _ => 8,
            _ => int.MaxValue,
        };

        static bool WasStarted(EntityEntry entry) =>
            string.Equals(entry.OriginalValues.GetValue<string>(nameof(InvoiceSubmissionAttempt.Outcome)), "STARTED", StringComparison.Ordinal);
    }

    // ID-1 (audit 6 Dec 2026): the one change an invoice document takes. A PDF stored without its provider's permanent link
    // (rows from before the link was kept) gets that link once, when the document fetch reads the same bytes again
    // (InvoiceDocumentFetchJob). Only that column moves, only from empty to a value: the bytes, hash, file,
    // provider id and time stay as stored, and a link once set is never replaced or cleared.
    internal static bool IsMissingLinkFill(EntityEntry entry) =>
        entry.State == EntityState.Modified
        && entry.Entity is InvoiceDocument { DocumentType: "PDF" } document
        && entry.Properties.Where(property => property.IsModified).Select(property => property.Metadata.Name)
            .SequenceEqual([nameof(InvoiceDocument.PermanentUrl)])
        && entry.OriginalValues.GetValue<string?>(nameof(InvoiceDocument.PermanentUrl)) is null
        && !string.IsNullOrWhiteSpace(document.PermanentUrl);
}
