namespace MarketplaceHub.Application;

// Faturalar › İncelenecekler (owner, 29 Nov 2026: "bunu ve sekmeleri düzenle… İncelenecekler diye tek sekme koy… çözülenleri
// 'Çözüldü' olarak işaretleyebileyim"). One server definition of a row that needs the owner's eyes, read by the tab, the
// summary card's count and the "Fatura Durumu" filter options of that tab (InvoicingBillingService.WorkspaceReview):
// - the six problem states of an invoice (InvoiceProblemNoticePolicy.Classify), which also raise bell notices;
// - "İncelenecek": a Shopify order with no panel invoice and no invoice link of ours (it stays in Faturalandırılmamışlar too);
// - "İade Belgesi Gerekli": lines of an issued invoice came back (the invoice stands; a return document is due).
// - "Eski Fatura da Kesilmiş": the order's set-aside draft was found issued at E-Faturam (InvoiceReplacedDraftRead), until it reads cancelled there.
// The last three raise no bell notice of this row: the tab is the wider list (notice states ⊆ tab).
// Owner, 1 Dec 2026: an order whose every unit was cancelled or returned before any invoice was issued is never a review item
// (it was "İade Edildi, Fatura Kesilmez" here until then): it is listed in "İptal ve İade" (InvoiceNoInvoiceDuePolicy).
// FullyReturned stays only as the reason of marks made before, which a package change still expires.
//
// "Çözüldü Olarak İşaretle" (InvoiceReviewMark) is the owner's statement that he handled it: only a mark. It never changes
// an invoice, its retries, or anything sent to E-Faturam or a marketplace. It holds for the exact reason it was made for
// (ReasonKey); when the row's reason changes the mark no longer applies and the row is listed again. It also holds for one
// occurrence only (InvoiceProblemNotices.ExpireReviewMarksAsync, after the save that stood):
// - a problem state: an invoice that moves into a problem state again (the move that raises a bell notice, also when the
//   person watching is told on screen instead) drops its problem-state mark, so a second refusal with the same code is new;
// - "İncelenecek" and "İade Edildi, Fatura Kesilmez": a change of the package's marketplace or hand-set invoice state ends
//   the occurrence and drops the mark;
// - "İade Belgesi Gerekli": the key carries the note's own words (a new return writes a new note).
public static class InvoiceReviewPolicy
{
    public const string Tab = "REVIEW";
    // The first name of the tab (17 Nov 2026 "Sorunlular"): old links still open İncelenecekler.
    public const string LegacyTab = "PROBLEM";

    public const string ShopifyUnconfirmed = "shopify-unconfirmed";
    public const string FullyReturned = "fully-returned";
    public const string ReturnDocument = "return-document";
    public const string ReplacedInvoiceFound = "replaced-invoice-found";
    // Added to the key of a row that has a reason of its own as well: a mark made before the old invoice was found does not cover it.
    public const string ReplacedInvoiceKeySuffix = "+old-invoice";

    // The "Fatura Durumu" filter values inside İncelenecekler: one per reason, and the marked rows.
    public const string FilterPrefix = "REVIEW:";
    public const string MarkedFilter = "REVIEW_MARKED";

    public static string Filter(string reason) => $"{FilterPrefix}{reason}";

    // The situation a mark is tied to: the reason and the invoice's code (an invoice moving to another code is another one).
    public static string ReasonKey(string reason, string? code) => $"{reason}:{code?.Trim() ?? string.Empty}";

    public static string ReasonOf(string reasonKey)
    {
        var separator = reasonKey.IndexOf(':', StringComparison.Ordinal);
        return separator < 0 ? reasonKey : reasonKey[..separator];
    }

    public const int MaximumNoteLength = 280;
    public const int MaximumBatch = 200;

    public const string ConfirmationText = "Bu yalnız bir işarettir; fatura durumunu değiştirmez, pazaryerine ya da E-Faturam'a bir şey göndermez.";

    // The bell notice and the operational issue of the marked situation say who settled it: never "çözüldü" as if verified.
    public const string MarkedNoticeTitle = "Sahibi Çözüldü Olarak İşaretledi";
    public const string MarkedText = "Sahibi çözüldü olarak işaretledi; fatura durumu değişmedi.";
}

public sealed record InvoiceReviewMarkView(Guid PackageId, string ReasonKey, string? Note, string? MarkedByName, DateTimeOffset MarkedAt);

// The rows the owner marks, each with the reason key he saw on screen (the row's ReviewKey): a row whose situation moved on
// since is not marked (Changed), so a mark is never made for a state he did not look at.
public sealed record InvoiceReviewMarkTarget(Guid PackageId, string? ReviewKey);

public sealed record InvoiceReviewMarkCommand(IReadOnlyList<InvoiceReviewMarkTarget>? Items, string? Note);

public sealed record InvoiceReviewClearCommand(IReadOnlyList<Guid>? PackageIds);

// Marked: the packages now marked; Changed: the packages whose situation is no longer the one the owner saw ("durum değişti,
// yeniden bakın"); Skipped: the packages that need no review (nothing to mark) or were not found.
public sealed record InvoiceReviewMarkResult(int Marked, int Skipped, int Changed = 0);

public sealed record InvoiceReviewClearResult(int Cleared);
