using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.N11;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.ErrorMapping;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The price/stock request rules the marketplaces' documents set (checked 30 Oct 2026).
public sealed class PriceInventoryDocComplianceTests
{
    private const string Barcode = "8680000000001";
    private const string PriceHash = "PRICE-V2";

    private static ChannelOffer Offer(string? lastPriceHash = "PRICE-V1", long? lastProjection = 1, string? lastCode = Barcode, decimal? lastQuantity = 5, decimal? lastSale = 120m, decimal? lastList = 150m) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Guid.NewGuid(),
        ConnectionId = Guid.NewGuid(),
        VariantId = Guid.NewGuid(),
        ListPrice = 150m,
        SalePrice = 120m,
        Currency = "TRY",
        VatInclusion = "INCLUDED",
        RoundingMode = "HALF_EVEN",
        Status = "ACTIVE",
        LastPriceHash = lastPriceHash,
        LastStockProjectionVersion = lastProjection,
        LastSentCode = lastCode,
        LastSentQuantity = lastQuantity,
        LastSentSalePrice = lastSale,
        LastSentListPrice = lastList
    };

    private static PriceInventoryPushLine Line(decimal quantity = 5, decimal sale = 120m, decimal list = 150m, bool quantityOmitted = false, bool priceOmitted = false, string barcode = Barcode) =>
        new(Guid.NewGuid(), Guid.NewGuid(), barcode, quantity, list, sale, "TRY", 2, 2, PriceHash, QuantityOmitted: quantityOmitted, PriceOmitted: priceOmitted);

    // Rule 1: a new version carrying the values Trendyol last confirmed sends nothing.
    [Fact]
    public void Trendyol_NewVersionsWithTheConfirmedValues_SendNothing()
    {
        var fields = PriceInventorySendPolicy.TrendyolFields(Offer(), Barcode, 5, 120m, 150m, PriceHash, 2);

        Assert.False(fields.Any);
    }

    // Rule 1: only the changed field goes; the prices stay out of a stock change (30 price requests a minute per barcode).
    [Fact]
    public void Trendyol_AStockChangeSendsTheQuantityOnly()
    {
        var fields = PriceInventorySendPolicy.TrendyolFields(Offer(), Barcode, 4, 120m, 150m, PriceHash, 2);

        Assert.True(fields.Quantity);
        Assert.False(fields.Price);
    }

    [Fact]
    public void Trendyol_APriceChangeSendsThePricesOnly()
    {
        var fields = PriceInventorySendPolicy.TrendyolFields(Offer(), Barcode, 5, 110m, 150m, PriceHash, 2);

        Assert.False(fields.Quantity);
        Assert.True(fields.Price);
    }

    // A field whose version mark did not move is not sent, even when no value was confirmed yet.
    [Fact]
    public void Trendyol_AnUnmovedMarkSendsNothingForItsField()
    {
        var fields = PriceInventorySendPolicy.TrendyolFields(Offer(lastPriceHash: PriceHash, lastCode: null), Barcode, 9, 120m, 150m, PriceHash, 2);

        Assert.True(fields.Quantity);
        Assert.False(fields.Price);
    }

    // A mark cleared on purpose (a reset, a new address), another barcode or a value never confirmed always sends.
    [Theory]
    [InlineData(null, null, Barcode)]
    [InlineData("PRICE-V1", 1L, "OTHER-BARCODE")]
    [InlineData("PRICE-V1", 1L, null)]
    public void Trendyol_ClearedMarksOrAnotherCodeSendEverythingMarked(string? lastPriceHash, long? lastProjection, string? lastCode)
    {
        var fields = PriceInventorySendPolicy.TrendyolFields(Offer(lastPriceHash, lastProjection, lastCode), Barcode, 5, 120m, 150m, PriceHash, 2);

        Assert.True(fields.Quantity);
        Assert.True(fields.Price);
    }

    [Fact]
    public void Trendyol_AClearedStockMarkSendsTheSameQuantityAgain()
    {
        var fields = PriceInventorySendPolicy.TrendyolFields(Offer(lastProjection: null), Barcode, 5, 120m, 150m, PriceHash, 2);

        Assert.True(fields.Quantity);
        Assert.False(fields.Price);
    }

    [Fact]
    public void Trendyol_PayloadLeavesOutTheFieldsNotSent()
    {
        var json = PriceInventoryComposer.TrendyolPayload([Line(quantity: 4, priceOmitted: true), Line(sale: 99.9m, quantityOmitted: true, barcode: "B2"), Line(quantity: 7, barcode: "B3")]);

        using var document = JsonDocument.Parse(json);
        var items = document.RootElement.GetProperty("items");
        Assert.Equal(4, items[0].GetProperty("quantity").GetInt32());
        Assert.False(items[0].TryGetProperty("salePrice", out _));
        Assert.False(items[0].TryGetProperty("listPrice", out _));
        Assert.False(items[1].TryGetProperty("quantity", out _));
        Assert.Equal(99.9m, items[1].GetProperty("salePrice").GetDecimal());
        Assert.Equal(150m, items[1].GetProperty("listPrice").GetDecimal());
        Assert.Equal(["barcode", "quantity", "salePrice", "listPrice"], items[2].EnumerateObject().Select(x => x.Name).ToArray());
    }

    // Rule 1/5: a line the marketplace accepted becomes the confirmed value; a field left out keeps the one before.
    [Fact]
    public void RecordSent_KeepsTheConfirmedValueOfAFieldLeftOut()
    {
        var offer = Offer();
        var sentAt = new DateTimeOffset(2026, 10, 30, 15, 0, 0, TimeSpan.FromHours(3));

        PriceInventorySendPolicy.RecordSent(offer, Line(quantity: 3, priceOmitted: true), sentAt);

        Assert.Equal((Barcode, 3m, 120m, 150m), (offer.LastSentCode, offer.LastSentQuantity, offer.LastSentSalePrice, offer.LastSentListPrice));
        Assert.Equal(TimeSpan.Zero, offer.LastSentAt!.Value.Offset);
    }

    [Fact]
    public void RecordSent_ForgetsTheValuesOfAnotherCode()
    {
        var offer = Offer();

        PriceInventorySendPolicy.RecordSent(offer, Line(quantity: 3, priceOmitted: true, barcode: "NEW-BARCODE"), DateTimeOffset.UtcNow);

        Assert.Equal(("NEW-BARCODE", 3m, (decimal?)null, (decimal?)null), (offer.LastSentCode, offer.LastSentQuantity, offer.LastSentSalePrice, offer.LastSentListPrice));
    }

    // FS-1 (scan of 2 Dec 2026): Trendyol confirmed 5 (projection 1); 6 goes out (projection 2) and waits for its answer;
    // the stock is back at 5 (projection 3), which equals the confirmed value, so the dispatch settles projection 3 without
    // a request. The late answer of the 6 must leave the 5 to be sent, not a mark saying projection 3 is on Trendyol.
    [Fact]
    public void Trendyol_AStaleStockAnswerAfterASettledEqualValue_LeavesTheCurrentStockToSend()
    {
        var offer = Offer(lastPriceHash: PriceHash);
        var inFlight = Line(quantity: 6, priceOmitted: true);
        Assert.False(PriceInventorySendPolicy.TrendyolFields(offer, Barcode, 5, 120m, 150m, PriceHash, 3).Any);
        offer.LastStockProjectionVersion = 3;

        PriceInventorySendPolicy.RecordSentSuperseded(offer, inFlight, PriceInventorySendPolicy.StockCurrent(inFlight, 3, 0m), true, DateTimeOffset.UtcNow);

        Assert.Equal(6m, offer.LastSentQuantity);
        Assert.True(PriceInventorySendPolicy.TrendyolFields(offer, Barcode, 5, 120m, 150m, PriceHash, 3).Quantity);
    }

    // The same race for the price: 110 in flight, the price back at 120 (the confirmed one) settled without a request.
    [Fact]
    public void Trendyol_AStalePriceAnswerAfterASettledEqualValue_LeavesTheCurrentPriceToSend()
    {
        var offer = Offer(lastProjection: 2);
        var inFlight = Line(sale: 110m, quantityOmitted: true);
        Assert.False(PriceInventorySendPolicy.TrendyolFields(offer, Barcode, 5, 120m, 150m, "PRICE-V3", 2).Any);
        offer.LastPriceHash = "PRICE-V3";

        PriceInventorySendPolicy.RecordSentSuperseded(offer, inFlight, true, false, DateTimeOffset.UtcNow);

        Assert.Equal(110m, offer.LastSentSalePrice);
        Assert.True(PriceInventorySendPolicy.TrendyolFields(offer, Barcode, 5, 120m, 150m, "PRICE-V3", 2).Price);
    }

    // A stale line that carried the value already confirmed changes nothing Trendyol holds: the marks stay.
    [Fact]
    public void Trendyol_AStaleAnswerOfTheConfirmedValue_KeepsTheMarks()
    {
        var offer = Offer(lastPriceHash: "PRICE-V3", lastProjection: 3);

        var moved = PriceInventorySendPolicy.RecordSentSuperseded(offer, Line(), false, false, DateTimeOffset.UtcNow);

        Assert.Equal(("PRICE-V3", (long?)3), (offer.LastPriceHash, offer.LastStockProjectionVersion));
        Assert.False(moved.Any);
        Assert.False(PriceInventorySendPolicy.NeedsCompensation(moved, otherSendInFlight: false));
    }

    // IND-001 / COD-003 (audit of 6 Dec 2026): RecordSentSuperseded says which marks it set back, and only those queue the
    // follow-up dispatch, never while another send of the offer still waits for its answer.
    [Fact]
    public void AStaleAnswerThatSetsAMarkBack_AsksForOneFollowUp_UnlessAnotherSendIsOnItsWay()
    {
        var stock = PriceInventorySendPolicy.RecordSentSuperseded(Offer(lastPriceHash: PriceHash, lastProjection: 3), Line(quantity: 6, priceOmitted: true), false, true, DateTimeOffset.UtcNow);
        Assert.Equal(new PriceInventorySendPolicy.SentFields(true, false), stock);
        var price = PriceInventorySendPolicy.RecordSentSuperseded(Offer(lastPriceHash: "PRICE-V3", lastProjection: 2), Line(sale: 110m, quantityOmitted: true), true, false, DateTimeOffset.UtcNow);
        Assert.Equal(new PriceInventorySendPolicy.SentFields(false, true), price);
        Assert.True(PriceInventorySendPolicy.NeedsCompensation(stock, otherSendInFlight: false));
        Assert.True(PriceInventorySendPolicy.NeedsCompensation(price, otherSendInFlight: false));
        Assert.False(PriceInventorySendPolicy.NeedsCompensation(stock, otherSendInFlight: true));
        // The follow-up is the system's own automatic send in the send log, and one per polled job and variant.
        var job = Guid.NewGuid();
        Assert.Equal(PriceStockSendTriggers.Automatic, PriceStockSendTriggers.FromSourceEvent(StockProjectionOutboxPolicy.SupersededSourceEvent(job)));
        var connection = Guid.NewGuid();
        var variant = Guid.NewGuid();
        Assert.Equal($"stock-superseded:{connection:N}:{variant:N}:j{job:N}", StockProjectionOutboxPolicy.SupersededDedupKey(connection, variant, job));
        Assert.NotEqual(StockProjectionOutboxPolicy.SupersededDedupKey(connection, variant, job), StockProjectionOutboxPolicy.SupersededDedupKey(connection, variant, Guid.NewGuid()));
        Assert.NotEqual(StockProjectionOutboxPolicy.DedupKey(connection, variant, 3), StockProjectionOutboxPolicy.SupersededDedupKey(connection, variant, job));
    }

    // Decision B (review of 7 Dec 2026): after the writes were switched on again the baseline cleared what was confirmed. A
    // stale answer arriving then sets no mark back and asks for no follow-up: the value changed while the writes were off
    // must not go by itself.
    [Fact]
    public void AStaleAnswerAfterTheBaseline_SetsNothingBack()
    {
        var offer = Offer(lastPriceHash: PriceHash, lastProjection: 3);
        PriceInventorySendPolicy.ClearSent(offer);
        var moved = PriceInventorySendPolicy.RecordSentSuperseded(offer, Line(quantity: 6), false, false, DateTimeOffset.UtcNow);
        Assert.False(moved.Any);
        Assert.Equal((PriceHash, (long?)3, 6m), (offer.LastPriceHash, offer.LastStockProjectionVersion, offer.LastSentQuantity));
    }

    // IND-001 (reviews of 7 Dec 2026): what decides a follow-up's send among the jobs of its values.
    [Fact]
    public void AFollowUpSend_IsAbsorbedOnlyByASendThatWentAfterTheStaleAnswerOrHasNotGone_AndWithheldAfterARefusal()
    {
        var answer = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var now = answer.AddMinutes(2);
        PriceInventoryOutboxPolicy.FollowUpSendDecision Decide(params PriceInventoryOutboxPolicy.FollowUpHolder[] holders) => PriceInventoryOutboxPolicy.DecideFollowUp(holders, answer, now);
        static PriceInventoryOutboxPolicy.FollowUpHolder H(JobStatus status, string? code, DateTimeOffset? completed, DateTimeOffset? submitted, bool carries) => new(status, code, completed, submitted, carries);
        Assert.Equal(PriceInventoryOutboxPolicy.FollowUpSendDecision.Send, Decide());
        // Submitted before the stale answer: its completion written later (a race) does not make it a later send.
        Assert.Equal(PriceInventoryOutboxPolicy.FollowUpSendDecision.Send, Decide(H(JobStatus.Succeeded, null, answer.AddMinutes(1), answer.AddSeconds(-5), true)));
        Assert.Equal(PriceInventoryOutboxPolicy.FollowUpSendDecision.Absorbed, Decide(H(JobStatus.Succeeded, null, answer.AddMinutes(1), answer.AddSeconds(5), true)));
        // In flight after the answer, or queued and not gone yet: absorbed, unless it leaves out a field the follow-up carries.
        Assert.Equal(PriceInventoryOutboxPolicy.FollowUpSendDecision.Absorbed, Decide(H(JobStatus.RetryScheduled, "PRICE_INVENTORY_BATCH_PENDING", null, answer.AddSeconds(5), true)));
        Assert.Equal(PriceInventoryOutboxPolicy.FollowUpSendDecision.Absorbed, Decide(H(JobStatus.Pending, null, null, null, true)));
        Assert.Equal(PriceInventoryOutboxPolicy.FollowUpSendDecision.Send, Decide(H(JobStatus.Pending, null, null, null, false)));
        // A success that sent no request (settled without one) proves nothing.
        Assert.Equal(PriceInventoryOutboxPolicy.FollowUpSendDecision.Send, Decide(H(JobStatus.Succeeded, null, answer, null, true)));
        // The marketplace refused these very values: withheld, as the automatic send withholds them; a stop before the request
        // (a switch that was off) or a cancellation does not withhold.
        Assert.Equal(PriceInventoryOutboxPolicy.FollowUpSendDecision.Withheld, Decide(H(JobStatus.Blocked, "PRICE_INVENTORY_REJECTED", answer.AddDays(-2), answer.AddDays(-2), true)));
        Assert.Equal(PriceInventoryOutboxPolicy.FollowUpSendDecision.Withheld, Decide(H(JobStatus.Dead, "PRICE_INVENTORY_OUTCOME_UNKNOWN", answer.AddMinutes(-10), answer.AddMinutes(-30), true)));
        Assert.Equal(PriceInventoryOutboxPolicy.FollowUpSendDecision.Send, Decide(H(JobStatus.Blocked, "EXTERNAL_WRITE_POLICY_DISABLED", answer.AddMinutes(-1), null, true)));
        Assert.Equal(PriceInventoryOutboxPolicy.FollowUpSendDecision.Send, Decide(H(JobStatus.Cancelled, null, answer.AddMinutes(-1), null, true)));
        // Review round 3: a refused or failed job that left out a field the follow-up carries (price-only beside a stock
        // follow-up) holds nothing back.
        Assert.Equal(PriceInventoryOutboxPolicy.FollowUpSendDecision.Send, Decide(H(JobStatus.Blocked, "PRICE_INVENTORY_REJECTED", answer.AddMinutes(-1), answer.AddMinutes(-2), false)));
        Assert.Equal(PriceInventoryOutboxPolicy.FollowUpSendDecision.Send, Decide(H(JobStatus.Dead, "PRICE_INVENTORY_OUTCOME_UNKNOWN", answer.AddMinutes(-10), answer.AddMinutes(-30), false)));
        // Another follow-up of the same values withholds only when the marketplace refused them.
        Assert.Equal(PriceInventoryOutboxPolicy.FollowUpSendDecision.Send, Decide(new PriceInventoryOutboxPolicy.FollowUpHolder(JobStatus.Dead, "PRICE_INVENTORY_OUTCOME_UNKNOWN", answer.AddMinutes(-10), answer.AddMinutes(-30), true, IsFollowUp: true)));
        Assert.Equal(PriceInventoryOutboxPolicy.FollowUpSendDecision.Withheld, Decide(new PriceInventoryOutboxPolicy.FollowUpHolder(JobStatus.Blocked, "PRICE_INVENTORY_REJECTED", answer.AddMinutes(-10), answer.AddMinutes(-30), true, IsFollowUp: true)));
        var job = Guid.NewGuid();
        Assert.Equal($"price-inventory:x:superseded:{job:N}", PriceInventoryOutboxPolicy.SupersededSendDedupKey("price-inventory:x", job));
    }

    // YAZMA-B (review of 7 Dec 2026): which job of the same values speaks for a new send's fields. A line Trendyol refused for
    // its price alone wrote no stock either, so it does not carry the stock of the same values' line sent without that price;
    // it still carries a line that sends the refused price again, and every other refusal stays as it was.
    [Fact]
    public void CarriesEveryField_ALinePriceRefusedCarriesNoStockOfALineWithoutThePrice()
    {
        var full = Line(quantity: 4);
        var stockOnly = full with { PriceOmitted = true, PriceHeld = true };
        var priceOnly = full with { QuantityOmitted = true };
        HashSet<Guid> none = [];
        HashSet<Guid> refused = [full.OfferId];
        bool Carries(PriceInventoryPushLine held, IReadOnlyCollection<Guid> priceRefused, PriceInventoryPushLine line) =>
            PriceInventoryOutboxPolicy.CarriesEveryField([held], priceRefused, [line]);

        // The case: price and stock refused for the price; the stock goes alone with the same values.
        Assert.False(Carries(full, refused, stockOnly));
        // Unchanged: refused otherwise (not a price refusal), the stock-only line is carried and held back as before.
        Assert.True(Carries(full, none, stockOnly));
        // Unchanged: the same refused price sent again (with or without the stock) is carried, so it is not sent again by itself.
        Assert.True(Carries(full, refused, full));
        Assert.True(Carries(full, refused, priceOnly));
        // Unchanged: a price-only job never carried the stock; a stock-only job carried it whatever its refusal said.
        Assert.False(Carries(priceOnly, none, stockOnly));
        Assert.True(Carries(stockOnly, refused, stockOnly));
        // Another offer's price refusal says nothing of this line.
        Assert.True(Carries(full, [Guid.NewGuid()], stockOnly));
        // A batch: one line refused for its price is enough for the stock-only batch of the same values to go.
        var other = Line(quantity: 7, barcode: "8680000000002");
        Assert.False(PriceInventoryOutboxPolicy.CarriesEveryField([full, other], refused, [stockOnly, other]));
        Assert.True(PriceInventoryOutboxPolicy.CarriesEveryField([full, other], none, [stockOnly with { PriceOmitted = false, PriceHeld = false }, other]));
    }

    // Second review of 7 Dec 2026: a job that succeeded under the values' key stands for them until another job sent the same
    // offer and code a field the new line carries after it went (any result but a refusal).
    [Fact]
    public void SucceededSendStillStands_UntilAnotherSendOfTheOfferAndCodeWentAfterIt()
    {
        var went = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var line = Line(quantity: 4);
        PriceInventoryOutboxPolicy.OtherSendRow Row(string result = PriceStockSendResults.Applied, int minutes = 5, bool quantity = true, bool price = true, string barcode = Barcode, Guid? offer = null) =>
            new(offer ?? line.OfferId, barcode, went.AddMinutes(minutes), quantity, price, result);
        bool Stands(PriceInventoryPushLine sent, params PriceInventoryOutboxPolicy.OtherSendRow[] rows) => PriceInventoryOutboxPolicy.SucceededSendStillStands(went, rows, [sent]);

        Assert.True(Stands(line));
        // The send of 5 after it (a safety stock round trip): no longer stands, whatever came of that send but a refusal.
        Assert.False(Stands(line, Row()));
        Assert.False(Stands(line, Row(PriceStockSendResults.Unknown)));
        Assert.False(Stands(line, Row(PriceStockSendResults.Submitted)));
        Assert.False(Stands(line, Row(PriceStockSendResults.Superseded)));
        Assert.False(Stands(line, Row(PriceStockSendResults.Failed)));
        Assert.True(Stands(line, Row(PriceStockSendResults.Rejected)));
        // Before it went, to another code (a barcode round trip) or another offer: it still stands.
        Assert.True(Stands(line, Row(minutes: -5)));
        Assert.True(Stands(line, Row(barcode: "8680000000009")));
        Assert.True(Stands(line, Row(offer: Guid.NewGuid())));
        // Only a field the new line carries counts: a price-only send after it says nothing of a stock-only line.
        Assert.True(Stands(line with { PriceOmitted = true }, Row(quantity: false)));
        Assert.False(Stands(line with { PriceOmitted = true }, Row(price: false)));
        Assert.False(Stands(line with { QuantityOmitted = true }, Row(quantity: false)));
    }

    // 28 Dec 2026: a job that succeeded with the stock alone, its first-ever price held, does not stand for the same values with the price;
    // once a send carried that price, taken or refused, it does (no loop on a price the marketplace refuses).
    [Fact]
    public void LeftAPriceUnsent_UntilASendCarriedThatPrice()
    {
        var line = Line(quantity: 4);
        var held = line with { PriceOmitted = true, PriceHeld = true };
        bool Left(PriceInventoryPushLine job, PriceInventoryPushLine now, params PriceInventoryOutboxPolicy.SentPriceRow[] sent) => PriceInventoryOutboxPolicy.LeftAPriceUnsent([job], sent, [now]);

        Assert.True(Left(held, line));
        Assert.False(Left(line, line));
        Assert.False(Left(held, held));
        Assert.False(Left(held, line, new PriceInventoryOutboxPolicy.SentPriceRow(line.OfferId, Barcode, line.SalePrice, line.ListPrice)));
        Assert.False(Left(held, line, new PriceInventoryOutboxPolicy.SentPriceRow(line.OfferId, Barcode, line.SalePrice, null)));
        // Another price, code or offer says nothing of this one.
        Assert.True(Left(held, line, new PriceInventoryOutboxPolicy.SentPriceRow(line.OfferId, Barcode, line.SalePrice + 1, line.ListPrice)));
        Assert.True(Left(held, line, new PriceInventoryOutboxPolicy.SentPriceRow(line.OfferId, "8680000000009", line.SalePrice, line.ListPrice)));
        Assert.True(Left(held, line, new PriceInventoryOutboxPolicy.SentPriceRow(Guid.NewGuid(), Barcode, line.SalePrice, line.ListPrice)));
    }

    // 8 Dec 2026: a succeeded send cut off part-way (PRICE_INVENTORY_LINES_NOT_SENT) does not stand for the part it never sent:
    // a line not sent at all, or a line whose stock was not sent after its price was written. It still stands for the rest.
    [Fact]
    public void SucceededSendStillStands_NotForThePartItsOwnCutOffSendNeverSent()
    {
        var went = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
        var line = Line(quantity: 4);
        PriceInventoryOutboxPolicy.OwnUnsentRow NotSent(string barcode = Barcode, Guid? offer = null) => new(offer ?? line.OfferId, barcode, QuantityUnsent: true, PriceUnsent: true);
        PriceInventoryOutboxPolicy.OwnUnsentRow PriceOnly() => new(line.OfferId, Barcode, QuantityUnsent: true, PriceUnsent: false);
        bool Stands(PriceInventoryPushLine sent, params PriceInventoryOutboxPolicy.OwnUnsentRow[] unsent) => PriceInventoryOutboxPolicy.SucceededSendStillStands(went, [], [sent], unsent);

        Assert.True(Stands(line));
        // The line was not sent at all: neither its stock nor its price stands.
        Assert.False(Stands(line, NotSent()));
        Assert.False(Stands(line with { PriceOmitted = true }, NotSent()));
        Assert.False(Stands(line with { QuantityOmitted = true }, NotSent()));
        // Its price was written, its stock was not: a line carrying the stock goes again, a price-only line still stands.
        Assert.False(Stands(line, PriceOnly()));
        Assert.False(Stands(line with { PriceOmitted = true }, PriceOnly()));
        Assert.True(Stands(line with { QuantityOmitted = true }, PriceOnly()));
        // Another code or another offer of the job says nothing of this line.
        Assert.True(Stands(line, NotSent(barcode: "8680000000009")));
        Assert.True(Stands(line, NotSent(offer: Guid.NewGuid())));
        // Without the job's own rows the rule is the one before (no other send after it: it stands).
        Assert.True(PriceInventoryOutboxPolicy.SucceededSendStillStands(went, [], [line]));

        // Review of 8 Dec 2026: the automatic send waits an hour from the job's end (a lasting failure costs one job an hour);
        // the owner's own send (no automatic time) goes at once.
        var ended = went.AddMinutes(1);
        bool Automatic(DateTimeOffset now) => PriceInventoryOutboxPolicy.SucceededSendStillStands(went, [], [line], [NotSent()], ended, now);
        Assert.True(Automatic(ended.AddMinutes(15)));
        Assert.True(Automatic(ended.AddMinutes(59)));
        Assert.False(Automatic(ended + PriceInventoryOutboxPolicy.AutomaticResendAfter));
        Assert.False(PriceInventoryOutboxPolicy.SucceededSendStillStands(went, [], [line], [NotSent()], ended, automaticNow: null));
        // The hour holds only the job's own unsent part: another job's send after it still ends the success at once.
        Assert.False(PriceInventoryOutboxPolicy.SucceededSendStillStands(went, [new(line.OfferId, Barcode, went.AddMinutes(5), true, true, PriceStockSendResults.Applied)], [line], [NotSent()], ended, ended.AddMinutes(10)));
    }

    // Review of YAZMA-B: a follow-up of the same values carrying every field keeps the price-refused job's key where it is while
    // it is queued, running or done, or after the marketplace refused those values; any other end, or a follow-up that left a
    // field out, does not.
    [Fact]
    public void FollowUpStandsForTheValues_WhileQueuedRunningDoneOrRefused()
    {
        static PriceInventoryOutboxPolicy.FollowUpHolder F(JobStatus status, string? code = null, bool carries = true) => new(status, code, null, null, carries, IsFollowUp: true);
        Assert.False(PriceInventoryOutboxPolicy.FollowUpStandsForTheValues([]));
        foreach (var status in new[] { JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled })
        {
            Assert.True(PriceInventoryOutboxPolicy.FollowUpStandsForTheValues([F(status)]));
            Assert.False(PriceInventoryOutboxPolicy.FollowUpStandsForTheValues([F(status, carries: false)]));
        }
        // Second review: a follow-up that succeeded does not stand (a safety stock round trip needs the values sent again).
        Assert.False(PriceInventoryOutboxPolicy.FollowUpStandsForTheValues([F(JobStatus.Succeeded)]));
        Assert.True(PriceInventoryOutboxPolicy.FollowUpStandsForTheValues([F(JobStatus.Blocked, "PRICE_INVENTORY_REJECTED")]));
        Assert.True(PriceInventoryOutboxPolicy.FollowUpStandsForTheValues([F(JobStatus.ManualReview, "PRICE_INVENTORY_PARTIAL_FAILURE")]));
        Assert.False(PriceInventoryOutboxPolicy.FollowUpStandsForTheValues([F(JobStatus.Blocked, "PRICE_INVENTORY_REJECTED", carries: false)]));
        Assert.False(PriceInventoryOutboxPolicy.FollowUpStandsForTheValues([F(JobStatus.Dead, "PRICE_INVENTORY_OUTCOME_UNKNOWN"), F(JobStatus.Cancelled), F(JobStatus.Blocked, "EXTERNAL_WRITES_DISABLED")]));
    }

    // Scan of 2 Dec 2026 (unverified item 4): the price mark must not depend on the machine's culture, or a server running
    // tr-TR (decimal comma) would see every Trendyol, Hepsiburada and Shopify mark as changed and send everything again.
    [Fact]
    public void StandardPriceHash_IsTheSameUnderAnyCulture()
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            var invariant = PriceInventoryComposer.StandardPriceHash(149.9m, 129.5m, 3);
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
            Assert.Equal(invariant, PriceInventoryComposer.StandardPriceHash(149.9m, 129.5m, 3));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = before; }
    }

    // Rule 1/5: a repeat refusal means "already held" only for the values last confirmed under the same code.
    [Fact]
    public void MatchesLastSent_ComparesOnlyTheFieldsSent()
    {
        var offer = Offer();

        Assert.True(PriceInventorySendPolicy.MatchesLastSent(offer, Line()));
        Assert.True(PriceInventorySendPolicy.MatchesLastSent(offer, Line(sale: 1m, priceOmitted: true)));
        Assert.False(PriceInventorySendPolicy.MatchesLastSent(offer, Line(quantity: 6)));
        Assert.False(PriceInventorySendPolicy.MatchesLastSent(offer, Line(barcode: "OTHER")));
        Assert.False(PriceInventorySendPolicy.MatchesLastSent(Offer(lastCode: null), Line()));
    }

    // Rule 1: the 15-minute repeat refusal is a wait for this request, not a refusal of the values.
    [Theory]
    [InlineData("""{"errors":[{"key":"x","message":"15 dakika boyunca aynı isteği tekrarlı olarak atamazsınız!"}]}""")]
    [InlineData("""{"errors":[{"message":"15 dakika boyunca aynı isteği tekrarlı olarak atamazsınız!"}]}""")]
    public void Trendyol_RepeatRefusalIsAWait(string body)
    {
        var error = TrendyolErrorMapper.RepeatRequest(HttpStatusCode.BadRequest, body, "req-1");

        Assert.NotNull(error);
        Assert.Equal(TrendyolStockRules.RepeatRequestWaitCode, error!.Code);
        Assert.Equal(AdapterErrorClass.RateLimit, error.Class);
        var job = JobExecutionResult.FromAdapterError(error);
        Assert.Equal(JobCompletionKind.Retry, job.Kind);
        Assert.True(job.RefundAttempt);
        Assert.Equal(TimeSpan.FromMinutes(15), job.RetryAfter);
    }

    [Fact]
    public void Trendyol_OtherRefusalsAndAuthAnswersAreNotRepeats()
    {
        Assert.Null(TrendyolErrorMapper.RepeatRequest(HttpStatusCode.BadRequest, """{"errors":[{"message":"Barkod bulunamadı"}]}""", null));
        Assert.Null(TrendyolErrorMapper.RepeatRequest(HttpStatusCode.Unauthorized, "15 dakika boyunca aynı isteği tekrarlı olarak atamazsınız!", null));
        Assert.Null(TrendyolErrorMapper.RepeatRequest(HttpStatusCode.InternalServerError, "15 dakika boyunca aynı isteği tekrarlı olarak atamazsınız!", null));
    }

    // Rule 1: a price-and-inventory batch has no batch-level status; its item statuses decide.
    [Fact]
    public void Trendyol_PriceBatchWithoutStatusIsCompleteWhenEveryItemIsFinal()
    {
        var status = TrendyolJsonMapper.Batch("""{"batchRequestId":"b-1","itemCount":2,"failedItemCount":1,"sourceType":"API","items":[{"requestItem":{"barcode":"A","quantity":1},"status":"SUCCESS","failureReasons":[]},{"requestItem":{"barcode":"B","quantity":2},"status":"FAILED","failureReasons":["Ürün bulunamadı"]}]}""", "b-1");

        Assert.Equal("COMPLETED", status.Status);
        Assert.True(status.Lines.Single(x => x.ExternalKey == "A").Succeeded);
        Assert.False(status.Lines.Single(x => x.ExternalKey == "B").Succeeded);
    }

    [Theory]
    [InlineData("""{"batchRequestId":"b-1","itemCount":2,"items":[]}""")]
    [InlineData("""{"batchRequestId":"b-1","itemCount":2,"items":[{"requestItem":{"barcode":"A"},"status":"SUCCESS","failureReasons":[]}]}""")]
    [InlineData("""{"batchRequestId":"b-1","items":[{"requestItem":{"barcode":"A"},"status":"IN_PROGRESS","failureReasons":[]}]}""")]
    public void Trendyol_PriceBatchWithoutStatusIsRunningUntilEveryItemIsFinal(string json) =>
        Assert.Equal("IN_PROGRESS", TrendyolJsonMapper.Batch(json, "b-1").Status);

    [Fact]
    public void Trendyol_ABatchStatusTheAnswerGivesIsKept() =>
        Assert.Equal("REJECTED", TrendyolJsonMapper.Batch("""{"batchRequestId":"b-1","status":"REJECTED","items":[]}""", "b-1").Status);

    // Rule 2: n11depom SKUs (sender N11) take the price only.
    [Theory]
    [InlineData("N11", true)]
    [InlineData("n11", true)]
    [InlineData("SELLER", false)]
    [InlineData(null, null)]
    [InlineData("ALL", null)]
    public void N11_SenderTellsTheDepot(string? sender, bool? depot)
    {
        var senderJson = sender is null ? "" : $",\"sender\":\"{sender}\"";
        using var json = JsonDocument.Parse($$"""{"n11ProductId":1,"stockCode":"SC-1","productMainId":"M-1","title":"T","status":"Active","salePrice":10,"listPrice":12,"quantity":3{{senderJson}}}""");

        var product = N11ProductMapper.Product(json.RootElement)!;

        Assert.Equal(depot, product.Variants.Single().FulfilledByMarketplace);
    }

    [Fact]
    public void N11_ADepotSkuGoesWithoutQuantity()
    {
        var json = N11PriceInventoryRules.Payload([Line(quantityOmitted: true, barcode: "SC-1"), Line(quantity: 3, barcode: "SC-2")]);

        using var document = JsonDocument.Parse(json);
        var skus = document.RootElement.GetProperty("payload").GetProperty("skus");
        Assert.False(skus[0].TryGetProperty("quantity", out _));
        Assert.Equal(120.00m, skus[0].GetProperty("salePrice").GetDecimal());
        Assert.Equal(150.00m, skus[0].GetProperty("listPrice").GetDecimal());
        Assert.Equal(3, skus[1].GetProperty("quantity").GetInt32());
    }

    // Rule 3: a listing Hepsiburada fulfils (isFulfilledByHB) goes with its price and no stock.
    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void Hepsiburada_ListingTellsWhoFulfils(string value, bool expected)
    {
        using var json = JsonDocument.Parse($$"""{"hepsiburadaSku":"HBCV0001","merchantSku":"SKU-1","price":120,"availableStock":4,"isFulfilledByHB":{{value}}}""");

        Assert.Equal(expected, HepsiburadaJsonMapper.CatalogProduct(json.RootElement).Variants.Single().FulfilledByMarketplace);
    }

    [Fact]
    public void Hepsiburada_AListingWithoutTheFieldIsUnknown()
    {
        using var json = JsonDocument.Parse("""{"hepsiburadaSku":"HBCV0001","merchantSku":"SKU-1","price":120,"availableStock":4}""");

        Assert.Null(HepsiburadaJsonMapper.CatalogProduct(json.RootElement).Variants.Single().FulfilledByMarketplace);
    }

    [Fact]
    public void Hepsiburada_AFulfilledListingGoesWithoutAvailableStock()
    {
        var lines = new[]
        {
            Line(quantityOmitted: true) with { HepsiburadaSku = "HBCV0001", MerchantSku = "SKU-1" },
            Line(quantity: 4) with { HepsiburadaSku = "HBCV0002", MerchantSku = "SKU-2" }
        };

        var json = PriceInventoryComposer.HepsiburadaPayload("m-1", lines);

        Assert.True(HepsiburadaHttpClient.ValidPriceInventoryPayload(json, "m-1"));
        var listings = XDocument.Parse(HepsiburadaHttpClient.BuildInventoryUploadXml(json)).Root!.Elements("listing").ToList();
        Assert.Null(listings[0].Element("AvailableStock"));
        Assert.Equal("120,00", listings[0].Element("Price")!.Value);
        Assert.Equal("4", listings[1].Element("AvailableStock")!.Value);
    }

    [Fact]
    public void Hepsiburada_ANegativeStockIsStillRefused() =>
        Assert.False(HepsiburadaHttpClient.ValidPriceInventoryPayload("""{"merchantId":"m-1","items":[{"hepsiburadaSku":"HBCV0001","merchantSku":"SKU-1","price":10,"availableStock":-1}]}""", "m-1"));

    // Rule 4: Pazarama may answer up to four hours late; its batch is waited for eight.
    [Theory]
    [InlineData("PAZARAMA", 8)]
    [InlineData("pazarama", 8)]
    [InlineData("TRENDYOL", 4)]
    [InlineData("PTTAVM", 4)]
    [InlineData(null, 4)]
    public void PollDeadlinePerMarketplace(string? platformCode, int hours) =>
        Assert.Equal(TimeSpan.FromHours(hours), PriceInventorySendPolicy.PollDeadline(platformCode));

    // Rule 5: PTT AVM's five-minute repeat refusal of a price/stock request is a six-minute wait, not a refusal.
    [Fact]
    public void PttAvm_ARepeatedStockPriceRequestWaits()
    {
        var answer = XElement.Parse("""<UpdateProductsStockPriceResult xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService" xmlns:i="http://www.w3.org/2001/XMLSchema-instance"><a:Message>Aynı isteği ancak 5 dakika sonra tekrardan gönderebilirsiniz.</a:Message><a:Success>false</a:Success><a:TrackingId i:nil="true"/></UpdateProductsStockPriceResult>""");

        var result = PttAvmHttpClient.StockPriceAnswer(answer, DateTimeOffset.UtcNow, null);

        Assert.False(result.IsSuccess);
        Assert.Equal(PttAvmProductPayloadRules.RepeatRequestWaitCode, result.Error!.Code);
        var job = JobExecutionResult.FromAdapterError(result.Error);
        Assert.Equal(JobCompletionKind.Retry, job.Kind);
        Assert.Equal(TimeSpan.FromMinutes(6), job.RetryAfter);
    }

    [Fact]
    public void PttAvm_AnotherRefusalStaysFinal()
    {
        var answer = XElement.Parse("""<UpdateProductsStockPriceResult xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService"><a:Message>Barkod bulunamadı</a:Message><a:Success>false</a:Success></UpdateProductsStockPriceResult>""");

        var result = PttAvmHttpClient.StockPriceAnswer(answer, DateTimeOffset.UtcNow, null);

        Assert.Equal("PTTAVM_PRICE_STOCK_REJECTED", result.Error!.Code);
        Assert.Equal(JobCompletionKind.Blocked, JobExecutionResult.FromAdapterError(result.Error).Kind);
    }

    [Fact]
    public void PttAvm_ATrackingIdIsTheOperation()
    {
        var answer = XElement.Parse("""<UpdateProductsStockPriceResult xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService"><a:Success>true</a:Success><a:TrackingId>trk-1</a:TrackingId></UpdateProductsStockPriceResult>""");

        var result = PttAvmHttpClient.StockPriceAnswer(answer, DateTimeOffset.UtcNow, null);

        Assert.Equal("t:trk-1", result.Value!.ExternalOperationId);
    }
}
