using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Application;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Adapters.Pazarama;

// One price and stock send to Pazarama: its stock request, then its price request, each split when Pazarama refuses it whole.
internal static class PazaramaPriceStockPush
{
    // Every request waits its turn, so a split send holds the store's other price and stock sends back: each step and the end are
    // logged with their times.
    public static async Task<AdapterResult<RemoteOperationRef>> PushLoggedAsync(
        PazaramaPriceInventoryRules.SplitBodies bodies,
        Func<string, string, CancellationToken, Task<AdapterResult<JsonDocument>>> send,
        TimeProvider clock,
        ILogger logger,
        AdapterContext context,
        CancellationToken cancellationToken)
    {
        var (started, splits, requests) = (clock.GetUtcNow(), 0, 0);
        var result = await PushAsync(bodies, (path, body, token) => { requests++; return send(path, body, token); }, clock.GetUtcNow, cancellationToken, context.IsolatesRefusedLines, (list, count, left) =>
        {
            splits++;
            logger.LogInformation("Pazarama toplu istek bölünüyor. ConnectionId: {ConnectionId}, Liste: {List}, Satır: {Count}, Kalan ek istek: {Left}", context.ConnectionId, list, count, left);
        });
        if (splits > 0)
            logger.LogInformation("Pazarama toplu istek bölmesi bitti. ConnectionId: {ConnectionId}, Bölme: {Splits}, Süre: {Seconds} sn", context.ConnectionId, splits, (int)(clock.GetUtcNow() - started).TotalSeconds);
        if (context.IsolatesRefusedLines)
        {
            var (lines, left, refused) = Tally(bodies, result.IsSuccess ? result.Value!.ExternalOperationId : null);
            logger.LogInformation(GatheredSendLog + " Satır: {Lines}, İstek: {Requests}, Bölme: {Splits}, Kendi gönderimine kalan: {Left}, Reddedilen: {Refused}, Süre: {Seconds} sn, Sonuç: {Outcome}",
                lines, requests, splits, left, refused, (int)(clock.GetUtcNow() - started).TotalSeconds, result.IsSuccess ? "tamam" : result.Error!.Code);
        }
        return result;
    }

    // One log line per gathered send, found by this name (prod-logs --grep): counts only, no ids, codes or values.
    internal const string GatheredSendLog = "PAZARAMA_GATHERED_SEND";

    // How many barcodes a send carried, how many of them did not go without being refused, and how many were refused (as the job judges them).
    private static (int Lines, int Left, int Refused) Tally(PazaramaPriceInventoryRules.SplitBodies bodies, string? operationId)
    {
        var (stock, price) = (bodies.StockItems.Select(PazaramaPriceInventoryRules.Code).ToList(), bodies.PriceItems.Select(PazaramaPriceInventoryRules.Code).ToList());
        var (left, refused) = (new HashSet<string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        foreach (var part in PazaramaBatchMapper.ParseOperation(operationId ?? "").Where(part => !part.Sent && !part.Held))
            (part.DataId == PazaramaBatchMapper.NotSentCode ? left : refused).UnionWith((part.Family == "s" ? stock : price).Skip(part.Offset ?? 0).Take(part.ExpectedCount));
        refused.ExceptWith(left);
        return (stock.Concat(price).Distinct(StringComparer.OrdinalIgnoreCase).Count(), left.Count, refused.Count);
    }

    // At most this many extra requests split refused requests in one send ("already held"; with isolateRefusals every refusal). Every request waits for the
    // shared 10 s price/stock slot, so the budget keeps a send within a few minutes; what it does not reach stays not sent
    // and comes back in the next send, without the lines this send recorded.
    internal const int MaxSplitRequests = 24;
    internal const string BatchIdMissingCode = "PAZARAMA_BATCH_ID_MISSING";

    // Stock goes first (an unsent stock change risks overselling) and the two requests stand alone:
    // Pazarama refuses a value it already holds, so a retry must not depend on resending the part that
    // was accepted. A part that was refused, or not sent because the other was accepted and this one
    // failed, is kept in the operation id as "{kind}!:{code}:{count}" so its lines are reported as not
    // sent while the accepted part is recorded.
    internal static async Task<AdapterResult<RemoteOperationRef>> PushAsync(
        PazaramaPriceInventoryRules.SplitBodies bodies,
        Func<string, string, CancellationToken, Task<AdapterResult<JsonDocument>>> send,
        Func<DateTimeOffset> now,
        CancellationToken cancellationToken,
        bool isolateRefusals = false,
        Action<string, int, int>? onSplit = null)
    {
        // isolateRefusals (a gathered send): a request refused for any of its values is split like an "already held" one, until the refused
        // barcode stands alone: only that one is refused, any other part that did not go is named not sent (NotSentCode). The barcodes that
        // ended alone and refused in the stock list start alone in the price list, so its other lines need no second search for them.
        // A list (or a whole send) of several lines of which Pazarama took none was refused for a reason of its own, not for its lines
        // (LeaveAllUnsent): then the lines that stood alone are not sent either, and a line that is bad gets its refusal from its own send.
        var refusedAlone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>(2);
        RateLimitMetadata? rate = null;
        AdapterError? lastError = null;
        // A held part (a value Pazarama already has) is neither sent nor failed: it does not stop a passing failure of the
        // other part from retrying the whole send, which only meets the same "already held" answer again.
        var accepted = 0;
        var held = 0;
        var splitsLeft = MaxSplitRequests;
        foreach (var (kind, path, items) in new[] { ("s", PazaramaHttpClient.StockUpdate, bodies.StockItems), ("p", PazaramaHttpClient.PriceUpdate, bodies.PriceItems) })
        {
            if (items.Count == 0) continue;
            // Pazarama refuses a whole request over one barcode whose value it already holds ("… önceki değerleriyle aynı
            // olamaz") and does not say which one. Such a request is split in halves and each half is sent again, in list
            // order, until the held barcodes stand alone. A part of a split list carries its position in the list
            // ("{kind}:{id}:{count}:{offset}") so the job finds its barcodes.
            var ranges = new Stack<(int Offset, int Count)>(PazaramaPriceInventoryRules.StartRanges(items, refusedAlone, splitsLeft).Reverse());
            var split = ranges.Count > 1;
            var (listStart, takenBefore) = (parts.Count, accepted + held);
            splitsLeft -= ranges.Count - 1;
            while (ranges.TryPop(out var range))
            {
                var position = split ? ":" + range.Offset.ToString(CultureInfo.InvariantCulture) : "";
                var count = range.Count.ToString(CultureInfo.InvariantCulture);
                var body = new JsonObject { ["items"] = new JsonArray(items.Skip(range.Offset).Take(range.Count).Select(item => item?.DeepClone()).ToArray()) }.ToJsonString();
                var result = await send(path, body, cancellationToken);
                rate = result.RateLimit ?? rate;
                if (!result.IsSuccess)
                {
                    var alreadyHeld = PazaramaPriceInventoryRules.AlreadyHeld(result.Error!.SafeMessage);
                    if (isolateRefusals && !alreadyHeld && range.Count == 1 && result.Error!.Class == AdapterErrorClass.Validation) refusedAlone.Add(PazaramaPriceInventoryRules.Code(items[range.Offset]));
                    else if (alreadyHeld || isolateRefusals && result.Error!.Class == AdapterErrorClass.Validation)
                    {
                        // One barcode whose value Pazarama already holds: that part is up to date, not failed.
                        if (range.Count == 1)
                        {
                            parts.Add($"{kind}=:{PazaramaBatchMapper.AlreadyHeldMarker}:1{position}");
                            held++;
                            continue;
                        }
                        if (splitsLeft >= 2)
                        {
                            splitsLeft -= 2;
                            split = true;
                            onSplit?.Invoke(kind == "s" ? "stok" : "fiyat", range.Count, splitsLeft);
                            var first = range.Count / 2;
                            ranges.Push((range.Offset + first, range.Count - first));
                            ranges.Push((range.Offset, first));
                            continue;
                        }
                        // The split budget is spent: this range stays not sent (below) and comes back in the next send.
                    }
                    lastError = result.Error!;
                    // Nothing accepted and the failure may be passing: the whole send is retried.
                    if (accepted == 0 && result.Error!.Class is not AdapterErrorClass.Validation) return AdapterResult<RemoteOperationRef>.Failure(result.Error!, result.RateLimit);
                    var refused = !isolateRefusals || range.Count == 1 && result.Error!.Class == AdapterErrorClass.Validation;
                    parts.Add($"{kind}!:{(refused ? PazaramaBatchMapper.MarkerCode(result.Error!.Code) : PazaramaBatchMapper.NotSentCode)}:{count}{position}");
                    continue;
                }
                using var document = result.Value!;
                var dataId = PazaramaHttpClient.Data(document.RootElement, out var data) && data.ValueKind == JsonValueKind.String ? data.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(dataId))
                {
                    var missing = PazaramaHttpClient.Failure<RemoteOperationRef>(AdapterErrorClass.ContractViolation, BatchIdMissingCode, "Pazarama fiyat-stok yanıtında işlem numarası (dataId) yok.", HttpStatusCode.BadGateway);
                    if (accepted == 0 && held == 0) return missing;
                    // ADAPTOR-DIGER-3: parts already accepted or held keep their tracking ids; this part, whose result
                    // cannot be read without one, is kept as not sent and comes back in the next send.
                    lastError = missing.Error;
                    parts.Add($"{kind}!:{(isolateRefusals ? PazaramaBatchMapper.NotSentCode : BatchIdMissingCode)}:{count}{position}");
                    continue;
                }
                parts.Add($"{kind}:{dataId}:{count}{position}");
                accepted++;
            }
            if (isolateRefusals && items.Count > 1 && accepted + held == takenBefore) LeaveAllUnsent(parts, listStart);
        }
        if (isolateRefusals && accepted + held == 0 && Math.Max(bodies.StockItems.Count, bodies.PriceItems.Count) > 1) LeaveAllUnsent(parts, 0);
        // Nothing taken: the request's own refusal, unless its lines were judged apart.
        if (accepted == 0 && held == 0 && lastError is not null && !(isolateRefusals && Math.Max(bodies.StockItems.Count, bodies.PriceItems.Count) > 1)) return AdapterResult<RemoteOperationRef>.Failure(lastError, rate);
        return AdapterResult<RemoteOperationRef>.Success(new(string.Join('|', parts), "PRICE_STOCK_UPDATE", now()), rate);
    }

    // The refused parts from this one on become parts that did not go: "{kind}!:{code}:…" with NotSentCode in the code's place.
    private static void LeaveAllUnsent(List<string> parts, int from)
    {
        for (var index = from; index < parts.Count; index++)
        {
            var fields = parts[index].Split(':');
            fields[1] = PazaramaBatchMapper.NotSentCode;
            parts[index] = string.Join(':', fields);
        }
    }
}
