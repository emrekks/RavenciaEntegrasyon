using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// How often PTT AVM answers a price/stock send with "no change detected", and how often to a value that had changed: a measurement that
// decides nothing, one log line per job. The line is recorded as applied like any other accepted one. Of the lines answered so:
//   NeverConfirmed  a value the line carried (price or stock) has no confirmed one of the same code to compare with (LastSent* null, or
//                   kept for another code). Such a line is counted here alone, never as changed.
//   PriceChanged    the price sent differs from the last confirmed one (LastSentSalePrice; PTT AVM has one price).
//   StockChanged    the stock sent differs from the last confirmed one (LastSentQuantity). A line can be in both.
// A value the line did not carry (PriceOmitted, QuantityOmitted) is not looked at.
internal sealed record PttAvmNoChangeMeasure(int Lines, int PriceChanged, int StockChanged, int NeverConfirmed)
{
    // Read before the answer is recorded: afterwards LastSent* are the values just sent. answers: by product code. Null: no line was answered so.
    public static PttAvmNoChangeMeasure? Of(IReadOnlyList<PriceInventoryPushLine> lines, IReadOnlyDictionary<Guid, ChannelOffer> offers, IReadOnlyDictionary<string, RemoteOperationLine> answers)
    {
        var (count, price, stock, never) = (0, 0, 0, 0);
        foreach (var line in lines)
        {
            if (answers.GetValueOrDefault(line.ExternalVariantId ?? line.Barcode) is not { Succeeded: true } answer || !PttAvmPriceInventoryRules.SaysNoChange(answer.Status)) continue;
            count++;
            var offer = offers[line.OfferId];
            var sameCode = string.Equals(offer.LastSentCode, line.Barcode, StringComparison.Ordinal);
            var (confirmedPrice, confirmedStock) = sameCode ? (offer.LastSentSalePrice, offer.LastSentQuantity) : (null, null);
            if (!line.PriceOmitted && confirmedPrice is null || !line.QuantityOmitted && confirmedStock is null)
            {
                never++;
                continue;
            }
            if (!line.PriceOmitted && confirmedPrice != line.SalePrice) price++;
            if (!line.QuantityOmitted && confirmedStock != line.Quantity) stock++;
        }
        return count == 0 ? null : new(count, price, stock, never);
    }

    // A measurement never fails the send it measures: a line whose offer is not among those read is left out of the count and told in
    // one warning, and nothing here throws.
    public static PttAvmNoChangeMeasure? TryOf(IReadOnlyList<PriceInventoryPushLine> lines, IReadOnlyDictionary<Guid, ChannelOffer> offers, IReadOnlyDictionary<string, RemoteOperationLine> answers, ILogger? logger)
    {
        var known = lines.Where(line => offers.ContainsKey(line.OfferId)).ToList();
        if (known.Count < lines.Count) logger?.LogWarning("PTTAVM_NO_CHANGE_MEASURE could not be taken for {Lines} lines: their offers were not read", lines.Count - known.Count);
        return Of(known, offers, answers);
    }

    // Numbers and ids only: no barcode, code or name.
    public void Log(ILogger? logger, Guid connectionId, Guid jobId) =>
        logger?.LogInformation("PTTAVM_NO_CHANGE_MEASURE ConnectionId: {ConnectionId}, JobId: {JobId}, Lines: {Lines}, PriceChanged: {PriceChanged}, StockChanged: {StockChanged}, NeverConfirmed: {NeverConfirmed}",
            connectionId, jobId, Lines, PriceChanged, StockChanged, NeverConfirmed);
}
