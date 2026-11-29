namespace MarketplaceHub.Application;

// Faturalar › İncelenecekler (owner, 29 Nov 2026: "bunu ve sekmeleri düzenle… İncelenecekler diye tek sekme koy… çözülenleri
// 'Çözüldü' olarak işaretleyebileyim"). One server definition of a row that needs the owner's eyes, read by the tab, the
// summary card's count and the "Fatura Durumu" filter options of that tab (InvoicingBillingService.WorkspaceReview):
// - the six problem states of an invoice (InvoiceProblemNoticePolicy.Classify), which also raise bell notices;
// - "İncelenecek": a Shopify order with no panel invoice and no invoice link of ours (it stays in Faturalandırılmamışlar too);
// - "İade Edildi, Fatura Kesilmez": every unit came back before an invoice was issued (no sale invoice is due);
// - "İade Belgesi Gerekli": lines of an issued invoice came back (the invoice stands; a return document is due).
// The last three raise no bell notice: the tab is the wider list (notice states ⊆ tab).
//
// "Çözüldü Olarak İşaretle" (InvoiceReviewMark) is the owner's statement that he handled it: only a mark. It never changes
// an invoice, its retries, or anything sent to E-Faturam or a marketplace. It holds for the exact reason it was made for
// (ReasonKey); when the row's reason changes the mark no longer applies and the row is listed again.
public static class InvoiceReviewPolicy
{
    public const string Tab = "REVIEW";
    // The first name of the tab (17 Nov 2026 "Sorunlular"): old links still open İncelenecekler.
    public const string LegacyTab = "PROBLEM";

    public const string ShopifyUnconfirmed = "shopify-unconfirmed";
    public const string FullyReturned = "fully-returned";
    public const string ReturnDocument = "return-document";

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

public sealed record InvoiceReviewMarkCommand(IReadOnlyList<Guid>? PackageIds, string? Note);

// Marked: the packages now marked; Skipped: the packages that need no review (nothing to mark) or were not found.
public sealed record InvoiceReviewMarkResult(int Marked, int Skipped);

public sealed record InvoiceReviewClearResult(int Cleared);
