using Xunit;

namespace MarketplaceHub.Application.Tests;

// Nightly "read, compare, send the differences, prove" (plan of 2 Dec 2026, §3.2, §4.3, A3): the pure rules. Made-up values.
public sealed class NightlyReconcilePolicyTests
{
    private const string Stock = MarketplaceComparisonFields.Stock;
    private const string Sale = MarketplaceComparisonFields.SalePrice;
    private const string List = MarketplaceComparisonFields.ListPrice;

    private static NightlyReadCell Cell(string field, string outcome, decimal? panel = null, decimal? market = null, string? note = null) => new(field, outcome, panel, market, note);
    private static NightlyReadRow Row(Guid id, string outcome, params NightlyReadCell[] cells) => new(id, outcome, cells, null);

    [Fact]
    public void ReadFields_TakeTheListPriceOnlyWhereTheSendCarriesOne()
    {
        Assert.Equal([Stock, Sale, List], NightlyDiffPolicy.ReadFields("TRENDYOL"));
        Assert.Equal([Stock, Sale, List], NightlyDiffPolicy.ReadFields("SHOPIFY"));
        Assert.Equal([Stock, Sale], NightlyDiffPolicy.ReadFields("HEPSIBURADA"));
        Assert.Equal([Stock, Sale], NightlyDiffPolicy.ReadFields("PTTAVM"));
    }

    // §3.2: each read result's nightly behaviour.
    [Fact]
    public void Select_SendsDifferences_SendableUnknowns_AndPlannedOffersWithoutARow_Only()
    {
        var same = Guid.NewGuid();
        var stockDiff = Guid.NewGuid();
        var priceDiff = Guid.NewGuid();
        var noStockInAnswer = Guid.NewGuid();
        var noInventory = Guid.NewGuid();
        var fulfilled = Guid.NewGuid();
        var fulfilledPriceDiff = Guid.NewGuid();
        var shopifyUntracked = Guid.NewGuid();
        var pttValuesOnly = Guid.NewGuid();
        var skipped = Guid.NewGuid();
        var missing = Guid.NewGuid();
        var notApproved = Guid.NewGuid();
        var noRow = Guid.NewGuid();
        var notCandidate = Guid.NewGuid();
        var rows = new List<NightlyReadRow>
        {
            Row(same, MarketplaceComparisonOutcomes.Same, Cell(Stock, "SAME", 3, 3), Cell(Sale, "SAME", 500, 500)),
            Row(stockDiff, MarketplaceComparisonOutcomes.Different, Cell(Stock, "DIFFERENT", 3, 5), Cell(Sale, "SAME", 500, 500)),
            // A second listing of the same variant is only named beside its compared one.
            Row(stockDiff, MarketplaceComparisonOutcomes.SecondListing),
            Row(priceDiff, MarketplaceComparisonOutcomes.Different, Cell(Stock, "SAME", 3, 3), Cell(Sale, "DIFFERENT", 500, 450)),
            Row(noStockInAnswer, MarketplaceComparisonOutcomes.Unreadable, Cell(Stock, "UNREADABLE", note: MarketplaceComparisonNotes.NoStockInAnswer), Cell(Sale, "SAME", 500, 500)),
            Row(noInventory, MarketplaceComparisonOutcomes.Unreadable, Cell(Stock, "UNREADABLE", note: MarketplaceComparisonNotes.NoInventory), Cell(Sale, "SAME", 500, 500)),
            Row(fulfilled, MarketplaceComparisonOutcomes.Unreadable, Cell(Stock, "UNREADABLE", note: MarketplaceComparisonNotes.MarketplaceFulfilled), Cell(Sale, "SAME", 500, 500)),
            // K-1: a listing whose stock Hepsiburada keeps, with a price difference: it goes (price only, by the composer).
            Row(fulfilledPriceDiff, MarketplaceComparisonOutcomes.Different, Cell(Stock, "UNREADABLE", note: MarketplaceComparisonNotes.MarketplaceFulfilled), Cell(Sale, "DIFFERENT", 500, 480)),
            Row(shopifyUntracked, MarketplaceComparisonOutcomes.Unreadable, Cell(Stock, "UNREADABLE", note: MarketplaceComparisonNotes.ShopifyNotTracked), Cell(Sale, "SAME", 500, 500)),
            new(pttValuesOnly, MarketplaceComparisonOutcomes.Unreadable, [], MarketplaceComparisonNotes.PttModelValuesOnly),
            Row(skipped, MarketplaceComparisonOutcomes.Skipped, Cell(Stock, "DIFFERENT", 3, 9)),
            Row(missing, MarketplaceComparisonOutcomes.Missing),
            Row(notApproved, MarketplaceComparisonOutcomes.NotApproved),
            Row(notCandidate, MarketplaceComparisonOutcomes.Different, Cell(Stock, "DIFFERENT", 3, 5))
        };
        var candidates = new[] { same, stockDiff, priceDiff, noStockInAnswer, noInventory, fulfilled, fulfilledPriceDiff, shopifyUntracked, pttValuesOnly, skipped, missing, notApproved, noRow };
        var selection = NightlyDiffPolicy.Select(rows, candidates);
        Assert.Equal(new[] { stockDiff, priceDiff, noStockInAnswer, fulfilledPriceDiff, pttValuesOnly, missing, noRow }.Order(), selection.Send.Order());
        var kinds = selection.Choices.ToDictionary(choice => choice.VariantId, choice => choice.Kind);
        Assert.Equal(NightlyReadKinds.Same, kinds[same]);
        Assert.Equal(NightlyReadKinds.Different, kinds[stockDiff]);
        Assert.Equal(NightlyReadKinds.UnreadableSent, kinds[noStockInAnswer]);
        Assert.Equal(NightlyReadKinds.UnreadableNotSendable, kinds[noInventory]);
        Assert.Equal(NightlyReadKinds.UnreadableNotSendable, kinds[fulfilled]);
        Assert.Equal(NightlyReadKinds.UnreadableNotSendable, kinds[shopifyUntracked]);
        Assert.Equal(NightlyReadKinds.UnreadableSent, kinds[pttValuesOnly]);
        Assert.Equal(NightlyReadKinds.Skipped, kinds[skipped]);
        // "Pazaryerinde Yok" goes with the unknowns until a second night in a row misses it (owner, 25 Dec 2026).
        var confirmed = selection.JudgeMissing(_ => (NightlyReadKinds.MissingConfirmed, NightlySummaryText.NotListedNote));
        Assert.Equal([missing], confirmed.Of(NightlyReadKinds.MissingConfirmed));
        Assert.Equal(selection.Send.Except([missing]).Order(), confirmed.Send.Order());
        Assert.Equal(selection.Send.Order(), selection.JudgeMissing(_ => (NightlyReadKinds.MissingFirst, NightlySummaryText.FirstMissNote)).Send.Order());
        Assert.False(NightlyGatePolicy.OutsideDiff(NightlyReadKinds.MissingConfirmed));
        Assert.Equal(NightlyReadKinds.Missing, kinds[missing]);
        Assert.Equal(MarketplaceComparisonOutcomes.NotApproved, kinds[notApproved]);
        Assert.Equal(NightlyReadKinds.NoRow, kinds[noRow]);
        Assert.False(kinds.ContainsKey(notCandidate));
        var choices = selection.Choices.ToDictionary(choice => choice.VariantId);
        Assert.True(choices[stockDiff].StockDiff && !choices[stockDiff].PriceDiff);
        Assert.True(choices[priceDiff].PriceDiff && !choices[priceDiff].StockDiff);
        Assert.Equal(",SALE_PRICE,", choices[fulfilledPriceDiff].DiffFields);
        Assert.Equal(",STOCK,", choices[noStockInAnswer].DiffFields);
    }

    private static NightlyVerifyFacts Facts(string? result = "APPLIED", IReadOnlyList<NightlyVerifyField>? fields = null, bool final = false, bool excluded = false, bool missing = false, bool skipped = false,
        string? held = null, bool refused = false, bool found = true, bool moved = false, bool order = false, bool ended = false, bool readFailed = false, string? error = null) =>
        new(result, error, excluded, missing, skipped, held, refused, found, fields ?? [new(Stock, 5, 5, 5)], moved, order, final, ended, readFailed);

    // §4.3: every code.
    [Fact]
    public void Classify_GivesEveryOutcomeOfThePlan()
    {
        string Code(NightlyVerifyFacts facts) => NightlyVerifyPolicy.Classify(facts).Outcome;
        Assert.Equal(NightlyReconcileOutcomes.Closed, Code(Facts()));
        // Prices to two decimals: 499.999 is 500.00.
        Assert.Equal(NightlyReconcileOutcomes.Closed, Code(Facts(fields: [new(Sale, 500m, 500m, 499.999m)])));
        Assert.Equal(NightlyReconcileOutcomes.ClosedPanelMoved, Code(Facts(fields: [new(Stock, 4, 5, 5)], moved: true)));
        var transient = NightlyVerifyPolicy.Classify(Facts(fields: [new(Stock, 5, 5, 4)], order: true));
        Assert.Equal((NightlyReconcileOutcomes.TransientOrder, true), (transient.Outcome, transient.Retry));
        var first = NightlyVerifyPolicy.Classify(Facts(fields: [new(Stock, 5, 5, 7)]));
        Assert.Equal((NightlyReconcileOutcomes.NotReflected, true), (first.Outcome, first.Retry));
        var last = NightlyVerifyPolicy.Classify(Facts(fields: [new(Stock, 5, 5, 7)], final: true));
        Assert.Equal((NightlyReconcileOutcomes.NotReflected, false), (last.Outcome, last.Retry));
        Assert.Equal(NightlyReconcileOutcomes.NotReflected, Code(Facts("UNCHANGED", [new(Stock, 5, 5, 7)], final: true)));
        var rejected = NightlyVerifyPolicy.Classify(Facts("REJECTED", error: "STOCK_REFUSED"));
        Assert.Equal((NightlyReconcileOutcomes.Rejected, "STOCK_REFUSED"), (rejected.Outcome, rejected.Note));
        Assert.Equal(NightlyReconcileOutcomes.Rejected, Code(Facts("FAILED")));
        Assert.Equal(NightlyReconcileOutcomes.UnknownResult, Code(Facts("UNKNOWN")));
        Assert.Equal(NightlyReconcileOutcomes.UnknownResult, Code(Facts("SUBMITTED")));
        Assert.Equal(NightlyReconcileOutcomes.NotSentExcluded, Code(Facts(null, [new(Stock, 5, null, 7)], excluded: true)));
        Assert.Equal(NightlyReconcileOutcomes.TrendyolPriceRefused, Code(Facts(fields: [new(Sale, 500, null, 450)], refused: true)));
        Assert.Equal(NightlyReconcileOutcomes.SkippedBySend, Code(Facts(null, skipped: true)));
        Assert.Equal(NightlyReconcileOutcomes.MissingSend, Code(Facts(null, missing: true)));
        Assert.Equal(NightlyReconcileOutcomes.PriceHeldFirst, Code(Facts(fields: [new(Sale, 500, null, 450)], held: FullStockReconcilePolicy.FirstPriceHeld)));
        Assert.Equal(NightlyReconcileOutcomes.PriceHeldGuard, Code(Facts(null, [new(Sale, 500, null, 450)], held: FullStockReconcilePolicy.GuardHeld, excluded: true)));
        Assert.Equal(NightlyReconcileOutcomes.NotProvenUnreadable, Code(Facts(found: false)));
        // VG2-2: the proof read finished without the variant: the product is not on the marketplace's list.
        Assert.Equal(NightlyReconcileOutcomes.NotProvenNotListed, Code(Facts(found: false) with { NotListed = true }));
        Assert.Equal(("NOT_PROVEN", "Kanıtlanamadı: ürün pazaryeri listesinde yok"), (NightlyReconcileOutcomes.Kind(NightlyReconcileOutcomes.NotProvenNotListed), NightlyReconcileOutcomes.Label(NightlyReconcileOutcomes.NotProvenNotListed)));
        Assert.Equal(NightlyReconcileOutcomes.NotProvenUnreadable, Code(Facts(fields: [new(Stock, 5, 5, null)])));
        Assert.Equal(NightlyReconcileOutcomes.NotProvenEnded, Code(Facts(ended: true)));
        Assert.Equal(NightlyReconcileOutcomes.NotProvenReadFailed, Code(Facts(readFailed: true)));
    }

    [Fact]
    public void Classify_AHeldPriceBesideAnOpenStock_IsNotHeld_AndARefusedPriceNeverHidesAStockGap()
    {
        Assert.Equal(NightlyReconcileOutcomes.NotReflected, NightlyVerifyPolicy.Classify(Facts(fields: [new(Sale, 500, null, 450), new(Stock, 5, 5, 7)], held: FullStockReconcilePolicy.FirstPriceHeld, final: true)).Outcome);
        Assert.Equal(NightlyReconcileOutcomes.NotReflected, NightlyVerifyPolicy.Classify(Facts(fields: [new(Sale, 500, null, 450), new(Stock, 5, 5, 7)], refused: true, final: true)).Outcome);
    }

    [Fact]
    public void OutcomeKinds_SplitClosedOpenHeldAndNotProven()
    {
        Assert.Equal("CLOSED", NightlyReconcileOutcomes.Kind(NightlyReconcileOutcomes.ClosedPanelMoved));
        Assert.Equal("OPEN", NightlyReconcileOutcomes.Kind(NightlyReconcileOutcomes.SkippedBySend));
        Assert.Equal("HELD", NightlyReconcileOutcomes.Kind(NightlyReconcileOutcomes.PriceHeldGuard));
        Assert.Equal("NOT_PROVEN", NightlyReconcileOutcomes.Kind(NightlyReconcileOutcomes.NotProvenEnded));
        Assert.Equal("NOT_SENDABLE", NightlyReconcileOutcomes.Kind(NightlyReconcileOutcomes.NotSendable));
        Assert.Equal("NOT_LISTED", NightlyReconcileOutcomes.Kind(NightlyReconcileOutcomes.NotSentNotListed));
    }

    // Rows as the comparison writes them: the row's outcome is the comparison's own RowOutcome over its cells.
    private static NightlyReadRow Real(Guid id, params MarketplaceComparisonCell[] cells) => new(id, MarketplaceHub.Infrastructure.Persistence.MarketplaceComparisonCells.RowOutcome(cells),
        cells.Select(cell => new NightlyReadCell(cell.Field, cell.Outcome, decimal.TryParse(cell.Panel, System.Globalization.CultureInfo.InvariantCulture, out var panel) ? panel : null,
            decimal.TryParse(cell.Marketplace, System.Globalization.CultureInfo.InvariantCulture, out var market) ? market : null, cell.Note)).ToList(), null);

    private static MarketplaceComparisonCell Stocks(decimal? panel, decimal? market, string? note = null) =>
        new(Stock, note is not null ? MarketplaceComparisonOutcomes.Unreadable : panel == market ? MarketplaceComparisonOutcomes.Same : MarketplaceComparisonOutcomes.Different, panel?.ToString(System.Globalization.CultureInfo.InvariantCulture), market?.ToString(System.Globalization.CultureInfo.InvariantCulture), note);

    private static MarketplaceComparisonCell Sales(decimal panel, decimal market) =>
        new(Sale, panel == market ? MarketplaceComparisonOutcomes.Same : MarketplaceComparisonOutcomes.Different, panel.ToString(System.Globalization.CultureInfo.InvariantCulture), market.ToString(System.Globalization.CultureInfo.InvariantCulture), null);

    // A3's figure on rows the comparison really writes: only a planned offer DIFF leaves out can count, and it counts when
    // the proof shows the panel's value where the read showed another or none. The gate is not always 0.
    [Fact]
    public void ChangedByFullSend_CountsAnOfferDiffLeftOutThatTheFullSendChanged()
    {
        var id = Guid.NewGuid();
        // Shopify with several active locations: the read cannot say the stock, DIFF leaves the offer out.
        var read = Real(id, Stocks(5, null, MarketplaceComparisonNotes.MultiLocation), Sales(500, 500));
        Assert.Equal(MarketplaceComparisonOutcomes.Unreadable, read.Outcome);
        Assert.True(NightlyGatePolicy.OutsideDiff(NightlyDiffPolicy.Choose(read).Kind));
        // After the full send the stock reads at the panel's 5: DIFF would have missed it.
        Assert.True(NightlyGatePolicy.ChangedByFullSend(read, Real(id, Stocks(5, 5), Sales(500, 500)), false));
        // Still unknown, or not at the panel's value: not counted. An order moving the stock: not counted.
        Assert.False(NightlyGatePolicy.ChangedByFullSend(read, Real(id, Stocks(5, null, MarketplaceComparisonNotes.MultiLocation), Sales(500, 500)), false));
        Assert.False(NightlyGatePolicy.ChangedByFullSend(read, Real(id, Stocks(5, 3), Sales(500, 500)), false));
        Assert.False(NightlyGatePolicy.ChangedByFullSend(read, Real(id, Stocks(5, 5), Sales(500, 500)), true));
        // A panel that moved between the reads: the event-driven send carries it in every mode.
        Assert.False(NightlyGatePolicy.ChangedByFullSend(read, Real(id, Stocks(4, 4), Sales(500, 500)), false));
        // A row the comparison calls the same has the panel's values on both sides: it can never count (and is not outside).
        var same = Real(id, Stocks(5, 5), Sales(500, 500));
        Assert.Equal(MarketplaceComparisonOutcomes.Same, same.Outcome);
        Assert.False(NightlyGatePolicy.OutsideDiff(NightlyDiffPolicy.Choose(same).Kind));
        Assert.False(NightlyGatePolicy.ChangedByFullSend(same, same, false));
        // A difference is sent by DIFF itself: never outside.
        Assert.False(NightlyGatePolicy.OutsideDiff(NightlyDiffPolicy.Choose(Real(id, Stocks(5, 7), Sales(500, 500))).Kind));
    }

    // A result the policy does not know is never "the same"; the not-sendable notes are the comparison's own constants.
    [Fact]
    public void UnknownOutcomes_AreSent_AndNotSendableNotesAreExactConstants()
    {
        var id = Guid.NewGuid();
        Assert.Equal(NightlyReadKinds.UnreadableSent, NightlyDiffPolicy.Choose(new(id, "SOMETHING_NEW", [], null)).Kind);
        Assert.Equal(MarketplaceComparisonOutcomes.PassiveOffer, NightlyDiffPolicy.Choose(new(id, MarketplaceComparisonOutcomes.PassiveOffer, [], null)).Kind);
        Assert.False(NightlyDiffPolicy.SendCanChange(new(Stock, "UNREADABLE", null, null, MarketplaceComparisonNotes.ShopifyNotTracked)));
        // A note merely containing the same words is not one of them.
        Assert.True(NightlyDiffPolicy.SendCanChange(new(Stock, "UNREADABLE", null, null, "Başka bir neden: stok gönderimi reddeder")));
        Assert.True(NightlyDiffPolicy.SendCanChange(new(Stock, "UNREADABLE", null, null, MarketplaceComparisonNotes.NoStockInAnswer)));
    }

    [Fact]
    public void Gate_NeedsThreeCleanShadowNights()
    {
        var clean = new NightlyShadowNight(1000, 10, 0, false);
        Assert.True(NightlyGatePolicy.Evaluate([clean, clean, clean], "TRENDYOL").Ready);
        var few = NightlyGatePolicy.Evaluate([clean, clean], "TRENDYOL");
        Assert.False(few.Ready);
        Assert.Contains(few.Reasons, reason => reason.Contains("3 kanıtlanmış gölge", StringComparison.Ordinal));
        var missed = NightlyGatePolicy.Evaluate([new(1000, 10, 2, false), clean, clean], "TRENDYOL");
        Assert.Equal((false, 2), (missed.Ready, missed.MissedByDiff));
        Assert.False(NightlyGatePolicy.Evaluate([new(1000, 10, 0, true), clean, clean], "TRENDYOL").Ready);
        var unreadable = new NightlyShadowNight(1000, 200, 0, false);
        Assert.False(NightlyGatePolicy.Evaluate([unreadable, unreadable, unreadable], "TRENDYOL").Ready);
        // PTT AVM's values-only listings cannot be read: its unknown share does not count.
        Assert.True(NightlyGatePolicy.Evaluate([unreadable, unreadable, unreadable], "PTTAVM").Ready);
    }

    // The morning summary's words (phase A4): unknown counts are left out, a fallback names its reason, SHADOW its gate figures.
    [Fact]
    public void SummaryText_SaysTheNightInOneLine()
    {
        var view = new FullStockReconcileNightlyView(FullStockReconcilePhases.Done, null, null, 1, null, 3012, 2940, 41, 30, 14, 25, 6, 66, 39, 2, 1, 3, 0, [], OutsideDiff: 4);
        Assert.Equal("3.012 okundu, 2.940 aynı, 41 fark (30 stok / 14 fiyat), 3.012 gönderildi, 39 kapandı, 2 kapanmadı, 3 kanıtlanamadı, 31 okunamadı, 1 fiyat onay bekliyor, fark dışında 4 (kaçak 0)",
            NightlySummaryText.Line(FullStockReconcileModes.Shadow, 3012, view));
        Assert.Contains("3 kanıtlanamadı (2 tanesi pazaryeri listesinde yok), ", NightlySummaryText.Line(FullStockReconcileModes.Diff, 41,
            view with { Outcomes = [new(NightlyReconcileOutcomes.NotProvenNotListed, "", "NOT_PROVEN", 2)] }), StringComparison.Ordinal);
        // The variants two nights did not list are named apart, not among the unread ones: withheld, or (PTT AVM) still sent.
        Assert.Contains("pazaryerinde bulunamayan 27 seçeneğe gönderilmedi, 4 okunamadı, ", NightlySummaryText.Line(FullStockReconcileModes.Diff, 41,
            view with { MissingConfirmed = 27, Outcomes = [new(NightlyReconcileOutcomes.NotSentNotListed, "", "NOT_LISTED", 27)] }), StringComparison.Ordinal);
        Assert.Contains("pazaryerinde bulunamayan 27 seçenek, 4 okunamadı, ", NightlySummaryText.Line(FullStockReconcileModes.Shadow, 41, view with { MissingConfirmed = 27 }), StringComparison.Ordinal);
        var fellBack = new FullStockReconcileNightlyView(FullStockReconcilePhases.Done, null, null, 0, "Okuma başarısız: yetki.", null, null, null, null, null, null, null, null, null, null, null, null, null, []);
        Assert.Equal("3.012 gönderildi, tam gönderime döndü: Okuma başarısız: yetki", NightlySummaryText.Line(FullStockReconcileModes.Diff, 3012, fellBack));
        Assert.Equal("Son gece kontrolünde 2 teklifin farkı kapanmadı.",
            NightlySummaryText.IssueSummary(2));
        Assert.Equal("Son gece kontrolünde 2 teklifin farkı kapanmadı; önceki gecelerden kalan 27 fark okunamadı, kapandığı bilinmiyor.", NightlySummaryText.IssueSummary(2, 27));
        Assert.Equal("Son gece kontrolünde önceki gecelerden kalan 27 fark okunamadı, kapandığı bilinmiyor.", NightlySummaryText.IssueSummary(0, 27));
        // C-01: the first three models of the open lines are named, the rest counted.
        Assert.Equal("Son gece kontrolünde 29 teklifin farkı kapanmadı: MZ1, MZ2.", NightlySummaryText.IssueSummary(29, 0, ["MZ1", "MZ2"]));
        Assert.Equal("Son gece kontrolünde 29 teklifin farkı kapanmadı: MZ1, MZ2, MZ3 ve 2 model daha; önceki gecelerden kalan 1 fark okunamadı, kapandığı bilinmiyor.",
            NightlySummaryText.IssueSummary(29, 1, ["MZ1", "MZ2", "MZ3", "MZ4", "MZ5"]));
    }

    // Scan of 22 Dec 2026, VG2-1 and B13-1: a read stock difference the send could not take is open; a line without a read value
    // says nothing (it neither opens nor closes), and a PTT AVM sibling that only rode along was read as the same.
    [Theory]
    [InlineData(NightlyReconcileOutcomes.NotSentExcluded, NightlyReadKinds.Different, 1, true, false)]
    [InlineData(NightlyReconcileOutcomes.NotSentExcluded, NightlyReadKinds.UnreadableSent, null, false, true)]
    [InlineData(NightlyReconcileOutcomes.NotProvenUnreadable, NightlyReadKinds.Different, 1, false, true)]
    [InlineData(NightlyReconcileOutcomes.NotProvenNotListed, NightlyReadKinds.Missing, null, false, true)]
    [InlineData(NightlyReconcileOutcomes.NotSentNotListed, NightlyReadKinds.MissingConfirmed, null, false, true)]
    [InlineData(NightlyReconcileOutcomes.Rejected, NightlyReadKinds.NoRow, null, false, true)]
    [InlineData(NightlyReconcileOutcomes.Rejected, NightlyReadKinds.Unit, null, false, false)]
    [InlineData(NightlyReconcileOutcomes.Closed, NightlyReadKinds.Different, 1, false, false)]
    [InlineData(NightlyReconcileOutcomes.SkippedBySend, NightlyReadKinds.Skipped, 1, false, false)]
    public void ALine_IsOpen_OrSaysNothing_OrNeither(string outcome, string read, int? marketStock, bool open, bool nothing)
    {
        Assert.Equal((open, nothing), (NightlyReconcileOutcomes.CountsAsProblem(outcome, read, marketStock), NightlyReconcileOutcomes.SaysNothing(outcome, read, marketStock)));
    }
}
