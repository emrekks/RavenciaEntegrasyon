using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// C-01, 74-3 (26 Dec 2026): PTT AVM can answer "no change detected" to a price it does not show (live 14-25 Dec: a model sent at 825 every
// night, read and shown at 799). Such a line is still taken as accepted, so nothing is sent again because of it (LastSent*, the marks and the
// offer model move as before), but its send log row says what is known: APPLIED with PriceStockSendResults.UnprovenNoChange and a message that
// names the value sent, the one it differs from and PTT AVM's own words. The value sent is compared with the newest thing known of the code:
//   1. what PTT AVM was last read to hold (OfferWriteState.Observed*, as of when that read began: a send it took while the read was still
//      running is the newer one, StockResendKnownValues), or a send it took after that read without this answer;
//   2. with neither, the last confirmed value (LastSent*); an earlier answer of this kind to the same value has not proven it.
// A row a newer value replaced (SUPERSEDED) proves what it carried unless PTT AVM found no change in it (SupersededCode). One from before the
// answer was kept says that PTT AVM may hold its value: what it holds is not known then, so no note and no older value in its place.
// Nothing known, or an equal value: no note. A stock PTT AVM's own order, cancellation or return moved since is not a difference: PTT AVM
// had counted it down (or up) itself.
// The same note, with its own opening, for two answers that are not "no change" (27 Dec 2026):
//   - a price PTT AVM had taken before and showed otherwise when it was read since: taking it once more proves nothing either (live: "updated"
//     every night to 825, read at 799 every night). A first send of a price is not one: there the older read only shows what it replaces.
//   - an answer that speaks of a lock, the one documented reason a product is not updated (PttAvmPriceInventoryRules.SaysLocked).
internal static class PttAvmUnprovenAnswers
{
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    private static readonly string[] Accepted = [PriceStockSendResults.Applied, PriceStockSendResults.Superseded];

    // Unanswered: a replaced row whose answer nobody kept; its value is neither proven nor ruled out.
    private sealed record Known(decimal Value, DateTimeOffset At, bool Read, bool Unanswered = false);

    // What a replaced line's row keeps of PTT AVM's answer; null: it gave none for the line.
    public static string? SupersededCode(RemoteOperationLine? answer) => answer is not { Succeeded: true } ? null
        : PttAvmPriceInventoryRules.SaysNoChange(answer.Status) ? PriceStockSendResults.SupersededNoChange : PriceStockSendResults.SupersededTaken;

    // The notes by offer. Read before the answer is recorded: afterwards LastSent* are the values just sent.
    public static async Task<IReadOnlyDictionary<Guid, string>> NotesAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid jobId, IReadOnlyList<PriceInventoryPushLine> lines,
        IReadOnlyDictionary<Guid, ChannelOffer> offers, IReadOnlyDictionary<string, RemoteOperationLine> answers, CancellationToken cancellationToken)
    {
        var notes = new Dictionary<Guid, string>();
        var accepted = lines.Where(line => offers.ContainsKey(line.OfferId) && Answer(line) is { Succeeded: true }).ToList();
        var unchanged = accepted.Where(line => PttAvmPriceInventoryRules.SaysNoChange(Answer(line)!.Status)).ToList();
        var repeated = await ShownOtherwiseAsync(db, tenantId, connectionId, [.. accepted.Except(unchanged).Where(line => PriceTakenBefore(line, offers[line.OfferId]))], cancellationToken);
        foreach (var line in accepted.Except(unchanged).Where(line => PttAvmPriceInventoryRules.SaysLocked(Answer(line)!.Status)))
            notes[line.OfferId] = $"PttAVM ürünün kilitli olduğunu bildirdi, gönderilen değer doğrulanmadı. PttAVM yanıtı: {Answer(line)!.Status}";
        if (unchanged.Count + repeated.Count == 0) return notes;
        var ids = unchanged.Concat(repeated).Select(line => line.OfferId).Distinct().ToArray();
        // The read's own start where its run is still kept, else when it was stored.
        var reads = await db.OfferWriteStates.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.OfferId) && x.ObservedAt != null)
            .Select(x => new
            {
                x.OfferId,
                At = (from run in db.FullStockReconcileRuns
                      join read in db.MarketplaceComparisonRuns on new { run.TenantId, Id = run.ReadComparisonRunId } equals new { read.TenantId, Id = (Guid?)read.Id }
                      where run.TenantId == tenantId && run.Id == x.ObservedRunId
                      select (DateTimeOffset?)(read.StartedAt ?? read.CreatedAt)).FirstOrDefault() ?? x.ObservedAt!.Value,
                x.ObservedSale,
                x.ObservedStock
            }).ToDictionaryAsync(x => x.OfferId, cancellationToken);
        var rows = db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobId != jobId && Accepted.Contains(x.Result));
        var proofs = rows.Where(x => x.ErrorCode != PriceStockSendResults.UnprovenNoChange && x.ErrorCode != PriceStockSendResults.SupersededNoChange);
        var sends = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.Id)).Select(offer => new
        {
            offer.Id,
            Price = proofs.Where(x => x.OfferId == offer.Id && x.NewSalePrice != null).OrderByDescending(x => x.CreatedAt)
                .Select(x => new { x.Barcode, Value = x.NewSalePrice!.Value, x.CreatedAt, x.Result, x.ErrorCode }).FirstOrDefault(),
            Stock = proofs.Where(x => x.OfferId == offer.Id && x.NewQuantity != null).OrderByDescending(x => x.CreatedAt)
                .Select(x => new { x.Barcode, Value = x.NewQuantity!.Value, x.CreatedAt, x.Result, x.ErrorCode }).FirstOrDefault(),
            Unproven = rows.Where(x => x.OfferId == offer.Id && x.ErrorCode == PriceStockSendResults.UnprovenNoChange)
                .OrderByDescending(x => x.CreatedAt).Select(x => new { x.Barcode, x.NewSalePrice, x.NewQuantity }).FirstOrDefault()
        }).ToDictionaryAsync(x => x.Id, cancellationToken);

        var stockDiffers = new List<(PriceInventoryPushLine Line, Known? From)>();
        var parts = new Dictionary<Guid, List<string>>();
        foreach (var line in unchanged.Concat(repeated))
        {
            var again = repeated.Contains(line);
            var offer = offers[line.OfferId];
            var read = reads.GetValueOrDefault(line.OfferId);
            var send = sends.GetValueOrDefault(line.OfferId);
            var confirmedHere = string.Equals(offer.LastSentCode, line.Barcode, StringComparison.Ordinal);
            var unproven = send?.Unproven is { } earlier && string.Equals(earlier.Barcode, line.Barcode, StringComparison.Ordinal) ? earlier : null;
            if (!line.PriceOmitted)
            {
                var known = Newest(read?.ObservedSale is { } sale ? new(sale, read.At, true) : null,
                    send?.Price is { } price && string.Equals(price.Barcode, line.Barcode, StringComparison.Ordinal) ? new(price.Value, price.CreatedAt, false, Unanswered(price.Result, price.ErrorCode)) : null);
                var differs = known is { Unanswered: true } ? false
                    : known is not null ? !NightlyVerifyPolicy.Equal(MarketplaceComparisonFields.SalePrice, known.Value, line.SalePrice)
                    : unproven?.NewSalePrice == line.SalePrice || confirmedHere && offer.LastSentSalePrice is { } last && !NightlyVerifyPolicy.Equal(MarketplaceComparisonFields.SalePrice, last, line.SalePrice);
                if (differs && (!again || known is { Read: true })) Add(line, Words("Fiyat", line.SalePrice.ToString("N2", Turkish) + " TL", known is null ? null : known.Value.ToString("N2", Turkish) + " TL", known?.Read == true));
            }
            if (!line.QuantityOmitted && !again)
            {
                var known = Newest(read?.ObservedStock is { } stock ? new(stock, read.At, true) : null,
                    send?.Stock is { } quantity && string.Equals(quantity.Barcode, line.Barcode, StringComparison.Ordinal) ? new(quantity.Value, quantity.CreatedAt, false, Unanswered(quantity.Result, quantity.ErrorCode)) : null);
                if (known is { Unanswered: true }) continue;
                known ??= unproven is null && confirmedHere && offer.LastSentQuantity is { } last ? new(last, offer.LastSentAt ?? DateTimeOffset.MinValue, false) : null;
                if (known is not null ? !NightlyVerifyPolicy.Equal(MarketplaceComparisonFields.Stock, known.Value, line.Quantity) : unproven?.NewQuantity == line.Quantity) stockDiffers.Add((line, known));
            }
        }
        foreach (var group in stockDiffers.GroupBy(x => x.From?.At))
        {
            var moved = group.Key is not { } at || at == DateTimeOffset.MinValue ? []
                : await FullStockReconcileHourly.ActivityAsync(db, tenantId, connectionId, [.. group.Select(x => x.Line.VariantId).Distinct()], at - MarketplaceComparisonPolicy.OrderActivityMargin, cancellationToken);
            foreach (var (line, from) in group.Where(x => !moved.Contains(x.Line.VariantId)))
                Add(line, Words("Stok", line.Quantity.ToString("0.##", Turkish), from?.Value.ToString("0.##", Turkish), from?.Read == true));
        }
        foreach (var line in unchanged.Concat(repeated).Where(line => parts.ContainsKey(line.OfferId)))
        {
            var reason = repeated.Contains(line) ? "PttAVM bu fiyatı daha önce de kabul etti ama göstermedi" : "PttAVM değişiklik bulmadığını bildirdi";
            notes[line.OfferId] = $"{reason}, gönderilen değer doğrulanmadı. {string.Join(" ", parts[line.OfferId])} PttAVM yanıtı: {Answer(line)!.Status}";
        }
        return notes;

        RemoteOperationLine? Answer(PriceInventoryPushLine line) => answers.GetValueOrDefault(line.ExternalVariantId ?? line.Barcode);
        void Add(PriceInventoryPushLine line, string words)
        {
            if (!parts.TryGetValue(line.OfferId, out var list)) parts[line.OfferId] = list = [];
            list.Add(words);
        }
    }

    // The line carries the price PTT AVM last took for the same code.
    private static bool PriceTakenBefore(PriceInventoryPushLine line, ChannelOffer offer) =>
        !line.PriceOmitted && string.Equals(offer.LastSentCode, line.Barcode, StringComparison.Ordinal) && offer.LastSentSalePrice is { } last
        && NightlyVerifyPolicy.Equal(MarketplaceComparisonFields.SalePrice, last, line.SalePrice);

    // Of those, the few whose last read price is another one: a night sends every offer again, so only these are looked at further.
    private static async Task<HashSet<PriceInventoryPushLine>> ShownOtherwiseAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyList<PriceInventoryPushLine> lines, CancellationToken cancellationToken)
    {
        if (lines.Count == 0) return [];
        var ids = lines.Select(line => line.OfferId).Distinct().ToArray();
        var shown = await db.OfferWriteStates.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.OfferId) && x.ObservedAt != null && x.ObservedSale != null)
            .Select(x => new { x.OfferId, Sale = x.ObservedSale!.Value }).ToDictionaryAsync(x => x.OfferId, x => x.Sale, cancellationToken);
        return [.. lines.Where(line => shown.TryGetValue(line.OfferId, out var sale) && !NightlyVerifyPolicy.Equal(MarketplaceComparisonFields.SalePrice, sale, line.SalePrice))];
    }

    private static bool Unanswered(string result, string? code) => result == PriceStockSendResults.Superseded && code != PriceStockSendResults.SupersededTaken;

    private static Known? Newest(Known? read, Known? sent) => read is null ? sent : sent is null || sent.At <= read.At ? read : sent;

    private static string Words(string field, string sent, string? known, bool read) =>
        known is null ? $"{field}: gönderilen {sent}." : $"{field}: gönderilen {sent}, {(read ? "PttAVM'den son okunan" : "bir önceki")} {known}.";
}
