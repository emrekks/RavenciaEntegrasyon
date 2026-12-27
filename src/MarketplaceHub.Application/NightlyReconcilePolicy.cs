namespace MarketplaceHub.Application;

// Nightly "read, compare, send the differences, prove" (plan of 2 Dec 2026, §1-4, phases A2 and A3): the pure rules of a
// SHADOW or DIFF run of "Stok ve Fiyat Kontrolü". The read (a Pazaryeri Karşılaştırması of the stock and the prices)
// says per variant what differs; NightlyDiffPolicy picks what a DIFF run sends (§3.2); NightlyVerifyPolicy says per line
// whether the proof read found it closed (§4.3); NightlyGatePolicy measures whether a connection may go from SHADOW to
// DIFF (A3). No database, no marketplace: the infrastructure feeds them what it read.

// The outcome of a line after the proof read (§4.3).
public static class NightlyReconcileOutcomes
{
    public const string Closed = "CLOSED";
    public const string ClosedPanelMoved = "CLOSED_PANEL_MOVED";
    public const string TransientOrder = "TRANSIENT_ORDER";
    public const string NotReflected = "NOT_REFLECTED";
    public const string Rejected = "REJECTED";
    public const string UnknownResult = "UNKNOWN_RESULT";
    public const string NotSentExcluded = "NOT_SENT_EXCLUDED";
    public const string TrendyolPriceRefused = "TRENDYOL_PRICE_REFUSED";
    public const string SkippedBySend = "SKIPPED_BY_SEND";
    public const string MissingSend = "MISSING_SEND";
    public const string PriceHeldFirst = "PRICE_HELD_FIRST";
    public const string PriceHeldGuard = "PRICE_HELD_GUARD";
    public const string NotProvenUnreadable = "NOT_PROVEN_UNREADABLE";
    // The proof read finished and did not list the variant ("Pazaryerinde Yok"): the product has to be looked at there.
    public const string NotProvenNotListed = "NOT_PROVEN_NOT_LISTED";
    public const string NotProvenEnded = "NOT_PROVEN_ENDED";
    public const string NotProvenReadFailed = "NOT_PROVEN_READ_FAILED";
    // §3.2: read as unknown where the send cannot change it (no panel stock record, Shopify's locations, a listing whose
    // stock Hepsiburada keeps, no panel price): never sent, counted with its reason.
    public const string NotSendable = "NOT_SENDABLE";
    // Two trusted nights in a row did not list the variant on the marketplace (owner, 25 Dec 2026): the night sends it nothing.
    public const string NotSentNotListed = "NOT_SENT_NOT_LISTED";
    // The tally keys of SHADOW's gate (OutcomeJson, A3): planned offers outside the difference set whose value the full send
    // changed (must be 0), and how many planned offers were outside the difference set at all.
    public const string MissedByDiffKey = "MISSED_BY_DIFF";
    public const string OutsideDiffKey = "OUTSIDE_DIFF";
    // The run's problem count (CountsAsProblem, the record's count) and whether its proof judged it (1) or not (0).
    public const string ProblemCountKey = "OPEN_PROBLEM";
    public const string ProvenKey = "PROVEN";
    // How many variants the night found missing for the second time (NightlyReadKinds.MissingConfirmed), sent or not.
    public const string MissingConfirmedKey = "MISSING_CONFIRMED_TOTAL";

    // A line that really did not close (phase A4): the marketplace still shows another value, refused it, answered unclear,
    // its batch never went, or the send could not take the offer (scan of 22 Dec 2026, VG2-1: two PTT AVM sizes stayed off all
    // night and nothing said so), on a difference the read could see (its stock read). Not counted: a line not proven, a skipped
    // listing, Trendyol's refused price (stock alone goes, by the owner's rule), a held price that is all that differs, a
    // listing the read did not list or could not read, a stock the marketplace keeps (Hepsiburada's depot) or one of several
    // Shopify locations (their stock was not read). A PTT AVM product goes whole, so a held price keeps its stock back
    // too: when the stock also differs, its line is NOT_SENT_EXCLUDED and counts.
    public static readonly IReadOnlyList<string> RealOpenCodes = [NotReflected, Rejected, UnknownResult, MissingSend, NotSentExcluded];

    public static bool CountsAsProblem(string? outcome, string? readOutcome, decimal? marketStockAtRead) =>
        outcome is not null && RealOpenCodes.Contains(outcome) && readOutcome == NightlyReadKinds.Different && marketStockAtRead is not null;

    // A line that says nothing of the variant's difference (B13-1): its proof showed no value, or it was sent (or could not be)
    // without the read having seen what the marketplace holds. A night of such lines never closes a difference an earlier
    // night left open. A PTT AVM sibling that rode along was read as the same, so it is no unknown.
    public static bool SaysNothing(string? outcome, string? readOutcome, decimal? marketStockAtRead) =>
        outcome is not null && (NotProvenCodes.Contains(outcome) || outcome == NotSentNotListed
            || RealOpenCodes.Contains(outcome) && readOutcome != NightlyReadKinds.Unit && !CountsAsProblem(outcome, readOutcome, marketStockAtRead));

    public static readonly IReadOnlyList<string> ClosedCodes = [Closed, ClosedPanelMoved];
    public static readonly IReadOnlyList<string> ProblemCodes = [NotReflected, Rejected, UnknownResult, NotSentExcluded, TrendyolPriceRefused, SkippedBySend, MissingSend];
    public static readonly IReadOnlyList<string> HeldCodes = [PriceHeldFirst, PriceHeldGuard];
    public static readonly IReadOnlyList<string> NotProvenCodes = [NotProvenUnreadable, NotProvenNotListed, NotProvenEnded, NotProvenReadFailed];

    public static string Kind(string code) =>
        ClosedCodes.Contains(code) ? "CLOSED"
        : ProblemCodes.Contains(code) ? "OPEN"
        : HeldCodes.Contains(code) ? "HELD"
        : NotProvenCodes.Contains(code) ? "NOT_PROVEN"
        : code == TransientOrder ? "TRANSIENT"
        : code == NotSendable ? "NOT_SENDABLE"
        : code == NotSentNotListed ? "NOT_LISTED"
        : "OTHER";

    public static string Label(string code) => code switch
    {
        Closed => "Kapandı",
        ClosedPanelMoved => "Kapandı (panel sonra değişti)",
        TransientOrder => "Geçici: gönderimden sonra sipariş ya da iptal var",
        NotReflected => "Kapanmadı: pazaryeri gönderileni göstermiyor",
        Rejected => "Kapanmadı: pazaryeri reddetti",
        UnknownResult => "Kapanmadı: gönderimin sonucu belirsiz",
        NotSentExcluded => "Kapanmadı: gönderime alınmadı",
        TrendyolPriceRefused => "Kapanmadı: Trendyol fiyatı reddetti, yalnız stok gitti",
        SkippedBySend => "Kapanmaz: gönderim bu ilanı atlıyor",
        MissingSend => "Kapanmadı: parti gönderilemedi (Eksik Bitti)",
        PriceHeldFirst => "Fiyat onay bekliyor: ilk kez gidecek",
        PriceHeldGuard => "Fiyat onay bekliyor: fiyat koruması",
        NotProvenUnreadable => "Kanıtlanamadı: kanıt okumasında değer yok",
        NotProvenNotListed => "Kanıtlanamadı: ürün pazaryeri listesinde yok",
        NotProvenEnded => "Kanıtlanamadı: çalışma bitirildi",
        NotProvenReadFailed => "Kanıtlanamadı: kanıt okuması başarısız",
        NotSendable => "Okunamadı, gönderilemez",
        NotSentNotListed => "Gönderilmedi: pazaryerinde bulunamadı",
        _ => code
    };
}

// What the read said of a variant (§3.2).
public static class NightlyReadKinds
{
    public const string Same = "SAME";
    public const string Different = "DIFFERENT";
    public const string UnreadableSent = "UNREADABLE_SENT";
    public const string UnreadableNotSendable = "UNREADABLE_NOT_SENDABLE";
    // A planned offer the read gave no row of its own (an ambiguous listing, a link the read could not tie): it goes.
    public const string NoRow = "NO_ROW";
    // A linked offer the complete read did not list ("Pazaryerinde Yok"; a list that moved under the read or came incomplete
    // gives an unknown instead). The night judges it further (FullStockReconcileNotListed): an unknown, a first miss (sent) or
    // a confirmed one, missing in two trusted nights in a row, which is told and gets nothing (owner, 25 Dec 2026).
    public const string Missing = "MISSING";
    public const string MissingFirst = "MISSING_FIRST";
    public const string MissingConfirmed = "MISSING_CONFIRMED";
    // A difference on a listing the send skips (a refused link, an archived or closed listing, an unverified Hepsiburada pair).
    public const string Skipped = "SKIPPED";
    // A PTT AVM product's sibling that rides along with a different variant of its product (the unit goes whole).
    public const string Unit = "UNIT";

    public static bool Sends(string kind) => kind is Different or UnreadableSent or NoRow or Missing or MissingFirst;
}

// One compared field of a read row, numbers parsed (null: the side is unknown).
public sealed record NightlyReadCell(string Field, string Outcome, decimal? Panel, decimal? Marketplace, string? Note);

// A comparison row of a variant: its outcome and its cells (none for a row-level result such as PTT AVM's values-only one).
// ExternalCode: the listing's own code, as the read gave it.
public sealed record NightlyReadRow(Guid VariantId, string Outcome, IReadOnlyList<NightlyReadCell> Cells, string? Note, string? ExternalCode = null);

// What the policy decided for one variant.
public sealed record NightlyDiffChoice(Guid VariantId, string Kind, string? DiffFields, string? Note)
{
    public bool StockDiff => DiffFields?.Contains("," + MarketplaceComparisonFields.Stock + ",", StringComparison.Ordinal) == true;
    public bool PriceDiff => DiffFields is { } fields && (fields.Contains("," + MarketplaceComparisonFields.SalePrice + ",", StringComparison.Ordinal) || fields.Contains("," + MarketplaceComparisonFields.ListPrice + ",", StringComparison.Ordinal));
}

public sealed record NightlyDiffSelection(IReadOnlyList<NightlyDiffChoice> Choices)
{
    public IReadOnlyList<Guid> Send => Choices.Where(choice => NightlyReadKinds.Sends(choice.Kind)).Select(choice => choice.VariantId).ToList();
    public int Count(string kind) => Choices.Count(choice => choice.Kind == kind);
    public IReadOnlyList<Guid> Of(string kind) => Choices.Where(choice => choice.Kind == kind).Select(choice => choice.VariantId).ToList();

    // The variants the read did not list, each as the night judged it.
    public NightlyDiffSelection JudgeMissing(Func<Guid, (string Kind, string Note)> judge) =>
        new([.. Choices.Select(choice => choice.Kind == NightlyReadKinds.Missing && judge(choice.VariantId) is var (kind, note) ? choice with { Kind = kind, Note = note } : choice)]);
}

public static class NightlyDiffPolicy
{
    // §3.1: the stock and the sale price everywhere; the list price only where the send carries one (Trendyol, n11,
    // Pazarama, Shopify), as the send-time price check (ScheduledViolationsAsync) does.
    public static IReadOnlyList<string> ReadFields(string platformCode) => platformCode.ToUpperInvariant() is PlatformCodes.Trendyol or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.Shopify
        ? [MarketplaceComparisonFields.Stock, MarketplaceComparisonFields.SalePrice, MarketplaceComparisonFields.ListPrice]
        : [MarketplaceComparisonFields.Stock, MarketplaceComparisonFields.SalePrice];

    // §2.3: an unknown the send cannot change is not sent: the stock of a variant without a panel stock record, of a Shopify
    // variant with several or no active locations or whose stock Shopify does not track, of a listing Hepsiburada fulfils; a
    // price the panel has none of. Decided by the comparison's own note constants (MarketplaceComparisonNotes), never by a
    // part of their text. Any other unknown (no stock in the answer, a price read as 0, PTT AVM's values-only listing, a
    // Shopify level the read missed) is sent.
    public static readonly IReadOnlySet<string> NotSendableNotes = new HashSet<string>(StringComparer.Ordinal)
    {
        MarketplaceComparisonNotes.NoInventory, MarketplaceComparisonNotes.MarketplaceFulfilled, MarketplaceComparisonNotes.MultiLocation,
        MarketplaceComparisonNotes.ShopifyNoActiveLocation, MarketplaceComparisonNotes.ShopifyNotTracked, MarketplaceComparisonNotes.NoPanelValue,
        MarketplaceComparisonNotes.NoActiveOffer,
        // A price the marketplace took and shows discounted (n11, 20 Dec 2026): sending it again changes nothing.
        MarketplaceComparisonNotes.MarketplaceDiscountShown
    };

    public static bool SendCanChange(NightlyReadCell cell) => cell.Note is null || !NotSendableNotes.Contains(cell.Note);

    // Read results that are never sent (the send puts nothing there or the compared listing stands for it).
    private static readonly string[] NotSent = [MarketplaceComparisonOutcomes.PassiveOffer, MarketplaceComparisonOutcomes.SecondListing, MarketplaceComparisonOutcomes.NotApproved, MarketplaceComparisonOutcomes.Unmatched];

    // The difference set of a complete read (§1.1, §3.2), over the candidates (the connection's active offers on a non-draft
    // card): Different rows; unknowns the send can change; candidates the read gave no row or did not list (Missing). Same, a candidate two nights
    // in a row did not list (MissingConfirmed), a skipped listing's difference, a passive offer, a second listing and a listing
    // awaiting approval are not sent. Rows of variants that are not candidates are left out.
    public static NightlyDiffSelection Select(IEnumerable<NightlyReadRow> rows, IReadOnlyCollection<Guid> candidates)
    {
        var candidateSet = candidates as IReadOnlySet<Guid> ?? candidates.ToHashSet();
        // A variant's compared row (a second listing is only named beside it).
        var byVariant = rows.Where(row => row.Outcome != MarketplaceComparisonOutcomes.SecondListing)
            .GroupBy(row => row.VariantId).ToDictionary(group => group.Key, group => group.First());
        var choices = new List<NightlyDiffChoice>();
        foreach (var variant in candidateSet.Order())
        {
            if (!byVariant.TryGetValue(variant, out var row)) { choices.Add(new(variant, NightlyReadKinds.NoRow, null, null)); continue; }
            choices.Add(Choose(row));
        }
        return new(choices);
    }

    public static NightlyDiffChoice Choose(NightlyReadRow row)
    {
        var different = row.Cells.Where(cell => cell.Outcome == MarketplaceComparisonOutcomes.Different).Select(cell => cell.Field).ToList();
        var fields = different.Count == 0 ? null : $",{string.Join(',', different)},";
        switch (row.Outcome)
        {
            case MarketplaceComparisonOutcomes.Same: return new(row.VariantId, NightlyReadKinds.Same, null, null);
            case MarketplaceComparisonOutcomes.Different: return new(row.VariantId, NightlyReadKinds.Different, fields, null);
            case MarketplaceComparisonOutcomes.Skipped: return new(row.VariantId, NightlyReadKinds.Skipped, fields, row.Note);
            case MarketplaceComparisonOutcomes.Unreadable:
                {
                    var unknown = row.Cells.Where(cell => cell.Outcome == MarketplaceComparisonOutcomes.Unreadable).ToList();
                    // A row-level unknown (PTT AVM lists a model by its values): the send can still write it.
                    var sendable = unknown.Count == 0 ? SendCanChange(new("", MarketplaceComparisonOutcomes.Unreadable, null, null, row.Note)) : unknown.Any(SendCanChange);
                    var note = unknown.Count == 0 ? row.Note : string.Join("; ", unknown.Select(cell => cell.Note).Where(text => text is not null).Distinct());
                    var unknownFields = unknown.Count == 0 ? null : $",{string.Join(',', unknown.Where(SendCanChange).Select(cell => cell.Field))},";
                    return sendable
                        ? new(row.VariantId, NightlyReadKinds.UnreadableSent, unknownFields == ",," ? null : unknownFields, note)
                        : new(row.VariantId, NightlyReadKinds.UnreadableNotSendable, null, note);
                }
            case MarketplaceComparisonOutcomes.Missing: return new(row.VariantId, NightlyReadKinds.Missing, null, row.Note);
            default:
                // A result the policy does not know is never taken for "the same": a known not-sent one stays out, anything
                // else is sent as an unknown.
                return NotSent.Contains(row.Outcome) ? new(row.VariantId, row.Outcome, null, row.Note) : new(row.VariantId, NightlyReadKinds.UnreadableSent, null, row.Note ?? row.Outcome);
        }
    }
}

// One field of a line at the proof read: the panel's expectation now (p1), what was sent (s, null: not carried), what the
// marketplace shows now (m1). Prices compare to two decimals, the stock to four.
public sealed record NightlyVerifyField(string Field, decimal? Panel, decimal? Sent, decimal? Marketplace);

public sealed record NightlyVerifyFacts(
    // The send log's last result for the variant in this run (null: none), and its error code.
    string? SendResult,
    string? SendErrorCode,
    // The composer left the variant out (planning or send time; its reason in ExcludedNote).
    bool Excluded,
    // The variant's batch never got a result (Eksik Bitti).
    bool MissingSend,
    // The read found the difference on a listing the send skips.
    bool SkippedBySend,
    // The run held the variant's price (PRICE_GUARD; FIRST_PRICE on runs before 28 Dec 2026); null: not held.
    string? PriceHeldReason,
    // Trendyol refused this price before; the stock went alone.
    bool TrendyolPriceRefused,
    // The proof read gave the variant a compared row.
    bool VerifyRowFound,
    // The fields the line is about (its differing or unknown ones; all read fields when the read had no row).
    IReadOnlyList<NightlyVerifyField> Fields,
    // The panel's stock or price version moved since the read.
    bool PanelMoved,
    // An order or cancellation of the variant on this connection since the run's read began.
    bool OrderActivity,
    // The last proof read the run takes (§4.2: at most two).
    bool FinalAttempt,
    bool Ended = false,
    bool ReadFailed = false,
    string? ExcludedNote = null,
    // The proof read did not list the variant (its row is Missing).
    bool NotListed = false);

// Retry: the line waits for the next proof read (only before the final one).
public sealed record NightlyVerifyResult(string Outcome, bool Retry, string? Note = null);

public static class NightlyVerifyPolicy
{
    private static readonly string[] Succeeded = ["APPLIED", "UNCHANGED", "SUPERSEDED"];
    private static readonly string[] Refused = ["REJECTED", "FAILED"];

    public static bool Equal(string field, decimal left, decimal right) => field == MarketplaceComparisonFields.Stock
        ? decimal.Round(left, 4, MidpointRounding.ToEven) == decimal.Round(right, 4, MidpointRounding.ToEven)
        : decimal.Round(left, 2, MidpointRounding.AwayFromZero) == decimal.Round(right, 2, MidpointRounding.AwayFromZero);

    private static bool IsPrice(string field) => field is MarketplaceComparisonFields.SalePrice or MarketplaceComparisonFields.ListPrice;

    // §4.3, in this order: an ended run or a failed proof read proves nothing; a refusal or an unknown answer is the send's
    // own result; a line that never went says why (its batch missing, a skipped listing, held prices, the composer's
    // exclusion); then the values: every field at the panel's value is closed; a field at the sent value while the panel
    // moved on is closed too; a price the run held or Trendyol refused stays open with that reason; a stock off after an
    // order waits for the next read; anything else waits once and is then "not reflected".
    public static NightlyVerifyResult Classify(NightlyVerifyFacts facts)
    {
        if (facts.Ended) return new(NightlyReconcileOutcomes.NotProvenEnded, false);
        if (facts.ReadFailed) return new(NightlyReconcileOutcomes.NotProvenReadFailed, false);
        if (facts.SendResult is { } result && Refused.Contains(result)) return new(NightlyReconcileOutcomes.Rejected, false, facts.SendErrorCode);
        if (facts.SendResult is { } unclear && !Succeeded.Contains(unclear)) return new(NightlyReconcileOutcomes.UnknownResult, false, facts.SendErrorCode);
        if (facts.SendResult is null)
        {
            if (facts.MissingSend) return new(NightlyReconcileOutcomes.MissingSend, false);
            if (facts.SkippedBySend) return new(NightlyReconcileOutcomes.SkippedBySend, false);
        }
        if (!facts.VerifyRowFound) return new(facts.NotListed ? NightlyReconcileOutcomes.NotProvenNotListed : NightlyReconcileOutcomes.NotProvenUnreadable, false);
        var known = facts.Fields.Where(field => field.Panel is not null && field.Marketplace is not null).ToList();
        var open = known.Where(field => !Equal(field.Field, field.Marketplace!.Value, field.Panel!.Value)).ToList();
        var unknown = facts.Fields.Count - known.Count;
        if (open.Count == 0)
            return unknown > 0 || facts.Fields.Count == 0 ? new(NightlyReconcileOutcomes.NotProvenUnreadable, false) : new(NightlyReconcileOutcomes.Closed, false);
        var pricesOnly = open.All(field => IsPrice(field.Field));
        if (pricesOnly && facts.PriceHeldReason is { } held)
            return new(held == FullStockReconcilePolicy.GuardHeld ? NightlyReconcileOutcomes.PriceHeldGuard : NightlyReconcileOutcomes.PriceHeldFirst, false);
        if (facts.SendResult is null) return new(NightlyReconcileOutcomes.NotSentExcluded, false, facts.ExcludedNote);
        if (pricesOnly && facts.TrendyolPriceRefused) return new(NightlyReconcileOutcomes.TrendyolPriceRefused, false);
        if (facts.PanelMoved && open.All(field => field.Sent is { } sent && Equal(field.Field, field.Marketplace!.Value, sent)))
            return new(NightlyReconcileOutcomes.ClosedPanelMoved, false);
        if (facts.OrderActivity && open.Any(field => field.Field == MarketplaceComparisonFields.Stock))
            return new(NightlyReconcileOutcomes.TransientOrder, !facts.FinalAttempt);
        return new(NightlyReconcileOutcomes.NotReflected, !facts.FinalAttempt);
    }
}

// A SHADOW night as the gate reads it.
// Proven: the proof read judged the night (a proof that failed or a run ended in its proof is not a clean night: its figures
// are unknown).
public sealed record NightlyShadowNight(int ListingsRead, int Unreadable, int MissedByDiff, bool FellBack, bool Proven = true);

public sealed record NightlyGate(int Nights, int MissedByDiff, double UnreadableShare, int Fallbacks, bool Ready, IReadOnlyList<string> Reasons);

public static class NightlyGatePolicy
{
    public const int MinimumNights = 3;
    public const double MaximumUnreadableShare = 0.05;

    // SHADOW's gate figure (A3): a planned offer DIFF would not have sent (its read result is not one DIFF sends and not
    // "the same": an unknown the send cannot change, a skipped listing, a result DIFF leaves out) whose value the full send
    // changed: for some field the proof read shows the panel's value and the first read showed another value or none. An
    // order moving the stock and a panel value that moved between the reads do not count. Unknown in the proof: not counted.
    public static bool OutsideDiff(string kind) => !NightlyReadKinds.Sends(kind) && kind is not (NightlyReadKinds.Same or NightlyReadKinds.MissingConfirmed);

    public static bool ChangedByFullSend(NightlyReadRow? read, NightlyReadRow proof, bool orderActivity) =>
        proof.Cells.Any(after => ChangedByFullSend(read?.Cells.FirstOrDefault(cell => cell.Field == after.Field), after, orderActivity));

    public static bool ChangedByFullSend(NightlyReadCell? read, NightlyReadCell proof, bool orderActivity)
    {
        if (orderActivity && proof.Field == MarketplaceComparisonFields.Stock) return false;
        if (proof.Marketplace is not { } after || proof.Panel is not { } panel) return false;
        if (read?.Panel is { } panelBefore && !NightlyVerifyPolicy.Equal(proof.Field, panelBefore, panel)) return false;
        if (!NightlyVerifyPolicy.Equal(proof.Field, after, panel)) return false;
        return read?.Marketplace is not { } before || !NightlyVerifyPolicy.Equal(proof.Field, after, before);
    }

    // A3 (owner's decision, applied by the administrator): at least three SHADOW nights, none that fell back, unknowns at most
    // 5 % of what was read (PTT AVM excepted: its values-only listings cannot be read), and no line the full send closed
    // outside the difference set. The panel warns before DIFF when it is not met; it never blocks (the owner decides).
    public static NightlyGate Evaluate(IReadOnlyList<NightlyShadowNight> nights, string platformCode)
    {
        // A night whose proof did not judge it is no evidence either way: it is left out of the nights counted.
        var counted = nights.Where(night => night.Proven || night.FellBack).ToList();
        var last = counted.Take(MinimumNights).ToList();
        var missed = last.Sum(night => night.MissedByDiff);
        var read = last.Sum(night => night.ListingsRead);
        var share = read <= 0 ? 0 : last.Sum(night => night.Unreadable) / (double)read;
        var fallbacks = last.Count(night => night.FellBack);
        var reasons = new List<string>();
        if (counted.Count < MinimumNights) reasons.Add($"En az {MinimumNights} kanıtlanmış gölge gecesi gerekir; {counted.Count} gece var.");
        if (fallbacks > 0) reasons.Add($"Son gecelerin {fallbacks} tanesinde okuma tam gönderime döndü.");
        if (!string.Equals(platformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase) && share > MaximumUnreadableShare) reasons.Add($"Okunamayan oranı %{Math.Round(share * 100, 1):0.#}; en çok %5 olmalı.");
        if (missed > 0) reasons.Add($"Yalnız farkı gönder modunun göndermeyeceği {missed} satırı tam gönderim pazaryerinde değiştirdi; yalnız fark gönderilseydi açık kalırdı.");
        return new(counted.Count, missed, share, fallbacks, reasons.Count == 0 && counted.Count >= MinimumNights, reasons);
    }
}

// The morning summary of a nightly run in words (plan of 2 Dec 2026, §6.1-6.3, phase A4): the flow row's state text, the
// one line on Genel Bakış and the problem record's summary all read these, so they never disagree.
public static class NightlySummaryText
{
    private static string Tr(int value) => TurkishNumber.Count(value);

    public const string ShortListNote = "Okunan liste öncekilerden kısa; ürünün pazaryerinde olup olmadığı bilinmiyor.";
    public const string WaitingListingNote = "Panelde onay bekleyen ya da reddedilmiş görünüyor; pazaryerinin listesinde olmaması silindiğini göstermez.";
    public const string FirstMissNote = "Pazaryerinin listesinde ilk kez görülmedi; bir sonraki gece de görülmezse bulunamadı sayılır.";
    public const string NotListedNote = "Pazaryerinin listesinde iki gece üst üste yok.";

    // "3.012 okundu, 41 fark (30 stok / 14 fiyat), 3.012 gönderildi, 39 kapandı, 2 kapanmadı, …". Unknown counts are
    // left out (never written as 0); a run that fell back says so with its reason.
    public static string Line(string mode, int sent, FullStockReconcileNightlyView nightly)
    {
        var parts = new List<string>();
        if (nightly.ListingsRead is { } read) parts.Add($"{Tr(read)} okundu");
        if (nightly.Same is { } same) parts.Add($"{Tr(same)} aynı");
        if (nightly.Diff is { } diff) parts.Add($"{Tr(diff)} fark ({Tr(nightly.DiffStock ?? 0)} stok / {Tr(nightly.DiffPrice ?? 0)} fiyat)");
        parts.Add($"{Tr(sent)} gönderildi");
        if (nightly.Closed is { } closed) parts.Add($"{Tr(closed)} kapandı");
        if ((nightly.ProblemCount ?? nightly.OpenDiff) is { } open) parts.Add($"{Tr(open)} kapanmadı");
        var notListed = nightly.Outcomes.Where(outcome => outcome.Code == NightlyReconcileOutcomes.NotProvenNotListed).Sum(outcome => outcome.Count);
        if (nightly.NotProven is > 0) parts.Add($"{Tr(nightly.NotProven.Value)} kanıtlanamadı{(notListed > 0 ? $" ({Tr(notListed)} tanesi pazaryeri listesinde yok)" : "")}");
        var withheld = nightly.Outcomes.Where(outcome => outcome.Code == NightlyReconcileOutcomes.NotSentNotListed).Sum(outcome => outcome.Count);
        var absent = nightly.MissingConfirmed ?? 0;
        if (absent > 0) parts.Add(withheld > 0 ? $"pazaryerinde bulunamayan {Tr(absent)} seçeneğe gönderilmedi" : $"pazaryerinde bulunamayan {Tr(absent)} seçenek");
        // They are counted with the unknowns (sent on PTT AVM, else not); the line names them apart.
        var unreadable = Math.Max(0, (nightly.UnreadableSent ?? 0) + (nightly.UnreadableNotSendable ?? 0) - absent);
        if (nightly.UnreadableSent is not null || nightly.UnreadableNotSendable is not null) parts.Add($"{Tr(unreadable)} okunamadı");
        if (nightly.HeldPriceDiff is > 0) parts.Add($"{Tr(nightly.HeldPriceDiff.Value)} fiyat onay bekliyor");
        if (mode == FullStockReconcileModes.Shadow && nightly.MissedByDiff is { } missed) parts.Add($"fark dışında {Tr(nightly.OutsideDiff ?? 0)} (kaçak {Tr(missed)})");
        if (nightly.FallbackReason is { } reason) parts.Add($"tam gönderime döndü: {reason.TrimEnd('.')}");
        return string.Join(", ", parts);
    }

    // unanswered: differences earlier nights left open that this night could not read. models: the model codes of the night's own
    // open lines (count), the first three named (C-01); empty: none is known.
    public static string IssueSummary(int count, int unanswered = 0, IReadOnlyCollection<string>? models = null) =>
        unanswered == 0 ? $"Son gece kontrolünde {Tr(count)} teklifin farkı kapanmadı{Named(models)}."
        : (count == 0 ? "Son gece kontrolünde" : $"Son gece kontrolünde {Tr(count)} teklifin farkı kapanmadı{Named(models)};")
            + $" önceki gecelerden kalan {Tr(unanswered)} fark okunamadı, kapandığı bilinmiyor.";

    private const int NamedModels = 3;

    private static string Named(IReadOnlyCollection<string>? models) => models is not { Count: > 0 } ? ""
        : ": " + string.Join(", ", models.Take(NamedModels)) + (models.Count > NamedModels ? $" ve {Tr(models.Count - NamedModels)} model daha" : "");

    // The record as an hourly cycle closed it (HourlyReconcilePolicy.ClearsOpenDiff); localAt: the cycle's end, Istanbul time;
    // unread: the offers it could not read, notListed: those without a listing there; none of them left open by a night.
    public static string ClosedByHourly(int count, DateTimeOffset localAt, int unread = 0, int notListed = 0) =>
        $"Son gece kontrolünde {Tr(count)} teklifin farkı kapanmamıştı. Saatlik kontrolde ({Moment(localAt)}) "
        + (unread + notListed == 0 ? "tüm teklifler okundu, kapanmamış fark kalmadı; kayıt kapatıldı."
            : $"kapanmamış fark kalmadı; {Unjudged(unread, notListed)} gecenin saydığı farklardan değil. Kayıt kapatıldı.");

    // The record as a control the owner started by hand closed it.
    public static string ClosedByManual(int count, DateTimeOffset localAt) =>
        $"Son gece kontrolünde {Tr(count)} teklifin farkı kapanmamıştı. Elle başlatılan kontrolde ({Moment(localAt)}) kapanmamış fark kalmadı; kayıt kapatıldı.";

    private const string NotCheckedStart = " Bu fark artık kontrol edilmiyor:";

    // The open record while no control that reads the marketplace is scheduled. lastReadLocal: the last one's end, Istanbul time (null: not
    // known); diffAllowed: the connection may run Yalnız Farkı Gönder (PTT AVM: Gölge only).
    public static string NotChecked(string summary, DateTimeOffset? lastReadLocal, bool diffAllowed) =>
        $"{Checked(summary)}{NotCheckedStart} pazaryerini okuyan bir kontrol zamanlanmamış{LastRead(lastReadLocal)}. "
        + $"Kapanıp kapanmadığını görmek için Stok ve Fiyat Kontrolü'nü {(diffAllowed ? "Gölge ya da Yalnız Farkı Gönder" : "Gölge")} yöntemiyle elle başlatın"
        + $" ya da zamanlamada {(diffAllowed ? "bu yöntemlerden birini" : "bu yöntemi")} seçin.";

    // The open record while no control can start on the connection, scheduled or by hand. reason: why, as the schedule's row says it
    // (FullStockReconcileRuns.SkipReason: the writes are off, the connection is passive). It only states it.
    public static string CannotCheck(string summary, DateTimeOffset? lastReadLocal, string reason) =>
        $"{Checked(summary)}{NotCheckedStart} {char.ToLower(reason[0], System.Globalization.CultureInfo.GetCultureInfo("tr-TR"))}{reason[1..].TrimEnd('.')} olduğu için"
        + $" Stok ve Fiyat Kontrolü çalışamıyor{LastRead(lastReadLocal)}.";

    private static string LastRead(DateTimeOffset? local) => local is { } at ? $", en son {Moment(at)} tarihinde bakıldı" : "";

    // The summary without that note.
    public static string Checked(string summary) => summary.IndexOf(NotCheckedStart, StringComparison.Ordinal) is >= 0 and var at ? summary[..at] : summary;

    private static string Moment(DateTimeOffset local) => local.ToString("d MMMM yyyy HH:mm", System.Globalization.CultureInfo.GetCultureInfo("tr-TR"));

    private static string Unjudged(int unread, int notListed) => (unread, notListed) switch
    {
        (_, 0) => $"okunamayan {Tr(unread)} teklif",
        (0, _) => $"ilanı olmayan {Tr(notListed)} teklif",
        _ => $"okunamayan {Tr(unread)} teklif ve ilanı olmayan {Tr(notListed)} teklif"
    };
}
