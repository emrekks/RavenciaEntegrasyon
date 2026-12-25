using System.Text.RegularExpressions;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 29 Nov 2026: "fatura kesilirken ya da platforma iletilirken sorun olursa geri bildirim alıyor muyum, durumu rahat
// görebiliyor muyum?" An invoice that goes wrong in the background reaches the bell once per state, closes when stored data
// proves it settled, and the Faturalar page counts and lists the problem rows with the row status's own rule.
// Invented order numbers only; nothing is sent to a provider or a marketplace.
public sealed class InvoiceProblemNoticeTests
{
    public static TheoryData<string> UncertainResultCodes => [.. InvoiceProblemNoticePolicy.UncertainResultCodes];

    [Fact]
    public void TheUncertainResultCodesAreTheCreditRefusalAndTheStopsAfterAnUncertainSend() =>
        Assert.Equal(new[] { "EFATURAM_INSUFFICIENT_CREDIT", "INVOICE_PRE_ISSUE_RECEIVER_UNCERTAIN", "INVOICE_REPLACED_DRAFT_AT_PROVIDER", "INVOICE_REPLACED_DRAFT_UNREAD", "INVOICE_SEARCH_REQUIRED_BEFORE_SEND" }, InvoiceProblemNoticePolicy.UncertainResultCodes.Order(StringComparer.Ordinal));

    // A stop after which an earlier send may have issued the invoice: neither the bell nor the row says that
    // none was issued, and the order is not counted as one that needs no invoice. The resend gates still take the invoice.
    [Theory]
    [MemberData(nameof(UncertainResultCodes))]
    public void AStopAfterAnUncertainSendReadsAsAnUnknownResultNeverAsNotIssued(string code)
    {
        var credit = code == InvoiceSubmissionOutcomePolicy.InsufficientCreditCode;
        var status = credit ? InvoiceStatus.Rejected : InvoiceStatus.ManualReview;
        Assert.Equal(InvoiceProblemNoticePolicy.State.ResultUnknown, InvoiceProblemNotices.StateOf(status, code, null, 0, null));
        Assert.False(InvoiceNoInvoiceDuePolicy.NothingIssued(status, null, null, InvoiceProblemNotices.ProvenNotIssued(status, code, null), marketplaceHoldsInvoice: false, InvoiceProblemNotices.MayStillExist(code, null, attemptMayHaveIssued: false)));
        if (!credit) Assert.True(InvoiceDeliveryPolicies.CanRetryPreProviderFailure(status, code, null));
        foreach (var text in new[] { InvoiceProblemNoticePolicy.Message(InvoiceProblemNoticePolicy.State.ResultUnknown, "Trendyol", null, status, code, null), InvoiceReviewReasonTexts.Help("result-unknown", status, code, null, false)! })
        {
            Assert.DoesNotContain("hiçbir fatura kesilmedi", text, StringComparison.Ordinal);
            Assert.Contains("bilinmiyor", text, StringComparison.Ordinal);
        }
        // The draft that was never sent keeps its own state.
        Assert.Equal(InvoiceProblemNoticePolicy.State.CreationRefused, InvoiceProblemNotices.StateOf(InvoiceStatus.ManualReview, InvoiceIssuePolicy.PreIssueChangedCode, null, 0, null));
        // The same stop after an attempt that may have issued the invoice does not; an invoice with its reference is not touched by it.
        Assert.Equal(InvoiceProblemNoticePolicy.State.ResultUnknown, InvoiceProblemNotices.StateOf(InvoiceStatus.ManualReview, InvoiceIssuePolicy.PreIssueChangedCode, null, 0, null, attemptMayHaveIssued: true));
        Assert.Equal(InvoiceProblemNoticePolicy.State.CreationRefused, InvoiceProblemNotices.StateOf(InvoiceStatus.Rejected, "REMOTE_STATUS_405", "r", 0, null, attemptMayHaveIssued: true));
    }

    // Owner, 29 Nov 2026 ("nedenini açıkça söylemiyor"): every İncelenecekler reason, in each of its forms, explains why the
    // row is there and what to do, in plain Turkish: never the state's own name alone, never a raw code (an unknown code
    // included), and for a problem state the same "why" as its bell notice.
    [Fact]
    public void EveryReviewReasonExplainsWhyAndWhatToDoWithoutARawCode()
    {
        var rawCode = new Regex(@"\b[A-Z]{2,}_[A-Z0-9_]{3,}\b");
        var forms = new List<(string Reason, InvoiceStatus? Status, string? Code, string? Reference, bool Resend)>
        {
            ("delivery-failed", InvoiceStatus.MarketplaceFailed, "REMOTE_INVOICE_REJECTED", "r", true),
            ("delivery-failed", InvoiceStatus.MarketplaceFailed, "SOMETHING_NEW_FROM_A_MARKETPLACE", "r", false),
            ("delivery-failed", InvoiceStatus.Accepted, InvoiceMarketplaceAutoDeliveryPolicy.WritesOffCode, "r", false),
            ("retries-stopped", InvoiceStatus.ManualReview, InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted, "r", true),
            ("retries-stopped", InvoiceStatus.MarketplaceFailed, "REMOTE_INVOICE_REJECTED", "r", false),
            ("result-unknown", InvoiceStatus.ManualReview, InvoiceProblemNoticePolicy.RemoteStatusMappingRequiredCode, "r", false),
            ("result-unknown", InvoiceStatus.ManualReview, "EFATURAM_CONTRACT_VIOLATION", null, false),
            ("result-unknown", InvoiceStatus.UnknownResult, InvoiceProviderIdentityPolicy.NotFoundAtProviderCode, null, false),
            ("review-required", InvoiceStatus.ManualReview, "PLATFORM_INVOICE_ALREADY_PRESENT", "r", false),
            ("adjustment-required", InvoiceStatus.AdjustmentRequired, "INVOICE_ADJUSTMENT_REQUIRED", "r", false),
            ("creation-refused", InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", null, false),
            ("creation-refused", InvoiceStatus.ValidationFailed, null, null, false),
            ("creation-refused", InvoiceStatus.Rejected, InvoiceProblemNoticePolicy.BuyerRejectedCode, "r", false),
            (InvoiceReviewPolicy.ShopifyUnconfirmed, null, null, null, false),
            (InvoiceReviewPolicy.ReturnDocument, InvoiceStatus.Completed, null, "r", false),
            (InvoiceReviewPolicy.ReplacedInvoiceFound, InvoiceStatus.Completed, null, "r", false),
            ("result-unknown", InvoiceStatus.ManualReview, InvoiceReplacedDraftPolicy.FoundCode, null, false),
            ("result-unknown", InvoiceStatus.ManualReview, InvoiceReplacedDraftPolicy.UnreadCode, null, false),
            ("result-unknown", InvoiceStatus.ManualReview, InvoiceReplacedDraftPolicy.SearchRequiredCode, null, false),
            ("result-unknown", InvoiceStatus.Rejected, InvoiceSubmissionOutcomePolicy.InsufficientCreditCode, null, false)
        };
        var titles = Enum.GetValues<InvoiceProblemNoticePolicy.State>().Select(InvoiceProblemNoticePolicy.Title).ToHashSet(StringComparer.Ordinal);
        foreach (var (reason, status, code, reference, resend) in forms)
        {
            var help = InvoiceReviewReasonTexts.Help(reason, status, code, reference, resend);
            Assert.False(string.IsNullOrWhiteSpace(help), reason);
            Assert.DoesNotMatch(rawCode, help!);
            Assert.DoesNotContain(help!, titles);
            var parts = help!.Split(" Ne yapmalı: ");
            Assert.Equal(2, parts.Length);
            Assert.True(parts[0].Length > 20 && parts[1].Length > 10, help);
            Assert.Equal(resend, help.Contains("Tekrar Gönder", StringComparison.Ordinal));
        }
        // A problem state's "why" says the same facts as its bell notice (the notice with the order as its subject).
        var notice = InvoiceProblemNoticePolicy.Message(InvoiceProblemNoticePolicy.State.DeliveryFailed, "Trendyol", null, InvoiceStatus.MarketplaceFailed, "REMOTE_INVOICE_REJECTED", "r");
        var row = InvoiceReviewReasonTexts.Help("delivery-failed", InvoiceStatus.MarketplaceFailed, "REMOTE_INVOICE_REJECTED", "r", false)!;
        var why = row.Split(" Ne yapmalı: ")[0];
        Assert.Contains("kesildi ama pazaryerine iletilemedi", why, StringComparison.Ordinal);
        Assert.Contains("kesildi ama pazaryerine iletilemedi", notice, StringComparison.Ordinal);
        Assert.Contains(why[why.IndexOf("Neden: ", StringComparison.Ordinal)..], notice, StringComparison.Ordinal);
        Assert.StartsWith("Trendyol siparişinin faturası", notice, StringComparison.Ordinal);
        // An invoice that needs its cancellation: the panel's own button for an e-Arşiv, the portal where the panel has none.
        var adjustment = InvoiceReviewReasonTexts.Help("adjustment-required", InvoiceStatus.AdjustmentRequired, "INVOICE_ADJUSTMENT_REQUIRED", "r", false)!;
        Assert.Contains("E-Arşiv İptal İsteği Gönder ile panelden iptal edin", adjustment, StringComparison.Ordinal);
        Assert.Contains("E-Faturam portalında", adjustment, StringComparison.Ordinal);
        // L51-7: by the document's type, the same way out as the invoice's own page (invoice-failure-reasons.ts adjustmentRequiredText).
        string Adjustment(string type) => InvoiceReviewReasonTexts.Help("adjustment-required", InvoiceStatus.AdjustmentRequired, "INVOICE_ADJUSTMENT_REQUIRED", "r", false, invoiceType: type)!;
        Assert.DoesNotContain("e-Fatura", Adjustment("EARSIVFATURA"), StringComparison.Ordinal);
        Assert.Contains("E-Arşiv İptal İsteği Gönder ile panelden iptal edin", Adjustment("EARSIVFATURA"), StringComparison.Ordinal);
        foreach (var type in new[] { "TEMELFATURA", "TICARIFATURA" })
        {
            Assert.Contains("e-Fatura panelden iptal edilmez; mevzuata uygun itiraz/iptal sürecini elle yürütün", Adjustment(type), StringComparison.Ordinal);
            Assert.DoesNotContain("E-Arşiv İptal İsteği", Adjustment(type), StringComparison.Ordinal);
            Assert.DoesNotContain("portalında faturayı iptal edin", Adjustment(type), StringComparison.Ordinal);
        }
        // Shopify "İncelenecek": unknown stays unknown, and the two ways out the row offers.
        var shopify = InvoiceReviewReasonTexts.Help(InvoiceReviewPolicy.ShopifyUnconfirmed, null, null, null, false)!;
        Assert.Contains("faturalanıp faturalanmadığını bilemiyor", shopify, StringComparison.Ordinal);
        Assert.DoesNotContain("faturasız", shopify, StringComparison.Ordinal);
        Assert.Contains("Çözüldü Olarak İşaretle", shopify, StringComparison.Ordinal);
        Assert.Contains("İşlemler menüsündeki Fatura Oluştur", shopify, StringComparison.Ordinal);
        Assert.Null(InvoiceReviewReasonTexts.Help(null, null, null, null, false));
        // Owner, 1 Dec 2026: a fully returned order without an invoice is no review reason any more ("İptal ve İade").
        Assert.Null(InvoiceReviewReasonTexts.Help(InvoiceReviewPolicy.FullyReturned, null, null, null, false));
    }

    // 8 Dec 2026 (follow-up of the invoice review): E-Faturam status 105, a commercial invoice the buyer answered with a
    // rejection. It was issued, so neither the row nor the bell says "hiçbir fatura kesilmedi" or offers a retry; both say what
    // the owner can do (settle with the buyer, add the new invoice as a manual document), and that the panel cuts none.
    [Fact]
    public void ACommercialInvoiceTheBuyerRejected_SaysItWasIssued_AndWhatTheOwnerCanDo()
    {
        const string code = InvoiceProblemNoticePolicy.BuyerRejectedCode;
        Assert.Equal(InvoiceProblemNoticePolicy.State.CreationRefused, InvoiceProblemNoticePolicy.Classify(InvoiceStatus.Rejected, code, "r", 0, null, false));
        var row = InvoiceReviewReasonTexts.Help("creation-refused", InvoiceStatus.Rejected, code, "r", false)!;
        var notice = InvoiceProblemNoticePolicy.Message(InvoiceProblemNoticePolicy.State.CreationRefused, "Trendyol", null, InvoiceStatus.Rejected, code, "r");
        foreach (var text in new[] { row, notice })
        {
            Assert.Contains("kesildi ama alıcı reddetti", text, StringComparison.Ordinal);
            Assert.Contains("105 (Reddedildi)", text, StringComparison.Ordinal);
            Assert.Contains("Manuel Fatura Ekle", text, StringComparison.Ordinal);
            Assert.Contains("Panel bu sipariş için yeni fatura kesmez.", text, StringComparison.Ordinal);
            Assert.DoesNotContain("hiçbir fatura kesilmedi", text, StringComparison.Ordinal);
            Assert.DoesNotContain("yeniden dene", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(code, text, StringComparison.Ordinal);
        }
        Assert.Contains("Ne yapmalı: alıcıyla görüşün;", row, StringComparison.Ordinal);
        // Its own bell headline; every other state and refusal keeps the state's.
        Assert.Equal("Fatura Alıcı Tarafından Reddedildi", InvoiceProblemNoticePolicy.Title(InvoiceProblemNoticePolicy.State.CreationRefused, code));
        Assert.Equal("Fatura Oluşturulamadı", InvoiceProblemNoticePolicy.Title(InvoiceProblemNoticePolicy.State.CreationRefused, "REMOTE_STATUS_405"));
        Assert.Equal(InvoiceProblemNoticePolicy.Title(InvoiceProblemNoticePolicy.State.DeliveryFailed), InvoiceProblemNoticePolicy.Title(InvoiceProblemNoticePolicy.State.DeliveryFailed, code));
        Assert.True(InvoiceProblemNoticePolicy.IsBuyerRejected(InvoiceStatus.Rejected, code));
        Assert.False(InvoiceProblemNoticePolicy.IsBuyerRejected(InvoiceStatus.ManualReview, code));
        Assert.False(InvoiceProblemNoticePolicy.IsBuyerRejected(InvoiceStatus.Rejected, "REMOTE_STATUS_405"));
        // Any other provider refusal keeps its words.
        Assert.Contains("hiçbir fatura kesilmedi", InvoiceReviewReasonTexts.Help("creation-refused", InvoiceStatus.Rejected, "REMOTE_STATUS_405", "r", false)!, StringComparison.Ordinal);
    }

    // Owner, 1 Dec 2026 (InvoiceNoInvoiceDuePolicy): every unit cancelled or returned and nothing issued needs no invoice;
    // partial, unknown and issued are not that; a refusal for that reason is no problem state for the bell or İncelenecekler.
    [Fact]
    public void AnOrderNeedsNoInvoiceOnlyWhenEveryUnitIsCancelledOrReturnedAndNothingWasIssued()
    {
        static InvoiceLineUnits Units(decimal active, decimal returned) => new(Guid.NewGuid(), 10m, active, returned);
        Assert.Equal(NoInvoiceDueKind.Returned, InvoiceNoInvoiceDuePolicy.OrderKind("DELIVERED", true, [Units(2, 2), Units(1, 1)]));
        Assert.Equal(NoInvoiceDueKind.None, InvoiceNoInvoiceDuePolicy.OrderKind("DELIVERED", true, [Units(2, 1)]));
        // No return evidence is no return (never inferred from a missing field).
        Assert.Equal(NoInvoiceDueKind.None, InvoiceNoInvoiceDuePolicy.OrderKind("DELIVERED", true, [Units(2, 0)]));
        Assert.Equal(NoInvoiceDueKind.Cancelled, InvoiceNoInvoiceDuePolicy.OrderKind("CANCELLED", true, [Units(2, 0)]));
        Assert.Equal(NoInvoiceDueKind.Cancelled, InvoiceNoInvoiceDuePolicy.OrderKind("DELIVERED", false, [Units(2, 0)]));
        Assert.Equal(NoInvoiceDueKind.Cancelled, InvoiceNoInvoiceDuePolicy.OrderKind("DELIVERED", true, [Units(0, 0), Units(0, 0)]));
        // A partly cancelled order whose kept units all came back is returned (its remaining units).
        Assert.Equal(NoInvoiceDueKind.Returned, InvoiceNoInvoiceDuePolicy.OrderKind("DELIVERED", true, [Units(0, 0), Units(1, 1)]));

        Assert.True(InvoiceNoInvoiceDuePolicy.NothingIssued(null, null, null, false, false));
        Assert.False(InvoiceNoInvoiceDuePolicy.NothingIssued(null, null, null, false, marketplaceHoldsInvoice: true));
        Assert.True(InvoiceNoInvoiceDuePolicy.NothingIssued(InvoiceStatus.Rejected, null, null, true, false));
        Assert.True(InvoiceNoInvoiceDuePolicy.NothingIssued(InvoiceStatus.ManualReview, null, null, provenNotIssued: true, false));
        Assert.False(InvoiceNoInvoiceDuePolicy.NothingIssued(InvoiceStatus.ManualReview, null, null, provenNotIssued: false, false));
        Assert.False(InvoiceNoInvoiceDuePolicy.NothingIssued(InvoiceStatus.UnknownResult, null, null, false, false));
        Assert.False(InvoiceNoInvoiceDuePolicy.NothingIssued(InvoiceStatus.Submitted, null, null, false, false));
        Assert.False(InvoiceNoInvoiceDuePolicy.NothingIssued(InvoiceStatus.Completed, "ref", "GIB2026000000001", false, false));
        Assert.False(InvoiceNoInvoiceDuePolicy.NothingIssued(InvoiceStatus.Rejected, null, "GIB2026000000001", true, false));
        Assert.Equal(NoInvoiceDueKind.None, InvoiceNoInvoiceDuePolicy.Kind(NoInvoiceDueKind.Returned, nothingIssued: false));

        // The code alone silences nothing (review 1 Dec 2026): it is a proven refusal; the order's current data decides.
        foreach (var code in new[] { InvoiceNoInvoiceDuePolicy.ReturnedCode, InvoiceNoInvoiceDuePolicy.CancelledCode })
            Assert.Equal(InvoiceProblemNoticePolicy.State.CreationRefused, InvoiceProblemNotices.StateOf(InvoiceStatus.ManualReview, code, null, 0, null));
        Assert.Equal(InvoiceProblemNoticePolicy.State.CreationRefused, InvoiceProblemNoticePolicy.Classify(InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", null, 0, null, true));
        // Plain Turkish refusals, no identifier in them.
        Assert.DoesNotMatch(@"\b[A-Z]{2,}_[A-Z0-9_]{3,}\b", InvoiceIssuePolicy.OrderFullyCancelled.Message);
        Assert.Equal("Siparişin bütün ürünleri iptal edildi. Fatura kesilmedi.", InvoiceIssuePolicy.DescribeValidationCode(InvoiceNoInvoiceDuePolicy.CancelledCode));
    }

    // Owner, 1 Dec 2026 evening: İadeler is "an invoice and returns" (or the owner's hand move); a return without an invoice is
    // "Tam/Kısmi İptal" in Fatura Bekliyor; an unknown invoice outcome gets no chip (never inferred); cancelled units leave the
    // totals once (totals the marketplace already lowered stay).
    [Fact]
    public void TheCancelledAndReturnedClassesFollowTheOwnersWords()
    {
        Assert.Equal("TAM_IADE", InvoiceNoInvoiceDuePolicy.ReturnChip(InvoiceSaleReturnScope.Full, hasInvoice: true, nothingIssued: false));
        Assert.Equal("KISMI_IADE", InvoiceNoInvoiceDuePolicy.ReturnChip(InvoiceSaleReturnScope.Partial, true, false));
        Assert.Equal("TAM_IPTAL", InvoiceNoInvoiceDuePolicy.ReturnChip(InvoiceSaleReturnScope.Full, false, true));
        Assert.Equal("KISMI_IPTAL", InvoiceNoInvoiceDuePolicy.ReturnChip(InvoiceSaleReturnScope.Partial, false, true));
        Assert.Null(InvoiceNoInvoiceDuePolicy.ReturnChip(InvoiceSaleReturnScope.Full, false, false));
        Assert.Null(InvoiceNoInvoiceDuePolicy.ReturnChip(InvoiceSaleReturnScope.None, true, false));
        Assert.True(InvoiceNoInvoiceDuePolicy.InReturns(InvoiceSaleReturnScope.Partial, hasInvoice: true, movedByHand: false));
        Assert.False(InvoiceNoInvoiceDuePolicy.InReturns(InvoiceSaleReturnScope.Full, hasInvoice: false, movedByHand: false));
        Assert.True(InvoiceNoInvoiceDuePolicy.InReturns(InvoiceSaleReturnScope.Full, hasInvoice: false, movedByHand: true));
        Assert.False(InvoiceNoInvoiceDuePolicy.InReturns(InvoiceSaleReturnScope.None, hasInvoice: true, movedByHand: false));
        Assert.True(InvoiceNoInvoiceDuePolicy.HasInvoice(null, null, marketplaceHoldsInvoice: true));
        Assert.False(InvoiceNoInvoiceDuePolicy.HasInvoice(null, null, false));

        var keptId = Guid.NewGuid();
        var lines = new[] { (keptId, 100m, 1m, 0m), (Guid.NewGuid(), 200m, 1m, 1m) };
        Assert.Equal(new InvoiceOrderTotals(100m, 0m, 100m), InvoiceSaleReturnPolicy.WithoutCancelledUnits(lines, new(300m, 0m, 300m)));
        Assert.Equal(new InvoiceOrderTotals(100m, 0m, 100m), InvoiceSaleReturnPolicy.WithoutCancelledUnits(lines, new(100m, 0m, 100m)));
        Assert.False(InvoiceSaleReturnPolicy.CancelledAmbiguous(lines, new(300m, 0m, 300m)));
        Assert.False(InvoiceSaleReturnPolicy.CancelledAmbiguous(lines, new(100m, 0m, 100m)));
    }

    // Review 1 Dec 2026 (money): units leave totals that still hold them only when the lines' own prices make the totals up.
    // A discount (or any other amount) the stored lines do not place is never split by share: the invoice is refused.
    // Scenario: A 100 with its own 20 discount, B 100 cancelled, totals 200/20/180: the share rule gave 90, the truth is 80.
    [Theory]
    [InlineData(200, 20, 180, true)]   // the discount on the kept line (A) or on the cancelled one: unknown which: refused
    [InlineData(200, 40, 160, true)]   // a discount on both lines: refused
    [InlineData(200, 0, 190, true)]    // another order-level amount (no discount): refused
    [InlineData(200, 0, 200, false)]   // only the lines' prices: exact 100
    [InlineData(100, 20, 80, false)]   // the marketplace already left B out: its own figures (80) are used
    public void AnAmountIsNeverGuessedWhenUnitsLeaveTheTotals(int gross, int discount, int payable, bool refused)
    {
        var lines = new[] { (Guid.NewGuid(), 100m, 1m, 0m), (Guid.NewGuid(), 100m, 1m, 1m) };
        var totals = new InvoiceOrderTotals(gross, discount, payable);
        Assert.Equal(refused, InvoiceSaleReturnPolicy.CancelledAmbiguous(lines, totals));
        var kept = InvoiceSaleReturnPolicy.WithoutCancelledUnits(lines, totals);
        if (refused) Assert.Equal(totals, kept); // unchanged: never 90
        else Assert.Equal(discount == 20 ? new InvoiceOrderTotals(100m, 20m, 80m) : new InvoiceOrderTotals(100m, 0m, 100m), kept);
        // The same rule for returns (6 Nov 2026): a returned unit is removed the same way.
        var returned = new[] { new InvoiceLineUnits(Guid.NewGuid(), 100m, 1m, 0m), new InvoiceLineUnits(Guid.NewGuid(), 100m, 1m, 1m) };
        Assert.Equal(refused, InvoiceSaleReturnPolicy.IsAmbiguous(returned, totals));
    }

    // A partly cancelled multi-unit line, prices to the kuruş: 3 × 33.335 with 1 cancelled keeps 2 × 33.335 = 66.67 (rounded
    // per line as the invoice rounds it), no discount: exact.
    [Fact]
    public void APartlyCancelledMultiUnitLineKeepsItsExactAmount()
    {
        var lines = new[] { (Guid.NewGuid(), 33.335m, 3m, 1m), (Guid.NewGuid(), 10m, 1m, 0m) };
        var full = new InvoiceOrderTotals(MoneyRounding.Round(3m * 33.335m) + 10m, 0m, MoneyRounding.Round(3m * 33.335m) + 10m);
        Assert.False(InvoiceSaleReturnPolicy.CancelledAmbiguous(lines, full));
        Assert.Equal(new InvoiceOrderTotals(MoneyRounding.Round(2m * 33.335m) + 10m, 0m, MoneyRounding.Round(2m * 33.335m) + 10m), InvoiceSaleReturnPolicy.WithoutCancelledUnits(lines, full));
        Assert.Equal(InvoiceSaleReturnPolicy.DiscountNotAllocatableMessage, InvoiceIssuePolicy.DescribeValidationCode(InvoiceSaleReturnPolicy.DiscountNotAllocatableCode));
    }

    // Review 29 Nov 2026: the server's status filter shows a refused/review label as the web row does (one rule, the web's
    // reviewReasonTable / problemDisplayStatus): an issued invoice in review reads "Fatura İnceleme Gerekiyor", never
    // "Oluşturulamadı"; a refusal keeps its label.
    [Fact]
    public void TheServerFilterShowsTheProblemStatesAsTheRowDoes()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "MarketplaceHub.sln"))) root = root.Parent;
        var web = File.ReadAllText(Path.Combine(root!.FullName, "src", "MarketplaceHub.Web", "src", "features", "invoicing", "invoice-review-copy.ts"));
        foreach (var state in Enum.GetValues<InvoiceProblemNoticePolicy.State>())
        {
            var shown = InvoiceWorkspaceLabels.ProblemDisplayLabel(state);
            if (shown is null) continue;
            Assert.Contains($"'{InvoiceProblemNoticePolicy.StateCode(state)}': {{ status: '{shown}'", web, StringComparison.Ordinal);
        }
        Assert.Equal("FATURA_INCELEME_GEREKIYOR", InvoiceWorkspaceLabels.ProblemDisplayLabel(InvoiceProblemNoticePolicy.State.ReviewRequired));
        Assert.Null(InvoiceWorkspaceLabels.ProblemDisplayLabel(InvoiceProblemNoticePolicy.State.CreationRefused));
        Assert.Null(InvoiceWorkspaceLabels.ProblemDisplayLabel(InvoiceProblemNoticePolicy.State.AdjustmentRequired));
        Assert.Null(InvoiceWorkspaceLabels.ProblemDisplayLabel(null));
    }

    // The server's reasons are the web table's words (invoice-failure-reasons.ts is the one table): any entry the server
    // carries must read exactly as the web's.
    [Fact]
    public void ServerReasonsMatchTheWebTable()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "MarketplaceHub.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var source = File.ReadAllText(Path.Combine(root!.FullName, "src", "MarketplaceHub.Web", "src", "features", "invoicing", "invoice-failure-reasons.ts"));
        var reasonTable = source[..source.IndexOf("export function invoiceFailureGuidance", StringComparison.Ordinal)];
        var web = Regex.Matches(reasonTable, @"^\s*([A-Z0-9_]+):\s*'((?:[^'\\]|\\.)*)'", RegexOptions.Multiline)
            .ToDictionary(match => match.Groups[1].Value, match => match.Groups[2].Value, StringComparer.Ordinal);
        Assert.True(web.Count > 40);
        foreach (var (code, text) in InvoiceProblemNoticePolicy.Reasons)
        {
            Assert.True(web.TryGetValue(code, out var webText), $"{code} is not in the web reasons table.");
            Assert.Equal(webText, text);
        }
        // Every invoice code of the web table (the skips, the submission outcomes, the adjustments...) can reach a notice:
        // the server knows each of them, so none reads as a bare code.
        Assert.All(web.Keys.Where(code => code.StartsWith("INVOICE_", StringComparison.Ordinal)), code => Assert.True(InvoiceProblemNoticePolicy.Reasons.ContainsKey(code), $"{code} is missing from the server reasons."));
        Assert.All(new[] { InvoiceMarketplaceAutoDeliveryPolicy.WritesOffCode, InvoiceMarketplaceAutoDeliveryPolicy.ConnectionWritesOffCode, InvoiceMarketplaceAutoDeliveryPolicy.PlatformUnsupportedCode, InvoiceMarketplaceAutoDeliveryPolicy.LinkMissingCode,
            InvoiceMarketplaceAutoDeliveryPolicy.ConnectionNotLiveCode, InvoiceMarketplaceAutoDeliveryPolicy.PackageMissingCode, InvoiceMarketplaceAutoDeliveryPolicy.ShopifyScopeMissingCode },
            code => Assert.DoesNotContain(code, InvoiceProblemNoticePolicy.Reason(code)));
        Assert.Equal("Fatura işlemi tamamlanamadı (NEW_CODE).", InvoiceProblemNoticePolicy.Reason("NEW_CODE"));
        Assert.Contains("Fatura işlemi tamamlanamadı (${code})", source, StringComparison.Ordinal);
    }

    [Fact]
    public void TheStateOfAnInvoiceRowIsReadFromItsStoredFieldsOnly()
    {
        static InvoiceProblemNoticePolicy.State? Classify(InvoiceStatus status, string? code = null, string? reference = "remote", int attempts = 0, DateTimeOffset? nextAt = null, bool proven = false) =>
            InvoiceProblemNoticePolicy.Classify(status, code, reference, attempts, nextAt, proven);

        Assert.Equal(InvoiceProblemNoticePolicy.State.DeliveryFailed, Classify(InvoiceStatus.MarketplaceFailed, "REMOTE_INVOICE_REJECTED"));
        // A review the owner's "Tekrar Gönder" lifts is a delivery failure; any other review of an issued invoice is a review.
        Assert.Equal(InvoiceProblemNoticePolicy.State.DeliveryFailed, Classify(InvoiceStatus.ManualReview, "HEPSIBURADA_INVOICE_DELIVERY_REPEATED_500"));
        foreach (var code in new[] { "PLATFORM_INVOICE_ALREADY_PRESENT", "DELIVERY_PROOF_MISSING", "REMOTE_INVOICE_NUMBER_MISMATCH", "INVOICE_PROVIDER_IDENTITY_TAKEN", "PTTAVM_INVOICE_LINK_REPLACE_IN_SELLER_PANEL" })
            Assert.Equal(InvoiceProblemNoticePolicy.State.ReviewRequired, Classify(InvoiceStatus.ManualReview, code));
        // E-Faturam answered a state the panel does not map: unknown, not a delivery failure.
        Assert.Equal(InvoiceProblemNoticePolicy.State.ResultUnknown, Classify(InvoiceStatus.ManualReview, "REMOTE_STATUS_MAPPING_REQUIRED"));
        Assert.Equal(InvoiceProblemNoticePolicy.State.RetriesStopped, Classify(InvoiceStatus.ManualReview, "INVOICE_DELIVERY_RECOVERY_EXHAUSTED"));
        Assert.Equal(InvoiceProblemNoticePolicy.State.RetriesStopped, Classify(InvoiceStatus.Accepted, "INVOICE_DOCUMENT_MISSING_NOT_DELIVERED", attempts: 5));
        // In transit, or retried by a job: no problem.
        Assert.Null(Classify(InvoiceStatus.Accepted));
        Assert.Null(Classify(InvoiceStatus.Accepted, "INVOICE_DOCUMENT_MISSING_NOT_DELIVERED", attempts: 2, nextAt: DateTimeOffset.UnixEpoch));
        Assert.Null(Classify(InvoiceStatus.MarketplacePending));
        Assert.Null(Classify(InvoiceStatus.Submitting, "EFATURAM_RATE_LIMITED", null, proven: true));
        Assert.Null(Classify(InvoiceStatus.Submitting, "EFATURAM_SIGNIN_UNAVAILABLE", null, proven: true));
        // A skipped delivery is never sent by a job afterwards: it waits for the owner, the server-wide switch included.
        Assert.Equal(InvoiceProblemNoticePolicy.State.DeliveryFailed, Classify(InvoiceStatus.Accepted, "INVOICE_AUTO_DELIVERY_WRITES_OFF"));
        Assert.Equal(InvoiceProblemNoticePolicy.State.DeliveryFailed, Classify(InvoiceStatus.Accepted, "INVOICE_AUTO_DELIVERY_CONNECTION_WRITES_OFF"));
        // A lost answer is still being read; only the read that found nothing leaves it unresolved.
        Assert.Null(Classify(InvoiceStatus.UnknownResult, "EFATURAM_SUBMIT_ANSWER_UNREADABLE", null));
        Assert.Equal(InvoiceProblemNoticePolicy.State.ResultUnknown, Classify(InvoiceStatus.UnknownResult, "EFATURAM_INVOICE_NOT_FOUND_BY_UUID", null));
        Assert.Equal(InvoiceProblemNoticePolicy.State.AdjustmentRequired, Classify(InvoiceStatus.AdjustmentRequired));
        // "Not issued" only with proof; a review without a reference and without proof stays unknown.
        Assert.Equal(InvoiceProblemNoticePolicy.State.CreationRefused, Classify(InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", null));
        Assert.Equal(InvoiceProblemNoticePolicy.State.CreationRefused, Classify(InvoiceStatus.Submitting, "EFATURAM_OPERATION_FORBIDDEN", null, proven: true));
        Assert.Equal(InvoiceProblemNoticePolicy.State.CreationRefused, Classify(InvoiceStatus.ManualReview, "MARKETPLACE_INVOICE_PRECHECK_FAILED", null, proven: true));
        Assert.Equal(InvoiceProblemNoticePolicy.State.ResultUnknown, Classify(InvoiceStatus.ManualReview, "EFATURAM_CONTRACT_VIOLATION", null));
        Assert.Null(Classify(InvoiceStatus.ManualReview, InvoiceProblemNoticePolicy.OperatorConfirmedNoRemoteInvoiceCode, null, proven: true));
        Assert.Null(Classify(InvoiceStatus.Completed));
    }

    [Fact]
    public void NoticeTextsNameTheOrderTheMarketplaceAndWhatToDoAndNeverTheBareCode()
    {
        static string Text(InvoiceProblemNoticePolicy.State state, InvoiceStatus status, string? code, string? reference = "remote") =>
            InvoiceProblemNoticePolicy.Message(state, "Hepsiburada", null, status, code, reference);
        Assert.Equal("Hepsiburada siparişinin faturası kesildi ama pazaryerine iletilemedi. Neden: Hepsiburada fatura iletimini kabul etmedi. Faturalar sayfasında inceleyin; gerekirse Tekrar Gönder ile yeniden iletebilirsiniz, yeni fatura kesilmez.",
            Text(InvoiceProblemNoticePolicy.State.DeliveryFailed, InvoiceStatus.MarketplaceFailed, "HEPSIBURADA_REMOTE_ERROR"));
        // "Tekrar Gönder" only where the panel offers it.
        Assert.Equal("Hepsiburada siparişinin faturası E-Faturam'da kesildi ve incelemenizi bekliyor. Neden: Pazaryerinde bu pakete ait bir fatura zaten görünüyor; üzerine yazılmadı. Pazaryeri panelinde kontrol edin. Faturalar sayfasında inceleyin; yeni fatura kesilmez.",
            Text(InvoiceProblemNoticePolicy.State.ReviewRequired, InvoiceStatus.ManualReview, "PLATFORM_INVOICE_ALREADY_PRESENT"));
        // A skip: what is off, that it goes by itself within 14 days of the invoice once fixed, and never "Tekrar Gönder"
        // (the same gate refuses a manual send while its cause stands).
        Assert.Equal("Hepsiburada siparişinin faturası kesildi ama pazaryerine gönderilmedi. Neden: Pazaryerine gönderilmedi: sunucuda pazaryerine fatura iletme anahtarı kapalı. Sorun fatura tarihinden sonraki 14 gün içinde giderilirse fatura kendiliğinden iletilir; daha sonra giderilirse Faturalar sayfasından elle göndermeniz gerekir.",
            Text(InvoiceProblemNoticePolicy.State.DeliveryFailed, InvoiceStatus.Accepted, "INVOICE_AUTO_DELIVERY_WRITES_OFF"));
        foreach (var skip in new[] { "INVOICE_AUTO_DELIVERY_WRITES_OFF", "INVOICE_AUTO_DELIVERY_CONNECTION_WRITES_OFF", "INVOICE_AUTO_DELIVERY_PACKAGE_MISSING" })
        {
            Assert.DoesNotContain("Tekrar Gönder", Text(InvoiceProblemNoticePolicy.State.DeliveryFailed, InvoiceStatus.Accepted, skip));
            Assert.DoesNotContain(skip, Text(InvoiceProblemNoticePolicy.State.DeliveryFailed, InvoiceStatus.Accepted, skip));
        }
        var mapping = Text(InvoiceProblemNoticePolicy.State.ResultUnknown, InvoiceStatus.ManualReview, "REMOTE_STATUS_MAPPING_REQUIRED");
        Assert.Contains("durumu bilinmiyor", mapping);
        Assert.DoesNotContain("iletilemedi", mapping);
        var unknown = Text(InvoiceProblemNoticePolicy.State.ResultUnknown, InvoiceStatus.ManualReview, "EFATURAM_CONTRACT_VIOLATION", null);
        Assert.Contains("fatura sonucu belirsiz; E-Faturam'da kesilip kesilmediği bilinmiyor", unknown);
        Assert.DoesNotContain("hiçbir fatura kesilmedi", unknown);
        foreach (var state in Enum.GetValues<InvoiceProblemNoticePolicy.State>())
        {
            var text = InvoiceProblemNoticePolicy.Message(state, "Trendyol", null, InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", null);
            Assert.DoesNotContain(" · ", text);
            Assert.DoesNotContain("EFATURAM_REQUEST_REJECTED", text);
            Assert.StartsWith("Trendyol siparişi", text);
        }
        // A row written without a payload has no subject row: only then does the sentence name the order.
        Assert.StartsWith("TEST-1004 numaralı Trendyol siparişinin faturası kesildi", InvoiceProblemNoticePolicy.Message(InvoiceProblemNoticePolicy.State.DeliveryFailed, "Trendyol", "TEST-1004", InvoiceStatus.MarketplaceFailed, "REMOTE_INVOICE_REJECTED", "r"), StringComparison.Ordinal);
        Assert.StartsWith("TEST-1004 numaralı Trendyol siparişinin önceki", InvoiceProblemNoticePolicy.ResolvedMessage(InvoiceProblemNoticePolicy.State.DeliveryFailed, "Trendyol", "TEST-1004", "Fatura pazaryerine iletildi."), StringComparison.Ordinal);
        Assert.Equal("/invoices?tab=ALL&q=TEST%201003", InvoiceProblemNoticePolicy.Href("TEST 1003"));
        Assert.True(PanelNotificationPolicy.IsServerKey("invoice-problem:abc:delivery-failed:1"));
    }
}

[Collection("postgres-integration")]
public sealed class InvoiceProblemNoticePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task ARefusedDeliveryIsAnnouncedOnceAndClosedWhenDelivered()
    {
        var seed = await SeedAsync("IPN-D", InvoiceStatus.Accepted);
        try
        {
            await UpdateAsync(seed.InvoiceId, invoice => { invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; });
            var row = Assert.Single(await NoticesAsync(seed.TenantId));
            Assert.Equal($"invoice-problem:{seed.InvoiceId:N}:delivery-failed:1", row.ClientKey);
            Assert.Null(row.UserId);
            Assert.Equal(("ERROR", "INVOICE", "Fatura İletilemedi", "Faturaya Git"), (row.Severity, row.Category, row.Title, row.ActionLabel));
            Assert.Equal($"/invoices?tab=ALL&q={seed.OrderNumber}", row.Href);
            Assert.Equal(("TRENDYOL", "Mağaza IPN-D"), (row.PlatformCode, row.StoreName));
            Assert.StartsWith("Trendyol siparişinin faturası kesildi ama pazaryerine iletilemedi. Neden: Pazaryeri faturayı reddetti.", row.Message);
            // The card shows the order on its subject row; the sentence does not repeat it.
            Assert.DoesNotContain(seed.OrderNumber, row.Message, StringComparison.Ordinal);
            Assert.Equal($"#{seed.OrderNumber}", System.Text.Json.JsonDocument.Parse(row.Payload!).RootElement.GetProperty("subject").GetProperty("label").GetString());

            // Still refused, with another reason: the open notice stands, no second one.
            await UpdateAsync(seed.InvoiceId, invoice => invoice.LastErrorCode = "HEPSIBURADA_REMOTE_ERROR");
            Assert.Single(await NoticesAsync(seed.TenantId));

            // Being sent again proves nothing: the notice stays as it was.
            await UpdateAsync(seed.InvoiceId, invoice => { invoice.Status = InvoiceStatus.MarketplacePending; invoice.LastErrorCode = null; });
            Assert.Equal("ERROR", Assert.Single(await NoticesAsync(seed.TenantId)).Severity);

            // Delivered: the notice no longer claims a problem.
            await UpdateAsync(seed.InvoiceId, invoice => invoice.Status = InvoiceStatus.Completed);
            var closed = Assert.Single(await NoticesAsync(seed.TenantId));
            Assert.Equal(("SUCCESS", "Fatura Sorunu Çözüldü"), (closed.Severity, closed.Title));
            Assert.Equal("Trendyol siparişinin önceki fatura bildirimi (Fatura İletilemedi) artık geçerli değil; fatura pazaryerine iletildi.", closed.Message);
            Assert.Equal($"#{seed.OrderNumber}", System.Text.Json.JsonDocument.Parse(closed.Payload!).RootElement.GetProperty("subject").GetProperty("label").GetString());

            // A new refusal after it was settled is a new notice.
            await UpdateAsync(seed.InvoiceId, invoice => { invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; });
            Assert.Equal([$"invoice-problem:{seed.InvoiceId:N}:delivery-failed:1", $"invoice-problem:{seed.InvoiceId:N}:delivery-failed:2"],
                (await NoticesAsync(seed.TenantId)).Select(x => x.ClientKey).Order(StringComparer.Ordinal));

            // The bell's list carries it.
            await using var db = fixture.CreateContext();
            var listed = await new PanelNotificationService(db, TimeProvider.System).NewOrdersAsync(seed.TenantId, Guid.CreateVersion7(), CancellationToken.None);
            Assert.Equal(2, listed.Count(x => x.ClientKey.StartsWith("invoice-problem:", StringComparison.Ordinal)));
        }
        finally { await DeleteAsync(seed.TenantId); }
    }

    // No backfill: an invoice already in trouble before this shipped is not announced by a save that does not move it.
    [PostgreSqlFact]
    public async Task AnInvoiceAlreadyInTroubleIsNotAnnouncedByASaveThatDoesNotMoveIt()
    {
        var seed = await SeedAsync("IPN-O", InvoiceStatus.MarketplaceFailed, "REMOTE_INVOICE_REJECTED");
        try
        {
            await UpdateAsync(seed.InvoiceId, invoice => invoice.InvoiceNumber = "GIB2026000000099");
            await UpdateAsync(seed.InvoiceId, invoice => invoice.LastErrorCode = "HEPSIBURADA_REMOTE_ERROR");
            Assert.Empty(await NoticesAsync(seed.TenantId));
        }
        finally { await DeleteAsync(seed.TenantId); }
    }

    // A save inside a transaction announces only once the transaction commits; a rolled back one announces nothing.
    [PostgreSqlFact]
    public async Task OnlyACommittedSaveIsAnnounced()
    {
        var seed = await SeedAsync("IPN-T", InvoiceStatus.Accepted);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                var invoice = await db.Invoices.SingleAsync(x => x.Id == seed.InvoiceId);
                invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; invoice.Version++;
                await db.SaveChangesAsync();
                await transaction.RollbackAsync();
            }
            Assert.Empty(await NoticesAsync(seed.TenantId));

            await using (var db = fixture.CreateContext())
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                var invoice = await db.Invoices.SingleAsync(x => x.Id == seed.InvoiceId);
                invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; invoice.Version++;
                await db.SaveChangesAsync();
                Assert.Empty(await NoticesAsync(seed.TenantId));
                await transaction.CommitAsync();
            }
            Assert.Single(await NoticesAsync(seed.TenantId));
        }
        finally { await DeleteAsync(seed.TenantId); }
    }

    // ARC-002: the notice steps in a real save (SaveHooks.Pipeline). Outside a transaction InvoiceProblemRecord writes the notice at
    // once (its own saves follow in the same trace); inside the caller's transaction it only defers, and the notice is written by
    // CommitInvoiceProblemFlush when the caller commits.
    [PostgreSqlFact]
    public async Task SaveHookTrace_ANoticeIsRecordedAtOnce_OrDeferredToTheCallersCommit()
    {
        var seed = await SeedAsync("IPN-H", InvoiceStatus.Accepted);
        try
        {
            // The invoice row and its outbox event are two statements: EF commits its own transaction inside the write, and the commit steps run there.
            string[] afterWrite = ["CatalogListGenerationBumpAfter", "ReturnCardColumnsAfter", "DeferredModelValuesRefresh", "InvoiceProblemRecord"];
            string[] beforeRecord = [.. SaveHookTracePostgreSqlTests.BeforeSave, "EntityFrameworkWrite", .. SaveHookTracePostgreSqlTests.EfCommit, .. afterWrite];
            string[] inCallersTransaction = [.. SaveHookTracePostgreSqlTests.BeforeSave, "EntityFrameworkWrite", .. afterWrite, "GivenModelFieldsForget"];
            await using (var db = fixture.CreateContext())
            {
                var invoice = await db.Invoices.SingleAsync(x => x.Id == seed.InvoiceId);
                db.SaveHookTrace = [];
                invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; invoice.Version++;
                await db.SaveChangesAsync();
                // The notice's own save runs inside InvoiceProblemRecord, so its steps follow the step's name; the outer save ends as every save does.
                Assert.Equal(beforeRecord, db.SaveHookTrace!.Take(beforeRecord.Length));
                Assert.Equal("GivenModelFieldsForget", db.SaveHookTrace![^1]);
            }
            Assert.Single(await NoticesAsync(seed.TenantId));

            await UpdateAsync(seed.InvoiceId, invoice => { invoice.Status = InvoiceStatus.Completed; invoice.LastErrorCode = null; });
            await using (var db = fixture.CreateContext())
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                var invoice = await db.Invoices.SingleAsync(x => x.Id == seed.InvoiceId);
                db.SaveHookTrace = [];
                invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; invoice.Version++;
                await db.SaveChangesAsync();
                string[] inside = inCallersTransaction;
                Assert.Equal(inside, db.SaveHookTrace);
                var before = (await NoticesAsync(seed.TenantId)).Count;
                await transaction.CommitAsync();
                Assert.Equal([.. inside, "CommitDeferredModelValuesRefresh", "CommitInvoiceProblemFlush"], db.SaveHookTrace!.Take(inside.Length + 2));
                Assert.Equal(before + 1, (await NoticesAsync(seed.TenantId)).Count);
            }
        }
        finally { await DeleteAsync(seed.TenantId); }
    }

    // A refusal the person waits for on screen (an API request, the dialog's inline run) is shown there; outside it the
    // bell tells. Results and corrections are announced in both.
    [PostgreSqlFact]
    public async Task ACreationRefusalIsAnnouncedOnlyOutsideTheScreenThatWaitsForIt()
    {
        var watched = await SeedAsync("IPN-W", InvoiceStatus.Submitting, reference: null);
        var background = await SeedAsync("IPN-B", InvoiceStatus.Submitting, reference: null);
        try
        {
            using (InvoiceProblemNoticeScope.UserWatching())
                await UpdateAsync(watched.InvoiceId, invoice => { invoice.Status = InvoiceStatus.Rejected; invoice.LastErrorCode = "EFATURAM_REQUEST_REJECTED"; });
            Assert.Empty(await NoticesAsync(watched.TenantId));

            await UpdateAsync(background.InvoiceId, invoice => { invoice.Status = InvoiceStatus.Rejected; invoice.LastErrorCode = "EFATURAM_REQUEST_REJECTED"; });
            var row = Assert.Single(await NoticesAsync(background.TenantId));
            Assert.Equal(("ERROR", "Fatura Oluşturulamadı"), (row.Severity, row.Title));
            Assert.Contains("faturası oluşturulamadı, hiçbir fatura kesilmedi. Neden: E-Faturam isteği reddetti.", row.Message, StringComparison.Ordinal);
        }
        finally { await DeleteAsync(watched.TenantId); await DeleteAsync(background.TenantId); }
    }

    // The tab was closed while the server went on issuing: nobody saw the refusal, so the bell tells.
    [PostgreSqlFact]
    public async Task ACreationRefusalAfterTheTabIsClosedIsAnnounced()
    {
        var seed = await SeedAsync("IPN-G", InvoiceStatus.Submitting, reference: null);
        try
        {
            using var tab = new CancellationTokenSource();
            using (InvoiceProblemNoticeScope.UserWatching(tab.Token))
            {
                await tab.CancelAsync();
                await UpdateAsync(seed.InvoiceId, invoice => { invoice.Status = InvoiceStatus.Rejected; invoice.LastErrorCode = "EFATURAM_REQUEST_REJECTED"; });
            }
            Assert.Equal("Fatura Oluşturulamadı", Assert.Single(await NoticesAsync(seed.TenantId)).Title);
        }
        finally { await DeleteAsync(seed.TenantId); }
    }

    // The save that plans the last automatic attempt is not its outcome; the save that stores that attempt's failure is.
    [PostgreSqlFact]
    public async Task TheAttemptsStoppedNoticeComesWithTheLastAttemptsFailureNotItsPlanning()
    {
        var seed = await SeedAsync("IPN-R", InvoiceStatus.Accepted, "INVOICE_DOCUMENT_MISSING_NOT_DELIVERED", attempts: 4);
        try
        {
            await UpdateAsync(seed.InvoiceId, invoice => InvoiceDeliveryRetryReader.RecordAutomaticAttempt(invoice, DateTimeOffset.UtcNow), bumpVersion: false);
            Assert.Empty(await NoticesAsync(seed.TenantId));

            await UpdateAsync(seed.InvoiceId, invoice => invoice.LastErrorCode = "DOCUMENT_PDF_SIGNATURE_INVALID");
            var row = Assert.Single(await NoticesAsync(seed.TenantId));
            Assert.Equal(($"invoice-problem:{seed.InvoiceId:N}:retries-stopped:1", "Fatura İletim Denemeleri Durdu", "ERROR"), (row.ClientKey, row.Title, row.Severity));
            Assert.Contains("otomatik iletim denemeleri durdu. Son neden: Belge alınamadı: E-Faturam yanıtı geçerli bir PDF değil.", row.Message, StringComparison.Ordinal);
        }
        finally { await DeleteAsync(seed.TenantId); }
    }

    [PostgreSqlFact]
    public async Task AnUnresolvedResultAndACorrectionAreWarnings()
    {
        var unknown = await SeedAsync("IPN-U", InvoiceStatus.UnknownResult, "EFATURAM_SUBMIT_ANSWER_UNREADABLE", reference: null);
        var adjustment = await SeedAsync("IPN-A", InvoiceStatus.Completed);
        try
        {
            await UpdateAsync(unknown.InvoiceId, invoice => invoice.LastErrorCode = "EFATURAM_INVOICE_NOT_FOUND_BY_UUID");
            var row = Assert.Single(await NoticesAsync(unknown.TenantId));
            Assert.Equal(("WARNING", "Fatura Sonucu Belirsiz"), (row.Severity, row.Title));
            // The owner's own "no invoice at the provider" statement closes it, said as the owner's statement (nothing was
            // read) and not as solved: the order is still without an invoice.
            await UpdateAsync(unknown.InvoiceId, invoice => { invoice.Status = InvoiceStatus.ManualReview; invoice.LastErrorCode = InvoiceProblemNoticePolicy.OperatorConfirmedNoRemoteInvoiceCode; });
            var closed = Assert.Single(await NoticesAsync(unknown.TenantId));
            Assert.Equal(("INFO", "Fatura Yeniden Gönderime Açıldı"), (closed.Severity, closed.Title));
            Assert.Equal("Trendyol siparişinin önceki fatura bildirimi (Fatura Sonucu Belirsiz) artık geçerli değil; faturanın E-Faturam'da olmadığını siz onayladınız; yeniden gönderim açıldı, sipariş şu an faturasız.", closed.Message);
            Assert.DoesNotContain("okundu", closed.Message);

            await UpdateAsync(adjustment.InvoiceId, invoice => { invoice.Status = InvoiceStatus.AdjustmentRequired; invoice.LastErrorCode = "INVOICE_ADJUSTMENT_REQUIRED"; });
            var correction = Assert.Single(await NoticesAsync(adjustment.TenantId));
            Assert.Equal(("WARNING", "Fatura Düzeltme Gerekli"), (correction.Severity, correction.Title));
        }
        finally { await DeleteAsync(unknown.TenantId); await DeleteAsync(adjustment.TenantId); }
    }

    // Review of 29 Nov 2026: one definition of a problem invoice. One invoice moved into each state (an accepted one in
    // transit, a server-switch skip and a rate-limited submission included): the card's count, the PROBLEM tab's rows and
    // the invoices that raised a notice are the same set, and each row's InvoiceProblem is its notice's state.
    [PostgreSqlFact]
    public async Task TheCardTheTabAndTheNoticesReadOneDefinitionOfAProblemInvoice()
    {
        var seed = await SeedAsync("IPN-S", InvoiceStatus.Submitted);
        try
        {
            var moves = new List<(string Order, Guid Invoice, string? Expected)>
            {
                ("IPN-S", seed.InvoiceId, null)
            };
            await MoveAsync(seed.InvoiceId, invoice => invoice.Status = InvoiceStatus.Accepted);
            async Task Case(string order, InvoiceStatus start, string? startCode, string? reference, Action<Invoice> move, string? expected)
            {
                var invoiceId = await AddOrderAsync(seed, order, start, startCode, reference, returnInvoiceId: true);
                await MoveAsync(invoiceId, move);
                moves.Add((order, invoiceId, expected));
            }
            await Case("IPN-S-WOFF", InvoiceStatus.Submitted, null, "r-woff", invoice => { invoice.Status = InvoiceStatus.Accepted; invoice.LastErrorCode = "INVOICE_AUTO_DELIVERY_WRITES_OFF"; }, "delivery-failed");
            await Case("IPN-S-RATE", InvoiceStatus.Submitting, null, null, invoice => invoice.LastErrorCode = "EFATURAM_RATE_LIMITED", null);
            await Case("IPN-S-REFU", InvoiceStatus.Submitted, null, "r-refu", invoice => { invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; }, "delivery-failed");
            await Case("IPN-S-REVW", InvoiceStatus.Submitted, null, "r-revw", invoice => { invoice.Status = InvoiceStatus.ManualReview; invoice.LastErrorCode = "PLATFORM_INVOICE_ALREADY_PRESENT"; }, "review-required");
            await Case("IPN-S-MAPP", InvoiceStatus.Submitted, null, "r-mapp", invoice => { invoice.Status = InvoiceStatus.ManualReview; invoice.LastErrorCode = "REMOTE_STATUS_MAPPING_REQUIRED"; }, "result-unknown");
            await Case("IPN-S-STOP", InvoiceStatus.MarketplacePending, null, "r-stop", invoice => { invoice.Status = InvoiceStatus.ManualReview; invoice.LastErrorCode = "INVOICE_DELIVERY_RECOVERY_EXHAUSTED"; }, "retries-stopped");
            await Case("IPN-S-ADJU", InvoiceStatus.Completed, null, "r-adju", invoice => { invoice.Status = InvoiceStatus.AdjustmentRequired; invoice.LastErrorCode = "INVOICE_ADJUSTMENT_REQUIRED"; }, "adjustment-required");
            await Case("IPN-S-REJE", InvoiceStatus.Submitting, null, null, invoice => { invoice.Status = InvoiceStatus.Rejected; invoice.LastErrorCode = "EFATURAM_REQUEST_REJECTED"; }, "creation-refused");
            await Case("IPN-S-CONT", InvoiceStatus.Submitting, null, null, invoice => { invoice.Status = InvoiceStatus.ManualReview; invoice.LastErrorCode = "EFATURAM_CONTRACT_VIOLATION"; }, "result-unknown");
            await Case("IPN-S-READ", InvoiceStatus.UnknownResult, "EFATURAM_SUBMIT_ANSWER_UNREADABLE", null, invoice => invoice.LastErrorCode = "EFATURAM_INVOICE_NOT_FOUND_BY_UUID", "result-unknown");
            await Case("IPN-S-DONE", InvoiceStatus.Submitted, null, "r-done", invoice => invoice.Status = InvoiceStatus.Completed, null);

            await using var read = fixture.CreateContext();
            var billing = Billing(read);
            async Task<InvoiceWorkspacePageView> Page(string tab, string? status = null) =>
                await billing.WorkspacePageAsync(seed.TenantId, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 50, Tab: tab, InvoiceStatus: status), CancellationToken.None);
            var all = await Page("ALL");
            var problems = await Page("PROBLEM");
            var expected = moves.Where(x => x.Expected is not null).ToDictionary(x => x.Order, x => x.Expected!);
            var notices = (await NoticesAsync(seed.TenantId)).ToDictionary(x => moves.Single(move => x.ClientKey.StartsWith($"invoice-problem:{move.Invoice:N}:", StringComparison.Ordinal)).Order, x => x.ClientKey.Split(':')[2]);
            // İncelenecekler is the wider list (InvoiceReviewPolicy): the card equals the tab's rows, and every state a notice
            // was raised for is among them (here, with no Shopify or returned order, they are the same set).
            Assert.Equal(9, all.ReviewCount);
            Assert.Equal(all.ReviewCount, problems.TotalCount);
            Assert.Equal(expected.OrderBy(x => x.Key, StringComparer.Ordinal), problems.Items.ToDictionary(x => x.OrderNumber, x => x.InvoiceProblem!).OrderBy(x => x.Key, StringComparer.Ordinal));
            Assert.Equal(expected.OrderBy(x => x.Key, StringComparer.Ordinal), problems.Items.ToDictionary(x => x.OrderNumber, x => x.ReviewReason!).OrderBy(x => x.Key, StringComparer.Ordinal));
            Assert.Equal(expected.OrderBy(x => x.Key, StringComparer.Ordinal), notices.OrderBy(x => x.Key, StringComparer.Ordinal));
            Assert.Subset(problems.Items.Select(x => x.OrderNumber).ToHashSet(), notices.Keys.ToHashSet());
            Assert.All(all.Items.Where(x => !expected.ContainsKey(x.OrderNumber)), x => Assert.Null(x.InvoiceProblem));
            // The accepted invoice in transit reads "İletiliyor", not "İletilemedi" (display only: its label and actions stay).
            Assert.Contains((await Page("ALL", "FATURA_ISLENIYOR")).Items, x => x.OrderNumber == "IPN-S");
            Assert.DoesNotContain((await Page("ALL", "FATURA_PLATFORMA_AKTARILMADI")).Items, x => x.OrderNumber == "IPN-S");
            // A submission its job retries reads "yeniden denenecek", an unknown outcome as unknown; neither as refused.
            var refusedRows = (await Page("ALL", "FATURA_REDDEDILDI")).Items.Select(x => x.OrderNumber).ToList();
            Assert.Equal(["IPN-S-REJE"], refusedRows);
            Assert.Contains((await Page("ALL", "FATURA_YENIDEN_DENENECEK")).Items, x => x.OrderNumber == "IPN-S-RATE");
            Assert.Contains((await Page("ALL", "FATURA_BELIRSIZ")).Items, x => x.OrderNumber == "IPN-S-CONT");
            // Display only: the rows keep their raw label, from which their actions are offered.
            Assert.Equal("FATURA_REDDEDILDI", all.Items.Single(x => x.OrderNumber == "IPN-S-RATE").InvoiceStatus);
            Assert.Equal("FATURA_REDDEDILDI", all.Items.Single(x => x.OrderNumber == "IPN-S-CONT").InvoiceStatus);
        }
        finally { await DeleteAsync(seed.TenantId); }
    }

    // A save rolled back to a savepoint announces nothing, though its transaction commits.
    [PostgreSqlFact]
    public async Task ASaveRolledBackToASavepointIsNotAnnounced()
    {
        var seed = await SeedAsync("IPN-P", InvoiceStatus.Accepted);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                await transaction.CreateSavepointAsync("before_delivery");
                var invoice = await db.Invoices.SingleAsync(x => x.Id == seed.InvoiceId);
                invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; invoice.Version++;
                await db.SaveChangesAsync();
                await transaction.RollbackToSavepointAsync("before_delivery");
                await transaction.CommitAsync();
            }
            Assert.Empty(await NoticesAsync(seed.TenantId));
            await using var check = fixture.CreateContext();
            Assert.Equal(InvoiceStatus.Accepted, (await check.Invoices.AsNoTracking().SingleAsync(x => x.Id == seed.InvoiceId)).Status);
        }
        finally { await DeleteAsync(seed.TenantId); }
    }

    // A record the owner cancelled locally leaves the order without an invoice: the notice closes, not as solved.
    [PostgreSqlFact]
    public async Task ALocallyCancelledRecordClosesTheNoticeWithoutCallingItSolved()
    {
        var seed = await SeedAsync("IPN-L", InvoiceStatus.Submitting, reference: null);
        try
        {
            await UpdateAsync(seed.InvoiceId, invoice => { invoice.Status = InvoiceStatus.Rejected; invoice.LastErrorCode = "EFATURAM_REQUEST_REJECTED"; });
            await UpdateAsync(seed.InvoiceId, invoice => invoice.Status = InvoiceStatus.CancelledLocal);
            var row = Assert.Single(await NoticesAsync(seed.TenantId));
            Assert.Equal(("INFO", "Fatura Kaydı İptal Edildi"), (row.Severity, row.Title));
            Assert.Contains("fatura kaydı iptal edildi; sipariş şu an faturasız.", row.Message, StringComparison.Ordinal);
        }
        finally { await DeleteAsync(seed.TenantId); }
    }

    // A step after the issue that stopped (the delivery, the document fetch) does not make the dialog say "oluşturulamadı".
    [PostgreSqlFact]
    public async Task TheDialogReadsAStepThatStoppedAfterTheIssueAsIssuedNotAsNotCreated()
    {
        var issued = await SeedAsync("IPN-I", InvoiceStatus.Accepted);
        var notIssued = await SeedAsync("IPN-N", InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", reference: null);
        try
        {
            async Task<InlineInvoiceOutcome> RunAsync(Seed seed)
            {
                var job = new LeasedJob(Guid.CreateVersion7(), seed.TenantId, seed.ProviderId, InvoicingJobTypes.MarketplaceDelivery, "{}", "corr", "token");
                await using var db = fixture.CreateContext();
                var runner = new InvoiceInlineRunner(db, new OneLease(job), new Stops(), TimeProvider.System);
                return await runner.RunAsync(seed.TenantId, seed.InvoiceId, job.Id, DateTimeOffset.UtcNow.AddSeconds(30), CancellationToken.None);
            }
            Assert.Equal(InvoiceInlineRunner.IssuedStatus, (await RunAsync(issued)).Status);
            var failed = await RunAsync(notIssued);
            Assert.Equal(("FAILED", "INVOICE_DELIVERY_PACKAGE_MISSING"), (failed.Status, failed.ErrorCode));
            Assert.DoesNotContain("INVOICE_DELIVERY_PACKAGE_MISSING", failed.Message);
        }
        finally { await DeleteAsync(issued.TenantId); await DeleteAsync(notIssued.TenantId); }
    }

    // A stopped invoice job whose invoice has its own notice is not alerted a second time; one without a notice still is.
    [PostgreSqlFact]
    public async Task AStoppedInvoiceJobWithItsOwnInvoiceNoticeIsNotAlertedTwice()
    {
        var noticed = await SeedAsync("IPN-J", InvoiceStatus.Accepted);
        var silent = await SeedAsync("IPN-K", InvoiceStatus.Accepted);
        // Its notice was closed before the job stopped (the invoice delivered, then sent again): it covers nothing.
        var closed = await SeedAsync("IPN-Q", InvoiceStatus.Accepted);
        try
        {
            await UpdateAsync(noticed.InvoiceId, invoice => { invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; });
            await UpdateAsync(closed.InvoiceId, invoice => { invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; });
            await UpdateAsync(closed.InvoiceId, invoice => { invoice.Status = InvoiceStatus.MarketplacePending; invoice.LastErrorCode = null; });
            await UpdateAsync(closed.InvoiceId, invoice => invoice.Status = InvoiceStatus.Completed);
            await UpdateAsync(closed.InvoiceId, invoice => invoice.Status = InvoiceStatus.MarketplacePending);
            Assert.Equal("SUCCESS", Assert.Single(await NoticesAsync(closed.TenantId)).Severity);
            var now = DateTimeOffset.UtcNow;
            await using (var db = fixture.CreateContext())
            {
                foreach (var seed in new[] { noticed, silent, closed })
                {
                    var job = IntegrationJobFactory.New(new IntegrationJobRequest(seed.TenantId, seed.MarketplaceId, InvoicingJobTypes.MarketplaceDelivery, $$"""{"invoiceId":"{{seed.InvoiceId}}"}""", $"ipn:{Guid.NewGuid():N}", $"test-{Guid.NewGuid():N}", now.AddMinutes(-10)));
                    job.CreatedAt = now.AddMinutes(-10);
                    job.Status = JobStatus.Dead; job.LastErrorCode = "REMOTE_INVOICE_REJECTED"; job.CompletedAt = now.AddMinutes(-1); job.AttemptCount = 6;
                    db.IntegrationJobs.Add(job);
                }
                await db.SaveChangesAsync();
                await JobFailureAlerts.RaiseAsync(db, now, TimeSpan.FromHours(1), CancellationToken.None);
            }
            await using var read = fixture.CreateContext();
            Assert.False(await read.PanelNotifications.AnyAsync(x => x.TenantId == noticed.TenantId && x.ClientKey.StartsWith("job-alert:")));
            Assert.True(await read.PanelNotifications.AnyAsync(x => x.TenantId == silent.TenantId && x.ClientKey.StartsWith("job-alert:")));
            Assert.True(await read.PanelNotifications.AnyAsync(x => x.TenantId == closed.TenantId && x.ClientKey.StartsWith("job-alert:")));
        }
        finally
        {
            await using (var db = fixture.CreateContext())
                await db.IntegrationJobs.Where(x => x.TenantId == noticed.TenantId || x.TenantId == silent.TenantId || x.TenantId == closed.TenantId).ExecuteDeleteAsync();
            await DeleteAsync(noticed.TenantId); await DeleteAsync(silent.TenantId); await DeleteAsync(closed.TenantId);
        }
    }

    // Third review, A-3: a submission in review whose invoice reads as refused, though its earlier send may have issued it: with no notice of
    // the invoice's own, the job's bell stands. The same refusal without such a send has its answer and rings nothing.
    [PostgreSqlFact]
    public async Task ASubmissionInReviewWhoseEarlierSendMayHaveIssuedTheInvoiceStillRings()
    {
        var uncertain = await SeedAsync("IPN-U", InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", reference: null);
        var refused = await SeedAsync("IPN-V", InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", reference: null);
        try
        {
            var now = DateTimeOffset.UtcNow;
            await using (var db = fixture.CreateContext())
            {
                await db.PanelNotifications.Where(x => x.TenantId == uncertain.TenantId || x.TenantId == refused.TenantId).ExecuteDeleteAsync();
                db.InvoiceSubmissionAttempts.Add(new InvoiceSubmissionAttempt { Id = Guid.CreateVersion7(), TenantId = uncertain.TenantId, InvoiceId = uncertain.InvoiceId, AttemptNumber = 1, RequestHash = "h", Outcome = "UNKNOWN", StartedAt = now.AddMinutes(-9) });
                foreach (var seed in new[] { uncertain, refused })
                {
                    var job = IntegrationJobFactory.New(new IntegrationJobRequest(seed.TenantId, seed.ProviderId, InvoicingJobTypes.InvoiceSubmit, $$"""{"invoiceId":"{{seed.InvoiceId}}"}""", $"ipn:{Guid.NewGuid():N}", "test", now));
                    job.CreatedAt = now.AddMinutes(-10);
                    job.Status = JobStatus.ManualReview; job.LastErrorCode = "EFATURAM_REQUEST_REJECTED"; job.CompletedAt = now.AddMinutes(-1);
                    db.IntegrationJobs.Add(job);
                }
                await db.SaveChangesAsync();
                await JobFailureAlerts.RaiseAsync(db, now, TimeSpan.FromHours(1), CancellationToken.None);
            }
            await using var read = fixture.CreateContext();
            Assert.True(await read.PanelNotifications.AnyAsync(x => x.TenantId == uncertain.TenantId && x.ClientKey.StartsWith("job-alert:")));
            Assert.False(await read.PanelNotifications.AnyAsync(x => x.TenantId == refused.TenantId && x.ClientKey.StartsWith("job-alert:")));
        }
        finally
        {
            await using (var db = fixture.CreateContext())
            {
                await db.IntegrationJobs.Where(x => x.TenantId == uncertain.TenantId || x.TenantId == refused.TenantId).ExecuteDeleteAsync();
                await db.InvoiceSubmissionAttempts.Where(x => x.TenantId == uncertain.TenantId).ExecuteDeleteAsync();
            }
            await DeleteAsync(uncertain.TenantId); await DeleteAsync(refused.TenantId);
        }
    }

    private sealed class OneLease(LeasedJob job) : IJobLeaseService
    {
        private bool leased;

        public Task<LeasedJob?> TryLeaseAsync(TimeSpan leaseDuration, int? maximumPriority, int? minimumPriority, CancellationToken cancellationToken, string? onlyJobType = null, Guid? onlyJobId = null, string[]? includedJobTypes = null, string[]? excludedJobTypes = null, JobQuotaHold? quotaHold = null, JobFairness? fairness = null, JobBulkhead? bulkhead = null, JobAttemptStart? attemptStart = null, JobConnectionCap? connectionCap = null, JobDeferral? deferral = null, JobQuotaPark? quotaPark = null, JobLaneSlots? laneSlots = null)
        {
            if (leased || onlyJobId != job.Id) return Task.FromResult<LeasedJob?>(null);
            leased = true;
            return Task.FromResult<LeasedJob?>(job);
        }

        public Task<bool> CompleteAsync(Guid jobId, string leaseToken, JobExecutionResult result, CancellationToken cancellationToken, JobAttemptRun? run = null) => Task.FromResult(true);
        public Task<bool> HeartbeatAsync(Guid tenantId, Guid jobId, string leaseToken, TimeSpan extension, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<int> ReapExpiredAsync(CancellationToken cancellationToken) => Task.FromResult(0);
        public Task<bool> ReleaseAsync(Guid tenantId, Guid jobId, string leaseToken, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> ParkForQuotaAsync(Guid tenantId, Guid jobId, string leaseToken, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    // The delivery step stops with a code and a summary, as a blocked job does.
    private sealed class Stops : IInvoicingJobProcessor
    {
        public Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken) =>
            Task.FromResult(JobExecutionResult.Blocked("INVOICE_DELIVERY_PACKAGE_MISSING", "Pazaryerine gönderilecek paket bulunamadı."));
    }

    // A save of a stored invoice that moves it (a new version, the time it changed).
    private Task MoveAsync(Guid invoiceId, Action<Invoice> change) => UpdateAsync(invoiceId, change);

    // The card's count follows the list's filters; a once hidden package counts again (Gizlenenler removed, 1 Dec 2026).
    [PostgreSqlFact]
    public async Task TheProblemCardCountsExactlyTheRowsTheProblemTabListsUnderTheFilters()
    {
        var seed = await SeedAsync("IPN-C", InvoiceStatus.MarketplaceFailed, "REMOTE_INVOICE_REJECTED");
        try
        {
            await AddOrderAsync(seed, "IPN-C-2", InvoiceStatus.AdjustmentRequired, "INVOICE_ADJUSTMENT_REQUIRED", "remote-c2");
            await AddOrderAsync(seed, "IPN-C-3", InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", null);
            await AddOrderAsync(seed, "IPN-C-4", InvoiceStatus.UnknownResult, "EFATURAM_INVOICE_NOT_FOUND_BY_UUID", null);
            await AddOrderAsync(seed, "IPN-C-5", InvoiceStatus.Completed, null, "remote-c5");
            await AddOrderAsync(seed, "IPN-C-6", null, null, null);
            var hidden = await AddOrderAsync(seed, "IPN-C-7", InvoiceStatus.MarketplaceFailed, "REMOTE_INVOICE_REJECTED", "remote-c7");
            await using (var db = fixture.CreateContext())
            {
                db.TenantSettings.Add(new TenantSetting { TenantId = seed.TenantId, Key = "invoice-workspace-hidden-packages", ValueJson = $"[\"{hidden}\"]", UpdatedAt = DateTimeOffset.UtcNow, Version = 1 });
                await db.SaveChangesAsync();
            }

            await using var read = fixture.CreateContext();
            var billing = Billing(read);
            async Task<InvoiceWorkspacePageView> Page(string tab, string? search = null) =>
                await billing.WorkspacePageAsync(seed.TenantId, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 50, Tab: tab, Search: search), CancellationToken.None);

            var all = await Page("ALL");
            var problems = await Page("PROBLEM");
            Assert.Equal(5, all.ReviewCount);
            Assert.Equal(all.ReviewCount, problems.TotalCount);
            Assert.Equal(all.ReviewCount, problems.Items.Count);
            Assert.Equal(problems.ReviewCount, problems.Items.Count);
            Assert.Equal(["FATURA_BELIRSIZ", "FATURA_DUZELTME_GEREKLI", "FATURA_PLATFORMA_AKTARILMADI", "FATURA_PLATFORMA_AKTARILMADI", "FATURA_REDDEDILDI"], problems.Items.Select(x => x.InvoiceStatus).Order(StringComparer.Ordinal));
            // The problems sit in both lists: the correction among the invoiced, the rest among the uninvoiced.
            Assert.Contains((await Page("INVOICED")).Items, x => x.InvoiceStatus == "FATURA_DUZELTME_GEREKLI");
            Assert.Contains((await Page("UNINVOICED")).Items, x => x.InvoiceStatus == "FATURA_PLATFORMA_AKTARILMADI");
            // A notice's link (its order number) finds its row; the count follows the list's filters.
            var one = await Page("PROBLEM", "IPN-C-3");
            Assert.Equal(1, one.ReviewCount);
            Assert.Equal("IPN-C-3", Assert.Single(one.Items).OrderNumber);
        }
        finally
        {
            await using (var db = fixture.CreateContext()) await db.TenantSettings.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
            await DeleteAsync(seed.TenantId);
        }
    }

    // Owner, 29 Nov 2026 (İncelenecekler): the tab holds the six problem states and the three row states no tab showed
    // ("İncelenecek", "İade Edildi, Fatura Kesilmez", "İade Belgesi Gerekli"); the card equals its rows; its "Fatura Durumu"
    // options are its reasons. "Çözüldü Olarak İşaretle" takes a row out (findable under "Çözüldü Olarak İşaretlenenler"),
    // closes its notice and issue as the owner's statement, changes nothing about the invoice, and stops holding once the
    // reason changes; "İşareti Kaldır" brings it back.
    [PostgreSqlFact]
    public async Task TheReviewTabHoldsEveryOwnerStateAndAMarkTakesARowOutOnlyForItsReason()
    {
        var seed = await SeedAsync("IPN-V", InvoiceStatus.Completed, platformCode: "SHOPIFY");
        try
        {
            var adjustmentInvoice = await AddOrderAsync(seed, "IPN-V-ADJ", InvoiceStatus.Completed, null, "r-vadj", returnInvoiceId: true);
            await MoveAsync(adjustmentInvoice, invoice => { invoice.Status = InvoiceStatus.AdjustmentRequired; invoice.LastErrorCode = "INVOICE_ADJUSTMENT_REQUIRED"; });
            var returnInvoice = await AddOrderAsync(seed, "IPN-V-RET", InvoiceStatus.Completed, null, "r-vret", returnInvoiceId: true);
            await AddOrderAsync(seed, "IPN-V-SHP", null, null, null);
            var fullPackage = await AddOrderAsync(seed, "IPN-V-FUL", null, null, null);
            var now = DateTimeOffset.UtcNow;
            await using (var db = fixture.CreateContext())
            {
                var fullOrder = await db.ShipmentPackages.Where(x => x.Id == fullPackage).Select(x => x.OrderId).SingleAsync();
                db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, OrderId = fullOrder, ExternalLineId = "IPN-V-FUL-line", Sku = "SKU-V", Barcode = "BAR-V", TitleSnapshot = "Ürün", OrderedQuantity = 1, ShippedQuantity = 1, DeliveredQuantity = 1, ReturnedQuantity = 1, UnitPrice = 120m, VatRate = 20m, SourceSnapshotJson = "{}", RawStatus = "Returned", Version = 1 });
                foreach (var (key, code, summary) in new[] { (InvoiceAdjustmentTracking.AdjustmentIssueKey(adjustmentInvoice), "INVOICE_ADJUSTMENT_REQUIRED", "IPN-V-ADJ düzeltme"), (InvoiceAdjustmentTracking.ReturnDocumentIssueKey(returnInvoice), "INVOICE_RETURN_DOCUMENT_REQUIRED", "IPN-V-RET iade belgesi") })
                    db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, DedupeKey = key, Code = code, Summary = summary, Status = IssueStatus.Open, FirstSeenAt = now, LastSeenAt = now, OccurrenceCount = 1 });
                await db.SaveChangesAsync();
            }

            async Task<InvoiceWorkspacePageView> Page(string tab, string? status = null)
            {
                await using var read = fixture.CreateContext();
                return await Billing(read).WorkspacePageAsync(seed.TenantId, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 50, Tab: tab, InvoiceStatus: status), CancellationToken.None);
            }
            var review = await Page("REVIEW");
            Assert.Equal(review.TotalCount, review.ReviewCount);
            // Owner, 1 Dec 2026: the order returned in full before any invoice is no review item; it stays in Fatura Bekliyor
            // with the chip "Tam İptal" (owner's evening rule).
            Assert.Equal(new Dictionary<string, string> { ["IPN-V-ADJ"] = "adjustment-required", ["IPN-V-RET"] = "return-document", ["IPN-V-SHP"] = "shopify-unconfirmed" }.OrderBy(x => x.Key, StringComparer.Ordinal),
                review.Items.ToDictionary(x => x.OrderNumber, x => x.ReviewReason!).OrderBy(x => x.Key, StringComparer.Ordinal));
            var fullRow = Assert.Single((await Page("UNINVOICED")).Items, x => x.OrderNumber == "IPN-V-FUL");
            Assert.Equal(("RETURNED", "TAM_IPTAL", (string?)null), (fullRow.NoInvoiceDue, fullRow.ReturnChip, fullRow.ReviewReason));
            Assert.Equal((0, 0), (review.CancelledCount, review.ReturnsCount));
            // Its "Fatura Durumu" options are its reasons, each of which returns its row; the old tab name still opens it.
            Assert.Equal(["REVIEW:adjustment-required", "REVIEW:return-document", "REVIEW:shopify-unconfirmed"], review.InvoiceStatuses);
            foreach (var option in review.InvoiceStatuses) Assert.Single((await Page("REVIEW", option)).Items);
            Assert.Equal(review.TotalCount, (await Page("PROBLEM")).TotalCount);
            // Only the problem state raised a notice (notice states ⊆ tab).
            Assert.Equal(["adjustment-required"], (await NoticesAsync(seed.TenantId)).Select(x => x.ClientKey.Split(':')[2]));
            // "İncelenecek" stays in Faturalandırılmamışlar too.
            Assert.Contains((await Page("UNINVOICED")).Items, x => x.OrderNumber == "IPN-V-SHP");

            var packages = review.Items.ToDictionary(x => x.OrderNumber, x => x.PackageId);
            var seen = review.Items.ToDictionary(x => x.OrderNumber, x => new InvoiceReviewMarkTarget(x.PackageId, x.ReviewKey));
            var userId = Guid.CreateVersion7();
            await using (var db = fixture.CreateContext())
            {
                // The "İptal ve İade" row needs no mark: it is skipped.
                var result = await Billing(db).MarkReviewedAsync(seed.TenantId, userId, new InvoiceReviewMarkCommand([seen["IPN-V-ADJ"], seen["IPN-V-RET"], new(fullRow.PackageId, fullRow.ReviewKey)], "İade faturasını kendim kestim"), "corr-mark", CancellationToken.None);
                Assert.Equal(new InvoiceReviewMarkResult(2, 1), result.Value);
            }
            var afterMark = await Page("REVIEW");
            Assert.Equal(["IPN-V-SHP"], afterMark.Items.Select(x => x.OrderNumber));
            Assert.Equal(1, afterMark.ReviewCount);
            var marked = await Page("REVIEW", "REVIEW_MARKED");
            Assert.Equal(["IPN-V-ADJ", "IPN-V-RET"], marked.Items.Select(x => x.OrderNumber).Order(StringComparer.Ordinal));
            Assert.All(marked.Items, x => Assert.Equal("İade faturasını kendim kestim", x.ReviewMark!.Note));
            Assert.Contains("REVIEW_MARKED", afterMark.InvoiceStatuses);
            await using (var check = fixture.CreateContext())
            {
                // Nothing about the invoice changed; the notice and the issues are closed as the owner's statement.
                var invoice = await check.Invoices.AsNoTracking().SingleAsync(x => x.Id == adjustmentInvoice);
                Assert.Equal((InvoiceStatus.AdjustmentRequired, "INVOICE_ADJUSTMENT_REQUIRED", 2L), (invoice.Status, invoice.LastErrorCode, invoice.Version));
                var notice = Assert.Single(await NoticesAsync(seed.TenantId));
                Assert.Equal(("INFO", "Sahibi Çözüldü Olarak İşaretledi"), (notice.Severity, notice.Title));
                Assert.Contains("sahibi çözüldü olarak işaretledi; fatura durumu değişmedi.", notice.Message, StringComparison.Ordinal);
                Assert.Equal(2, await check.OperationalIssues.CountAsync(x => x.TenantId == seed.TenantId && x.Status == IssueStatus.Resolved));
                Assert.Equal(2, await check.AuditLogs.CountAsync(x => x.TenantId == seed.TenantId && x.Action == "INVOICE_REVIEW_MARKED" && x.ActorUserId == userId));
                // The daily adjustment pass does not open the marked return note again while it says the same.
                await InvoiceAdjustmentTracking.FlagAdjustmentsAsync(check, seed.TenantId, now, CancellationToken.None);
                await check.SaveChangesAsync();
                Assert.Equal(IssueStatus.Resolved, (await check.OperationalIssues.AsNoTracking().SingleAsync(x => x.DedupeKey == InvoiceAdjustmentTracking.ReturnDocumentIssueKey(returnInvoice))).Status);
            }

            // A new reason (the corrected invoice is now in review) is a new situation: the mark no longer holds, the row is back.
            await MoveAsync(adjustmentInvoice, invoice => { invoice.Status = InvoiceStatus.ManualReview; invoice.LastErrorCode = "PLATFORM_INVOICE_ALREADY_PRESENT"; });
            Assert.Contains((await Page("REVIEW")).Items, x => x.OrderNumber == "IPN-V-ADJ" && x.ReviewReason == "review-required" && x.ReviewMark is null);

            // "İşareti Kaldır" brings a marked row back and opens its issue again.
            await using (var db = fixture.CreateContext())
                Assert.Equal(1, (await Billing(db).ClearReviewMarksAsync(seed.TenantId, userId, new InvoiceReviewClearCommand([packages["IPN-V-RET"]]), "corr-clear", CancellationToken.None)).Value!.Cleared);
            Assert.Contains((await Page("REVIEW")).Items, x => x.OrderNumber == "IPN-V-RET");
            await using (var check = fixture.CreateContext())
            {
                Assert.Equal(IssueStatus.Open, (await check.OperationalIssues.AsNoTracking().SingleAsync(x => x.DedupeKey == InvoiceAdjustmentTracking.ReturnDocumentIssueKey(returnInvoice))).Status);
                Assert.Equal(1, await check.AuditLogs.CountAsync(x => x.TenantId == seed.TenantId && x.Action == "INVOICE_REVIEW_MARK_CLEARED"));
            }
            // A row that needs nothing cannot be marked.
            await using (var db = fixture.CreateContext())
            {
                var donePackage = await db.ShipmentPackages.Where(x => x.TenantId == seed.TenantId && x.ExternalPackageId == "IPN-V-pkg").Select(x => x.Id).SingleAsync();
                Assert.Equal(new InvoiceReviewMarkResult(0, 1), (await Billing(db).MarkReviewedAsync(seed.TenantId, userId, new InvoiceReviewMarkCommand([new(donePackage, "x")], null), "corr-none", CancellationToken.None)).Value);
            }
        }
        finally
        {
            await using (var db = fixture.CreateContext())
                await db.OperationalIssues.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
            await DeleteAsync(seed.TenantId);
        }
    }

    // Owner, 1 Dec 2026: "Tüm ürünler iptal edildiyse veya iade edildiyse ve fatura kesilmediyse İncelenecekler'e girmesin" and
    // "İptal ve İade siparişler sekmesi yap". An order fully returned or cancelled with no invoice issued (none, or one the
    // last check stopped before the provider) is in "İptal ve İade" with its count, never in İncelenecekler, its card or the
    // bell; a partly returned order and one invoiced before everything came back stay where they were.
    [PostgreSqlFact]
    public async Task OrdersThatNeedNoInvoiceLeaveTheReviewTabForTheirOwnTab()
    {
        var seed = await SeedAsync("IPN-N", InvoiceStatus.Completed);
        try
        {
            var returnedPackage = await AddOrderAsync(seed, "IPN-N-RET", null, null, null);
            var lineCancelledPackage = await AddOrderAsync(seed, "IPN-N-LCAN", null, null, null);
            var cancelledPackage = await AddOrderAsync(seed, "IPN-N-CAN", null, null, null);
            var stoppedInvoice = await AddOrderAsync(seed, "IPN-N-STOP", InvoiceStatus.Ready, null, null, returnInvoiceId: true);
            var partialPackage = await AddOrderAsync(seed, "IPN-N-PAR", null, null, null);
            var invoicedThenReturned = await AddOrderAsync(seed, "IPN-N-INV", InvoiceStatus.Completed, null, "r-ninv", returnInvoiceId: true);
            await using (var db = fixture.CreateContext())
            {
                async Task<Guid> OrderOf(Guid packageId) => await db.ShipmentPackages.Where(x => x.Id == packageId).Select(x => x.OrderId).SingleAsync();
                async Task<Guid> OrderOfInvoice(Guid invoiceId) => await db.Invoices.Where(x => x.Id == invoiceId).Select(x => x.OrderId).SingleAsync();
                void Line(Guid orderId, decimal ordered, decimal cancelled, decimal returned) => db.OrderLines.Add(new OrderLine
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = seed.TenantId,
                    OrderId = orderId,
                    ExternalLineId = $"line-{Guid.NewGuid():N}",
                    Sku = "SKU-N",
                    Barcode = "BAR-N",
                    TitleSnapshot = "Ürün",
                    OrderedQuantity = ordered,
                    CancelledQuantity = cancelled,
                    ShippedQuantity = ordered - cancelled,
                    DeliveredQuantity = ordered - cancelled,
                    ReturnedQuantity = returned,
                    UnitPrice = 120m / ordered,
                    VatRate = 20m,
                    SourceSnapshotJson = "{}",
                    RawStatus = "Delivered",
                    Version = 1
                });
                Line(await OrderOf(returnedPackage), 1, 0, 1);
                Line(await OrderOf(lineCancelledPackage), 1, 1, 0);
                Line(await OrderOf(cancelledPackage), 1, 0, 0);
                Line(await OrderOfInvoice(stoppedInvoice), 1, 0, 1);
                Line(await OrderOf(partialPackage), 2, 0, 1);
                Line(await OrderOfInvoice(invoicedThenReturned), 1, 0, 1);
                var cancelledOrder = await OrderOf(cancelledPackage);
                await db.Orders.Where(x => x.Id == cancelledOrder).ExecuteUpdateAsync(x => x.SetProperty(o => o.DerivedStatus, "CANCELLED"));
                await db.ShipmentPackages.Where(x => x.Id == cancelledPackage).ExecuteUpdateAsync(x => x.SetProperty(p => p.Status, ShipmentPackageStatus.Cancelled));
                await db.SaveChangesAsync();
            }
            // The job's last check stops the approved one: every unit came back. Nothing was sent; no bell notice.
            await MoveAsync(stoppedInvoice, invoice => { invoice.Status = InvoiceStatus.ManualReview; invoice.LastErrorCode = InvoiceSaleReturnPolicy.FullyReturnedCode; });
            // The issued one is flagged for its return as the daily pass does: that is still the owner's question.
            await MoveAsync(invoicedThenReturned, invoice => { invoice.Status = InvoiceStatus.AdjustmentRequired; invoice.LastErrorCode = "INVOICE_ADJUSTMENT_REQUIRED"; });

            async Task<InvoiceWorkspacePageView> Page(string tab)
            {
                await using var read = fixture.CreateContext();
                return await Billing(read).WorkspacePageAsync(seed.TenantId, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 50, Tab: tab), CancellationToken.None);
            }
            // Owner, 1 Dec 2026 evening: İptaller holds the orders whose every line is cancelled.
            var cancelled = await Page(InvoiceNoInvoiceDuePolicy.CancelledTab);
            Assert.Equal(["IPN-N-CAN", "IPN-N-LCAN"], cancelled.Items.Select(x => x.OrderNumber).Order(StringComparer.Ordinal));
            Assert.All(cancelled.Items, row => Assert.Equal(("CANCELLED", (string?)null, (string?)null, (string?)null), (row.NoInvoiceDue, row.ReviewReason, row.InvoiceProblem, row.ReturnChip)));
            Assert.Equal([InvoiceNoInvoiceDuePolicy.CancelledLabel], cancelled.InvoiceStatuses);
            // İadeler holds the invoiced order that came back ("Tam İade"); it stays a review item too (the İADE question).
            var returns = await Page(InvoiceNoInvoiceDuePolicy.ReturnsTab);
            var invoicedReturn = Assert.Single(returns.Items);
            Assert.Equal(("IPN-N-INV", "TAM_IADE"), (invoicedReturn.OrderNumber, invoicedReturn.ReturnChip));
            Assert.Equal((2, 1), (returns.CancelledCount, returns.ReturnsCount));

            var review = await Page("REVIEW");
            Assert.Equal(["IPN-N-INV"], review.Items.Select(x => x.OrderNumber));
            Assert.Equal("adjustment-required", review.Items[0].ReviewReason);
            Assert.Equal(1, review.ReviewCount);
            Assert.Equal(["adjustment-required"], (await NoticesAsync(seed.TenantId)).Select(x => x.ClientKey.Split(':')[2]));
            // A returned order without an invoice stays among the orders waiting for one with "Tam İptal" / "Kısmi İptal".
            var all = (await Page("ALL")).Items.ToDictionary(x => x.OrderNumber);
            Assert.Equal(("RETURNED", "TAM_IPTAL"), (all["IPN-N-RET"].NoInvoiceDue, all["IPN-N-RET"].ReturnChip));
            Assert.Equal(("RETURNED", "TAM_IPTAL"), (all["IPN-N-STOP"].NoInvoiceDue, all["IPN-N-STOP"].ReturnChip));
            Assert.Equal(((string?)null, "KISMI_IPTAL", "PARTIAL"), (all["IPN-N-PAR"].NoInvoiceDue, all["IPN-N-PAR"].ReturnChip, all["IPN-N-PAR"].SaleReturnScope));
            Assert.DoesNotContain("IPN-N-CAN", all.Keys);
            Assert.DoesNotContain(returns.Items, x => x.OrderNumber is "IPN-N-RET" or "IPN-N-STOP" or "IPN-N-PAR");
            Assert.Contains((await Page("UNINVOICED")).Items, x => x.OrderNumber == "IPN-N-STOP" && x.ReturnChip == "TAM_IPTAL");

            // The job's last check refuses the cancelled order with its own code without the owner's acknowledgement.
            await using (var check = fixture.CreateContext())
            {
                var orderId = await check.ShipmentPackages.Where(x => x.Id == cancelledPackage).Select(x => x.OrderId).SingleAsync();
                var draft = new Invoice { TenantId = seed.TenantId, OrderId = orderId, SequencePurpose = "SALE", InvoiceType = "EARSIVFATURA", Currency = "TRY", Note = "", IdempotencyKey = "x" };
                Assert.Equal(InvoiceNoInvoiceDuePolicy.CancelledCode, (await InvoicePreIssueCheck.CheckAsync(check, draft, CancellationToken.None))?.Code);
            }
        }
        finally
        {
            await DeleteAsync(seed.TenantId);
        }
    }

    // Scan 1 Dec 2026 O-2: a "Çözüldü" mark holds for the invoice it was set on. A new invoice of the same order refused with
    // the same code is a new occurrence: listed again, and the old mark expires with its audit row.
    [PostgreSqlFact]
    public async Task AMarkOfAnEarlierInvoiceNeverHidesTheNextInvoicesSameRefusal()
    {
        var seed = await SeedAsync("IPN-O2", InvoiceStatus.Completed);
        try
        {
            var first = await AddOrderAsync(seed, "IPN-O2-ORD", InvoiceStatus.Ready, null, null, returnInvoiceId: true);
            await MoveAsync(first, invoice => { invoice.Status = InvoiceStatus.Rejected; invoice.LastErrorCode = "EFATURAM_REQUEST_REJECTED"; });
            async Task<InvoiceWorkspacePageView> Page(string? status = null)
            {
                await using var read = fixture.CreateContext();
                return await Billing(read).WorkspacePageAsync(seed.TenantId, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 50, Tab: "REVIEW", InvoiceStatus: status), CancellationToken.None);
            }
            var row = Assert.Single((await Page()).Items, x => x.OrderNumber == "IPN-O2-ORD");
            await using (var db = fixture.CreateContext())
                Assert.Equal(1, (await Billing(db).MarkReviewedAsync(seed.TenantId, Guid.CreateVersion7(), new InvoiceReviewMarkCommand([new(row.PackageId, row.ReviewKey)], "Portalda baktım"), "corr-o2", CancellationToken.None)).Value!.Marked);
            Assert.DoesNotContain((await Page()).Items, x => x.OrderNumber == "IPN-O2-ORD");

            // The refused draft is set aside (as RetireUnsentDraftAsync does) and a new invoice of the order is refused the same way.
            Guid second;
            await using (var db = fixture.CreateContext())
            {
                var old = await db.Invoices.SingleAsync(x => x.Id == first);
                old.SequencePurpose = "REPLACED"; old.IdempotencyKey = $"replaced:{old.Id:N}"; old.Status = InvoiceStatus.CancelledLocal; old.Version++; old.UpdatedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
                var copy = await db.Invoices.AsNoTracking().SingleAsync(x => x.Id == first);
                second = Guid.CreateVersion7();
                copy.Id = second; copy.SequencePurpose = "SALE"; copy.IdempotencyKey = $"ipn:{Guid.NewGuid():N}"; copy.Status = InvoiceStatus.Ready; copy.LastErrorCode = null; copy.Version = 1;
                copy.CreatedAt = DateTimeOffset.UtcNow; copy.UpdatedAt = copy.CreatedAt;
                db.Invoices.Add(copy);
                await db.SaveChangesAsync();
            }
            await MoveAsync(second, invoice => { invoice.Status = InvoiceStatus.Rejected; invoice.LastErrorCode = "EFATURAM_REQUEST_REJECTED"; });

            var back = Assert.Single((await Page()).Items, x => x.OrderNumber == "IPN-O2-ORD");
            Assert.Equal(("creation-refused", (InvoiceReviewMarkView?)null), (back.ReviewReason, back.ReviewMark));
            Assert.Equal(second, back.InvoiceId);
            Assert.DoesNotContain((await Page("REVIEW_MARKED")).Items, x => x.OrderNumber == "IPN-O2-ORD");
            await using var check = fixture.CreateContext();
            Assert.False(await check.InvoiceReviewMarks.AnyAsync(x => x.TenantId == seed.TenantId));
            Assert.Equal(1, await check.AuditLogs.CountAsync(x => x.TenantId == seed.TenantId && x.Action == InvoiceProblemNotices.MarkExpiredAction));
        }
        finally
        {
            await DeleteAsync(seed.TenantId);
        }
    }

    // Scan 1 Dec 2026 O-3: a package or status movement that does not change "this order needs no invoice" touches no mark and
    // raises no notice; a real move does (to "needs an invoice": a new occurrence; back: the open notice closes).
    [PostgreSqlFact]
    public async Task OnlyARealMoveOfTheOrdersClassificationActsOnAStoppedInvoice()
    {
        var seed = await SeedAsync("IPN-O3", InvoiceStatus.Completed);
        try
        {
            var invoiceId = await AddOrderAsync(seed, "IPN-O3-ORD", InvoiceStatus.Ready, null, null, returnInvoiceId: true);
            Guid orderId, packageId;
            await using (var db = fixture.CreateContext())
            {
                var invoice = await db.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoiceId);
                (orderId, packageId) = (invoice.OrderId, invoice.PackageId!.Value);
                db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, OrderId = orderId, ExternalLineId = "IPN-O3-line", Sku = "SKU-O3", Barcode = "BAR-O3", TitleSnapshot = "Ürün", OrderedQuantity = 1, ShippedQuantity = 1, UnitPrice = 120m, VatRate = 20m, SourceSnapshotJson = "{}", RawStatus = "Delivered", Version = 1 });
                await db.SaveChangesAsync();
            }
            // Stopped as "cancelled" while the order needs its invoice (a stale read): announced once, as any refusal.
            await MoveAsync(invoiceId, invoice => { invoice.PackageId = null; invoice.Status = InvoiceStatus.ManualReview; invoice.LastErrorCode = InvoiceNoInvoiceDuePolicy.CancelledCode; });
            async Task<List<PanelNotification>> Mine() => (await NoticesAsync(seed.TenantId)).Where(x => x.ClientKey.Contains(invoiceId.ToString("N"))).ToList();
            Assert.Single(await Mine());
            async Task<InvoiceWorkspacePageView> Review()
            {
                await using var read = fixture.CreateContext();
                return await Billing(read).WorkspacePageAsync(seed.TenantId, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 50, Tab: "REVIEW"), CancellationToken.None);
            }
            var row = Assert.Single((await Review()).Items, x => x.OrderNumber == "IPN-O3-ORD");
            await using (var db = fixture.CreateContext())
                Assert.Equal(1, (await Billing(db).MarkReviewedAsync(seed.TenantId, Guid.CreateVersion7(), new InvoiceReviewMarkCommand([new(row.PackageId, row.ReviewKey)], null), "corr-o3", CancellationToken.None)).Value!.Marked);

            async Task MovePackage(ShipmentPackageStatus status)
            {
                await using var db = fixture.CreateContext();
                var package = await db.ShipmentPackages.SingleAsync(x => x.Id == packageId);
                package.Status = status; package.RawStatus = status.ToString(); package.UpdatedAt = DateTimeOffset.UtcNow; package.Version++;
                await db.SaveChangesAsync();
            }
            // Shipped → Delivered: the order still needs its invoice. Nothing moves: the mark holds, no second notice.
            await MovePackage(ShipmentPackageStatus.Shipped);
            await MovePackage(ShipmentPackageStatus.Delivered);
            Assert.Equal(["INFO"], (await Mine()).Select(x => x.Severity));
            Assert.DoesNotContain((await Review()).Items, x => x.OrderNumber == "IPN-O3-ORD");
            await using (var check = fixture.CreateContext())
                Assert.True(await check.InvoiceReviewMarks.AnyAsync(x => x.TenantId == seed.TenantId && x.InvoiceId == invoiceId));

            // A real move to "no invoice needed" (the package is cancelled) and back (it returns): one new occurrence.
            await MovePackage(ShipmentPackageStatus.Cancelled);
            Assert.Single(await Mine());
            await MovePackage(ShipmentPackageStatus.Delivered);
            var notices = await Mine();
            Assert.Equal(2, notices.Count);
            Assert.Equal(PanelNotificationSeverities.Error, notices.Single(x => x.ClientKey.EndsWith(":2")).Severity);
            Assert.Contains((await Review()).Items, x => x.OrderNumber == "IPN-O3-ORD" && x.ReviewMark is null);
            // Back to "no invoice needed": the open notice closes as "Fatura Gerekmiyor"; a repeat changes nothing.
            await MovePackage(ShipmentPackageStatus.Cancelled);
            await MovePackage(ShipmentPackageStatus.Cancelled);
            var closed = (await Mine()).Single(x => x.ClientKey.EndsWith(":2"));
            Assert.Equal(("INFO", "Fatura Gerekmiyor"), (closed.Severity, closed.Title));
            Assert.Equal(2, (await Mine()).Count);
        }
        finally
        {
            await DeleteAsync(seed.TenantId);
        }
    }

    // Review 1 Dec 2026: Trendyol splits a package and the new one is not read yet, so the last check finds the order fully
    // cancelled and stops the approved invoice. That is silent only while the order still needs no invoice: once the new
    // package arrives the refusal is a problem again (a bell notice, and the row is back in İncelenecekler, out of
    // "İptal ve İade").
    [PostgreSqlFact]
    public async Task AStopForAnOrderThatLooksCancelledComesBackWhenTheSplitPackageArrives()
    {
        var seed = await SeedAsync("IPN-S", InvoiceStatus.Completed);
        try
        {
            var invoiceId = await AddOrderAsync(seed, "IPN-S-SPLIT", InvoiceStatus.Ready, null, null, returnInvoiceId: true);
            Guid orderId;
            await using (var db = fixture.CreateContext())
            {
                orderId = await db.Invoices.Where(x => x.Id == invoiceId).Select(x => x.OrderId).SingleAsync();
                db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, OrderId = orderId, ExternalLineId = "IPN-S-line", Sku = "SKU-S", Barcode = "BAR-S", TitleSnapshot = "Ürün", OrderedQuantity = 1, ShippedQuantity = 1, UnitPrice = 120m, VatRate = 20m, SourceSnapshotJson = "{}", RawStatus = "Delivered", Version = 1 });
                // The split: the old package is cancelled, the new one is not read yet.
                var old = await db.ShipmentPackages.SingleAsync(x => x.OrderId == orderId);
                old.Status = ShipmentPackageStatus.Cancelled;
                old.UpdatedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
            }
            await using (var check = fixture.CreateContext())
            {
                var invoice = await check.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoiceId);
                Assert.Equal(InvoiceNoInvoiceDuePolicy.CancelledCode, (await InvoicePreIssueCheck.CheckAsync(check, invoice, CancellationToken.None))?.Code);
            }
            // The job stores that refusal: no notice while the order looks cancelled; the row is in "İptal ve İade".
            // (An order-level invoice, as the panel drafts them: bound to the order, not to the old package.)
            await MoveAsync(invoiceId, invoice => { invoice.PackageId = null; invoice.Status = InvoiceStatus.ManualReview; invoice.LastErrorCode = InvoiceNoInvoiceDuePolicy.CancelledCode; });
            Assert.DoesNotContain(await NoticesAsync(seed.TenantId), x => x.ClientKey.Contains(invoiceId.ToString("N")));
            async Task<InvoiceWorkspacePageView> Page(string tab)
            {
                await using var read = fixture.CreateContext();
                return await Billing(read).WorkspacePageAsync(seed.TenantId, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 50, Tab: tab), CancellationToken.None);
            }
            Assert.Contains((await Page(InvoiceNoInvoiceDuePolicy.CancelledTab)).Items, x => x.OrderNumber == "IPN-S-SPLIT" && x.NoInvoiceDue == "CANCELLED");
            Assert.DoesNotContain((await Page("REVIEW")).Items, x => x.OrderNumber == "IPN-S-SPLIT");

            // The new package of the split arrives: the order needs its invoice again.
            await using (var db = fixture.CreateContext())
            {
                var now = DateTimeOffset.UtcNow;
                db.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.MarketplaceId, OrderId = orderId, ExternalPackageId = "IPN-S-SPLIT-pkg2", GrossAmount = 120m, NetAmount = 120m, CargoProviderExternalId = "YKMP", Status = ShipmentPackageStatus.Delivered, RawStatus = "Delivered", StatusOccurredAt = now, MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 });
                await db.SaveChangesAsync();
            }
            var notice = Assert.Single(await NoticesAsync(seed.TenantId), x => x.ClientKey.Contains(invoiceId.ToString("N")));
            Assert.Equal($"{InvoiceProblemNoticePolicy.KeyStem(invoiceId, InvoiceProblemNoticePolicy.State.CreationRefused)}1", notice.ClientKey);
            Assert.Equal("Fatura Oluşturulamadı", notice.Title);
            var review = await Page("REVIEW");
            Assert.Contains(review.Items, x => x.OrderNumber == "IPN-S-SPLIT" && x.ReviewReason == "creation-refused" && x.NoInvoiceDue is null);
            Assert.DoesNotContain((await Page(InvoiceNoInvoiceDuePolicy.CancelledTab)).Items, x => x.OrderNumber == "IPN-S-SPLIT");
        }
        finally
        {
            await DeleteAsync(seed.TenantId);
        }
    }

    // Review 29 Nov 2026: a mark holds for one occurrence. The same refusal with the same code after a resend is a new one
    // (the bell opens a new notice): the row is back in İncelenecekler. A Shopify row whose hand-set state was set and taken
    // back is a new "İncelenecek" too.
    [PostgreSqlFact]
    public async Task AMarkHoldsForOneOccurrenceAndANewOneBringsTheRowBack()
    {
        var seed = await SeedAsync("IPN-R", InvoiceStatus.Accepted);
        var shop = await SeedAsync("IPN-RS", InvoiceStatus.Completed, platformCode: "SHOPIFY");
        try
        {
            await MoveAsync(seed.InvoiceId, invoice => { invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; });
            var shopPackage = await AddOrderAsync(shop, "IPN-RS-SHP", null, null, null);
            var userId = Guid.CreateVersion7();
            async Task<InvoiceWorkspacePageView> Page(Guid tenantId, string? status = null)
            {
                await using var read = fixture.CreateContext();
                return await Billing(read).WorkspacePageAsync(tenantId, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 50, Tab: "REVIEW", InvoiceStatus: status), CancellationToken.None);
            }
            async Task MarkAll(Guid tenantId)
            {
                var rows = (await Page(tenantId)).Items.Select(x => new InvoiceReviewMarkTarget(x.PackageId, x.ReviewKey)).ToList();
                await using var db = fixture.CreateContext();
                Assert.Equal(rows.Count, (await Billing(db).MarkReviewedAsync(tenantId, userId, new InvoiceReviewMarkCommand(rows, null), "corr-r", CancellationToken.None)).Value!.Marked);
            }

            await MarkAll(seed.TenantId);
            Assert.Equal(0, (await Page(seed.TenantId)).ReviewCount);
            // Sent again (no longer a problem), refused again with the same code: a new notice and the row is back.
            await MoveAsync(seed.InvoiceId, invoice => { invoice.Status = InvoiceStatus.MarketplacePending; invoice.LastErrorCode = null; });
            await MoveAsync(seed.InvoiceId, invoice => { invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; });
            Assert.Contains($"invoice-problem:{seed.InvoiceId:N}:delivery-failed:2", (await NoticesAsync(seed.TenantId)).Select(x => x.ClientKey));
            var back = await Page(seed.TenantId);
            Assert.Equal(1, back.ReviewCount);
            Assert.Null(Assert.Single(back.Items).ReviewMark);
            Assert.Empty((await Page(seed.TenantId, "REVIEW_MARKED")).Items);

            // A save that does not move the invoice into a problem state keeps the mark.
            await MarkAll(seed.TenantId);
            await MoveAsync(seed.InvoiceId, invoice => invoice.LastErrorCode = "HEPSIBURADA_REMOTE_ERROR");
            await MoveAsync(seed.InvoiceId, invoice => invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED");
            Assert.Equal(0, (await Page(seed.TenantId)).ReviewCount);

            // "İncelenecek": a hand-set state set and taken back is a new occurrence.
            await MarkAll(shop.TenantId);
            Assert.Equal(0, (await Page(shop.TenantId)).ReviewCount);
            foreach (var status in new[] { "UPLOADED", null })
            {
                await using var db = fixture.CreateContext();
                var package = await db.ShipmentPackages.SingleAsync(x => x.Id == shopPackage);
                package.ManualInvoiceStatus = status;
                await db.SaveChangesAsync();
            }
            Assert.Equal(["IPN-RS-SHP"], (await Page(shop.TenantId)).Items.Select(x => x.OrderNumber));

            // Every removal is audited with the mark's reason, who had marked it and why it ended (the owner can read why a
            // row came back), in its own tenant only.
            async Task<List<AuditLog>> Expired(Guid tenantId)
            {
                await using var db = fixture.CreateContext();
                return await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == tenantId && x.Action == "INVOICE_REVIEW_MARK_EXPIRED").OrderBy(x => x.Id).ToListAsync();
            }
            var problemExpiry = Assert.Single(await Expired(seed.TenantId));
            Guid seedPackage;
            await using (var db = fixture.CreateContext())
                seedPackage = await db.ShipmentPackages.Where(x => x.TenantId == seed.TenantId).Select(x => x.Id).SingleAsync();
            Assert.Equal(("ShipmentPackage", (string?)seedPackage.ToString("D"), (Guid?)null), (problemExpiry.TargetType, problemExpiry.TargetId, problemExpiry.ActorUserId));
            Assert.StartsWith("delivery-failed:REMOTE_INVOICE_REJECTED (işaretleyen: ", problemExpiry.Reason, StringComparison.Ordinal);
            Assert.EndsWith("Fatura yeniden bir sorun durumuna girdi; satır İncelenecekler'e döndü.", problemExpiry.Reason, StringComparison.Ordinal);
            var packageExpiry = Assert.Single(await Expired(shop.TenantId));
            Assert.StartsWith("shopify-unconfirmed: (işaretleyen: ", packageExpiry.Reason, StringComparison.Ordinal);

            // The invoice check writes the marketplace state past the change tracker (a guarded update): a changed state
            // ends the mark there too, audited alike; the same state written again keeps it.
            await MarkAll(shop.TenantId);
            async Task WriteObservation(MarketplaceInvoiceStatus? status)
            {
                await using var db = fixture.CreateContext();
                var package = await db.ShipmentPackages.SingleAsync(x => x.Id == shopPackage);
                package.MarketplaceInvoiceStatus = status ?? package.MarketplaceInvoiceStatus;
                package.MarketplaceInvoiceObservedAt = DateTimeOffset.UtcNow;
                Assert.True(await InvoiceReconciliationService.WriteGuardedPackageInvoiceAsync(db, db.Entry(package), CancellationToken.None));
            }
            await WriteObservation(null);
            Assert.Equal(0, (await Page(shop.TenantId)).ReviewCount);
            await WriteObservation(MarketplaceInvoiceStatus.Invoiced);
            await using (var check = fixture.CreateContext())
                Assert.Equal(0, await check.InvoiceReviewMarks.CountAsync(x => x.TenantId == shop.TenantId));
            Assert.Equal(2, (await Expired(shop.TenantId)).Count);
            Assert.Single(await Expired(seed.TenantId));
        }
        finally { await DeleteAsync(seed.TenantId); await DeleteAsync(shop.TenantId); }
    }

    // Review 29 Nov 2026: the owner marks the state he saw (a moved-on row is Changed, nothing written); another tenant's
    // package is never marked; "İşareti Kaldır" reopens the issue only while its situation holds; two marks of the same row
    // at once both answer as usual.
    [PostgreSqlFact]
    public async Task AMarkIsMadeOnlyForTheSeenStateOfOwnRowsAndItsUndoReopensOnlyAHoldingIssue()
    {
        var seed = await SeedAsync("IPN-S", InvoiceStatus.Completed);
        var other = await SeedAsync("IPN-SO", InvoiceStatus.Accepted);
        try
        {
            var adjustmentInvoice = await AddOrderAsync(seed, "IPN-S-ADJ", InvoiceStatus.Completed, null, "r-sadj", returnInvoiceId: true);
            await MoveAsync(adjustmentInvoice, invoice => { invoice.Status = InvoiceStatus.AdjustmentRequired; invoice.LastErrorCode = "INVOICE_ADJUSTMENT_REQUIRED"; });
            await MoveAsync(other.InvoiceId, invoice => { invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; });
            var now = DateTimeOffset.UtcNow;
            await using (var db = fixture.CreateContext())
            {
                db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, DedupeKey = InvoiceAdjustmentTracking.AdjustmentIssueKey(adjustmentInvoice), Code = "INVOICE_ADJUSTMENT_REQUIRED", Summary = "IPN-S-ADJ düzeltme", Status = IssueStatus.Open, FirstSeenAt = now, LastSeenAt = now, OccurrenceCount = 1 });
                await db.SaveChangesAsync();
            }
            async Task<InvoiceWorkspacePageView> Page(Guid tenantId)
            {
                await using var read = fixture.CreateContext();
                return await Billing(read).WorkspacePageAsync(tenantId, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 50, Tab: "REVIEW"), CancellationToken.None);
            }
            async Task<InvoiceReviewMarkResult> Mark(Guid tenantId, params InvoiceReviewMarkTarget[] rows)
            {
                await using var db = fixture.CreateContext();
                return (await Billing(db).MarkReviewedAsync(tenantId, Guid.CreateVersion7(), new InvoiceReviewMarkCommand(rows, null), "corr-s", CancellationToken.None)).Value!;
            }
            async Task<int> MarkRows(Guid tenantId)
            {
                await using var db = fixture.CreateContext();
                return await db.InvoiceReviewMarks.CountAsync(x => x.TenantId == tenantId);
            }
            var row = Assert.Single((await Page(seed.TenantId)).Items);
            var otherRow = Assert.Single((await Page(other.TenantId)).Items);
            Assert.Equal("adjustment-required:INVOICE_ADJUSTMENT_REQUIRED", row.ReviewKey);

            // A state the owner did not see: nothing is written, the row is Changed.
            Assert.Equal(new InvoiceReviewMarkResult(0, 0, 1), await Mark(seed.TenantId, new InvoiceReviewMarkTarget(row.PackageId, "adjustment-required:SOMETHING_ELSE")));
            Assert.Equal(0, await MarkRows(seed.TenantId));
            // Another tenant's package, with the key its own owner sees: skipped, nothing written there.
            Assert.Equal(new InvoiceReviewMarkResult(0, 1, 0), await Mark(seed.TenantId, new InvoiceReviewMarkTarget(otherRow.PackageId, otherRow.ReviewKey)));
            Assert.Equal(0, await MarkRows(other.TenantId));
            await using (var check = fixture.CreateContext())
                Assert.Equal(0, await check.AuditLogs.CountAsync(x => x.TenantId == other.TenantId && x.Action == "INVOICE_REVIEW_MARKED"));

            // Two marks of the same row at once: both answer, one mark stands.
            var seenRow = new InvoiceReviewMarkTarget(row.PackageId, row.ReviewKey);
            var both = await Task.WhenAll(Mark(seed.TenantId, seenRow), Mark(seed.TenantId, seenRow));
            Assert.All(both, result => Assert.Equal(1, result.Marked));
            Assert.Equal(1, await MarkRows(seed.TenantId));

            // The situation moved on (still a correction, under another code): taking the mark back leaves the issue resolved.
            await MoveAsync(adjustmentInvoice, invoice => invoice.LastErrorCode = "INVOICE_ADJUSTMENT_AMOUNT_CHANGED");
            await using (var db = fixture.CreateContext())
                Assert.Equal(1, (await Billing(db).ClearReviewMarksAsync(seed.TenantId, Guid.CreateVersion7(), new InvoiceReviewClearCommand([row.PackageId]), "corr-s", CancellationToken.None)).Value!.Cleared);
            await using (var check = fixture.CreateContext())
                Assert.Equal(IssueStatus.Resolved, (await check.OperationalIssues.AsNoTracking().SingleAsync(x => x.DedupeKey == InvoiceAdjustmentTracking.AdjustmentIssueKey(adjustmentInvoice))).Status);
        }
        finally
        {
            await using (var db = fixture.CreateContext())
                await db.OperationalIssues.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
            await DeleteAsync(seed.TenantId);
            await DeleteAsync(other.TenantId);
        }
    }

    // ARC-002 / COD-001 (audit 6 Dec 2026): a notice that cannot be written still never fails the invoice save it reports
    // on (as before), and the failure is now logged as a warning instead of vanishing.
    [PostgreSqlFact]
    public async Task ANoticeThatCannotBeWrittenIsLoggedAndTheInvoiceSaveStands()
    {
        var seed = await SeedAsync("IPN-L", InvoiceStatus.Accepted);
        var logs = new InvoiceProblemNoticeFailureLogTests.CapturedLogs();
        try
        {
            InvoiceProblemNotices.ResetFailureLogs();
            await using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ConnectionString)
                .UseLoggerFactory(logs.Factory).AddInterceptors(new RefuseNoticeInsert()).Options))
            {
                var invoice = await db.Invoices.SingleAsync(x => x.Id == seed.InvoiceId);
                invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; invoice.Version++;
                await db.SaveChangesAsync();
            }
            await using (var read = fixture.CreateContext())
                Assert.Equal(InvoiceStatus.MarketplaceFailed, (await read.Invoices.AsNoTracking().SingleAsync(x => x.Id == seed.InvoiceId)).Status);
            Assert.Empty(await NoticesAsync(seed.TenantId));
            var warning = Assert.Single(logs.Warnings);
            Assert.Contains($"step {InvoiceProblemNotices.WriteStep} failed", warning.Message, StringComparison.Ordinal);
            Assert.IsType<InvalidOperationException>(warning.Exception);
        }
        finally { await DeleteAsync(seed.TenantId); }
    }

    // The synchronous save runs the same save path, notices included (it was a hand-kept copy of it).
    [PostgreSqlFact]
    public async Task ASynchronousSaveAnnouncesAsTheAsynchronousOneDoes()
    {
        var seed = await SeedAsync("IPN-S", InvoiceStatus.Accepted);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var invoice = await db.Invoices.SingleAsync(x => x.Id == seed.InvoiceId);
                invoice.Status = InvoiceStatus.MarketplaceFailed; invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED"; invoice.Version++;
                db.SaveChanges();
            }
            await using (var read = fixture.CreateContext())
                Assert.Equal(1, await read.IntegrationOutboxEvents.CountAsync(x => x.TenantId == seed.TenantId && x.AggregateId == seed.InvoiceId && x.OperationType == "updated"));
            Assert.Equal($"invoice-problem:{seed.InvoiceId:N}:delivery-failed:1", Assert.Single(await NoticesAsync(seed.TenantId)).ClientKey);
        }
        finally { await DeleteAsync(seed.TenantId); }
    }

    private static string ConnectionString => Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")
        ?? "Host=localhost;Port=5432;Database=marketplacehub;Username=marketplacehub;Password=development-only";

    // The notification row's insert fails as a broken notice write would; every other statement runs.
    private sealed class RefuseNoticeInsert : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("INSERT INTO ops.panel_notifications", StringComparison.Ordinal)
                ? throw new InvalidOperationException("notice write refused by the test")
                : base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    private sealed record Seed(Guid TenantId, Guid MarketplaceId, Guid ProviderId, Guid ProfileId, Guid PolicyId, Guid InvoiceId, string OrderNumber);

    private InvoicingBillingService Billing(AppDbContext db)
    {
        var dataProtection = new EphemeralDataProtectionProvider();
        return InvoicingBillingServiceGraph.Create(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, null!);
    }

    private async Task<Seed> SeedAsync(string code, InvoiceStatus status, string? errorCode = null, string? reference = "remote", int attempts = 0, string platformCode = "TRENDYOL")
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..30], DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var marketplace = Connection(tenant.Id, platformCode, $"Mağaza {code}");
        var provider = Connection(tenant.Id, "TRENDYOL_EFATURAM", "E-Faturam");
        var profile = new LegalEntityProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "profile", ProtectedTaxId = "protected", MaskedTaxId = "E-Faturam", AddressSnapshotJson = "{}", ContactSnapshotJson = "{}", Status = "ACTIVE", CreatedAt = now, UpdatedAt = now };
        var policy = new InvoicePolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProviderConnectionId = provider.Id, TriggerState = "MANUAL_CONFIRMED", PackageScope = "SHIPMENT_PACKAGE", DueRule = "IMMEDIATE", RoundingRule = "LINE_HALF_AWAY_FROM_ZERO", AdjustmentRule = "REJECT_OVER_ONE_KURUS", CreatedAt = now, UpdatedAt = now };
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            db.PlatformConnections.AddRange(marketplace, provider);
            db.LegalEntityProfiles.Add(profile);
            db.InvoicePolicies.Add(policy);
            await db.SaveChangesAsync();
        }
        var seed = new Seed(tenant.Id, marketplace.Id, provider.Id, profile.Id, policy.Id, Guid.Empty, code);
        var invoiceId = await AddOrderAsync(seed, code, status, errorCode, reference is null ? null : $"{reference}-{code}", attempts, returnInvoiceId: true);
        return seed with { InvoiceId = invoiceId };
    }

    // An order with a delivered package and, unless status is null, its sale invoice; returns the package id (or the
    // invoice id). Inserted rows are never announced: only a save that moves a stored invoice is.
    private async Task<Guid> AddOrderAsync(Seed seed, string orderNumber, InvoiceStatus? status, string? errorCode, string? reference, int attempts = 0, bool returnInvoiceId = false)
    {
        var now = DateTimeOffset.UtcNow;
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.MarketplaceId, ExternalOrderId = $"{orderNumber}-ext", OrderNumber = orderNumber, Currency = "TRY", GrossAmount = 120m, NetAmount = 120m, OrderedAt = now.AddDays(-3), LastRemoteModifiedAt = now.AddDays(-3), CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
        var package = new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.MarketplaceId, OrderId = order.Id, ExternalPackageId = $"{orderNumber}-pkg", GrossAmount = 120m, NetAmount = 120m, CargoProviderExternalId = "YKMP", Status = ShipmentPackageStatus.Delivered, RawStatus = "Delivered", StatusOccurredAt = now.AddDays(-1), MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var invoiceId = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        db.Orders.Add(order);
        db.ShipmentPackages.Add(package);
        if (status is { } invoiceStatus)
            db.Invoices.Add(new Invoice
            {
                Id = invoiceId,
                TenantId = seed.TenantId,
                OrderId = order.Id,
                PackageId = package.Id,
                OrderFiscalGuarded = true,
                ProviderConnectionId = seed.ProviderId,
                LegalEntityProfileId = seed.ProfileId,
                InvoicePolicyId = seed.PolicyId,
                InvoiceType = "EARSIVFATURA",
                SequencePurpose = "SALE",
                Status = invoiceStatus,
                Currency = "TRY",
                TaxExclusiveTotal = 100m,
                TaxTotal = 20m,
                PayableTotal = 120m,
                Note = InvoiceAmounts.TurkishInvoiceNote(120m),
                IdempotencyKey = $"ipn:{Guid.NewGuid():N}",
                ExternalReference = reference,
                InvoiceNumber = reference is null ? null : $"GIB2026{Random.Shared.Next(100000000, 999999999)}",
                LastErrorCode = errorCode,
                DeliveryRetryAttempts = attempts,
                IssuedAt = now.AddDays(-1),
                CreatedAt = now.AddDays(-1),
                UpdatedAt = now.AddDays(-1),
                Version = 1
            });
        await db.SaveChangesAsync();
        return returnInvoiceId ? invoiceId : package.Id;
    }

    private static PlatformConnection Connection(Guid tenantId, string platformCode, string displayName) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = displayName,
        ExternalStoreId = $"{platformCode}-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = platformCode == "TRENDYOL_EFATURAM" ? "1.0.0" : "V1",
        SettingsJson = "{}"
    };

    // A save of a stored invoice, as the jobs make them (a new version, the time it changed).
    private async Task UpdateAsync(Guid invoiceId, Action<Invoice> change, bool bumpVersion = true)
    {
        await using var db = fixture.CreateContext();
        var invoice = await db.Invoices.SingleAsync(x => x.Id == invoiceId);
        change(invoice);
        if (bumpVersion) { invoice.Version++; invoice.UpdatedAt = DateTimeOffset.UtcNow; }
        await db.SaveChangesAsync();
    }

    private async Task<List<PanelNotification>> NoticesAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId && x.ClientKey.StartsWith("invoice-problem:")).OrderBy(x => x.ClientKey).ToListAsync();
    }

    private async Task DeleteAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.PanelNotifications.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AuditLogs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Invoices.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoicePolicies.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.LegalEntityProfiles.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
    }
}
