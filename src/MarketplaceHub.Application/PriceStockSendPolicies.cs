using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

// AvailableBefore and AvailableAfter: the variant's available stock on either side of the movement (StockMovementWriter).
// Sale: an order read made the movement (OrderIngestionService); a decrease of a sale goes ahead of every other one.
public sealed record StockProjectionChange(Guid VariantId, long ProjectionVersion, string SourceEventId, decimal AvailableBefore = 0m, decimal AvailableAfter = 0m, bool Sale = false);
// Tier: the send's place in its store's queue (JobPriorityPolicy.ForStockSend); a send that carries less than the marketplace
// may hold goes ahead of price edits and increases, a sale's ahead of any other decrease.
public sealed record StockProjectionTarget(Guid ConnectionId, Guid VariantId, string SourceEventId, string DedupKey, StockSendTier Tier = StockSendTier.PriceOrIncrease);

public enum StockProjectionDispatchDecision { Skip, HoldForPricePolicy, Dispatch }

public static class StockProjectionOutboxPolicy
{
    public static string DedupKey(Guid connectionId, Guid variantId, long projectionVersion) =>
        $"stock-projection:{connectionId:N}:{variantId:N}:v{projectionVersion}";

    // A stock change reaches every connection that sells the variant (an ACTIVE offer), not only the
    // connection whose order caused it; a manual adjustment or a return restock has no connection of
    // its own. The dispatch sends the current projection, so the latest version per variant is enough. Movements of one
    // variant in one save count together: a unit given back and a unit sold lower nothing; what they lower is a sale's when
    // any of them came from an order.
    public static IReadOnlyList<StockProjectionTarget> FanOut(IEnumerable<StockProjectionChange> changes, IEnumerable<(Guid ConnectionId, Guid VariantId)> activeOffers)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(activeOffers);
        var latest = changes
            .GroupBy(change => change.VariantId)
            .ToDictionary(group => group.Key, group =>
            {
                var last = group.MaxBy(change => change.ProjectionVersion)!;
                var lowers = last.AvailableAfter < group.MinBy(change => change.ProjectionVersion)!.AvailableBefore;
                return (Last: last, Tier: !lowers ? StockSendTier.PriceOrIncrease : group.Any(change => change.Sale) ? StockSendTier.Sale : StockSendTier.Decrease);
            });
        return activeOffers
            .Distinct()
            .Where(offer => latest.ContainsKey(offer.VariantId))
            .OrderBy(offer => offer.ConnectionId)
            .ThenBy(offer => offer.VariantId)
            .Select(offer =>
            {
                var (change, tier) = latest[offer.VariantId];
                return new StockProjectionTarget(offer.ConnectionId, offer.VariantId, change.SourceEventId, DedupKey(offer.ConnectionId, offer.VariantId, change.ProjectionVersion), tier);
            })
            .ToList();
    }

    // Build outcomes meaning there is nothing to send for this variant on this connection (already
    // sent, not live there, or an offer the user must fix): the dispatch is finished, and a reconcile
    // scan moves on to the next candidate instead of stopping.
    public static bool IsSettledBuildFailure(string? code) =>
        code is "NO_EXTERNAL_CHANGES" or "LIVE_OFFER_REQUIRED" or "CHANNEL_OFFER_INVALID";

    // Every automatic price-and-stock request carries the price as well, so a stock dispatch needs
    // both write policies. With the price policy off the stock is held (and reported) instead of
    // being sent with a price the seller may be managing on the marketplace.
    public static StockProjectionDispatchDecision Decide(bool stockWriteEnabled, bool priceWriteEnabled) =>
        !stockWriteEnabled ? StockProjectionDispatchDecision.Skip
        : !priceWriteEnabled ? StockProjectionDispatchDecision.HoldForPricePolicy
        : StockProjectionDispatchDecision.Dispatch;

    // A price edit of an offer queues the same dispatch as a stock change; its key is the offer's price version, so a
    // later stock change of the variant (its own projection version) never takes the place of the price edit.
    // offerVersion: a save of the offer that changed no price (its safety stock, its status) is a change of its own, so
    // the key names the offer's version too and a new save is never taken for an earlier dispatch of the same price.
    public static string PriceChangeDedupKey(Guid connectionId, Guid variantId, long priceVersion, long? offerVersion = null) =>
        offerVersion is { } version ? $"price-change:{connectionId:N}:{variantId:N}:p{priceVersion}:v{version}" : $"price-change:{connectionId:N}:{variantId:N}:p{priceVersion}";

    // IND-001: the dispatch a poll queues when its superseded answer moved a mark back (PriceInventorySendPolicy.
    // NeedsCompensation). One per polled job and variant: a poll run again (a retry after its save) finds the key taken.
    public const string SupersededSourcePrefix = "superseded:";

    public static string SupersededDedupKey(Guid connectionId, Guid variantId, Guid polledJobId) =>
        $"stock-superseded:{connectionId:N}:{variantId:N}:j{polledJobId:N}";

    public static string SupersededSourceEvent(Guid polledJobId) => $"{SupersededSourcePrefix}{polledJobId:N}";
}

// Owner decision A (30 Oct 2026): an automatic price/stock send needs the connection's master switch and both
// automatic write policies (PRICE_WRITE and STOCK_WRITE). While any of them is off no dispatch, reconcile or push job
// is created at all. A policy row that does not exist counts as off: a gate is opened only by a switch someone set.
public static class AutomaticPriceStockWriteGate
{
    public static bool IsOpen(bool masterSwitchOn, bool? priceWriteEnabled, bool? stockWriteEnabled) =>
        masterSwitchOn && priceWriteEnabled == true && stockWriteEnabled == true;

    // Owner decision B: whatever changed while the gate was closed is never sent. When it opens, every offer of the
    // connection is marked as sent at its current values, so only the changes made after enabling go out.
    public static bool Opens(bool wasOpen, bool isOpen) => !wasOpen && isOpen;
}

public enum PanelPriceStockSendDecision { Allowed, GlobalWritesOff, ConnectionWritesOff }

// Owner, 9 Nov 2026: a price/stock send the owner starts on a product (Platformlarda Güncelle, Hızlı Güncelle) is a
// manual write, not an automatic one. It needs only the general external-write gate (the server's switch and the
// connection's "Dış Yazma Ana Anahtarı"); the automatic price/stock policies (PRICE_WRITE, STOCK_WRITE, "Otomatik Dış
// Yazmalar") govern only what the system sends on its own and stay closed by the owner's choice. The job carries
// Manual, so the worker asks no automatic policy either (PriceInventoryOutboxPolicy.RequiredWritePolicies).
public static class PanelPriceStockSendPolicy
{
    public const string BlockedCode = "EXTERNAL_WRITES_DISABLED";

    public static PanelPriceStockSendDecision Decide(bool globalWritesEnabled, bool connectionWritesEnabled) =>
        !globalWritesEnabled ? PanelPriceStockSendDecision.GlobalWritesOff
        : !connectionWritesEnabled ? PanelPriceStockSendDecision.ConnectionWritesOff
        : PanelPriceStockSendDecision.Allowed;

    // Names the switch that blocks and where it is turned on; never the automatic switch, which a manual send ignores.
    public static string Message(PanelPriceStockSendDecision decision, string? connectionName) => decision switch
    {
        PanelPriceStockSendDecision.GlobalWritesOff => "Sunucudaki genel dış yazma anahtarı (FeatureFlags:ExternalWrites) kapalı; elle başlatılan fiyat-stok gönderimi de yapılamaz. Bu anahtar sunucu ayarlarından açılır.",
        PanelPriceStockSendDecision.ConnectionWritesOff => $"{(string.IsNullOrWhiteSpace(connectionName) ? "Bu" : connectionName.Trim())} bağlantısında Dış Yazma Ana Anahtarı kapalı. Entegrasyonlar sayfasında bağlantının Yönet penceresindeki Pazaryerine Yazma sekmesinden açılır; otomatik fiyat-stok yazması kapalı kalabilir.",
        _ => string.Empty
    };
}

public enum OrderFreshnessDecision { Send, SendAfterTimeout, Wait }

// Owner decision C: the panel is the absolute stock master and every marketplace takes absolute numbers. A stock change
// made in the panel while an order of the connection is not read yet would overwrite the marketplace (which already
// took the order off) with a number that still counts the ordered unit. So an automatic send to a connection waits until
// an order read of that connection started after the change has finished: the order is taken off the panel first and
// the number sent already lacks it (panel 10, order on the marketplace, user sets 15, the read takes 1 off: 14 is sent).
// The wait is bounded; a connection whose order read is late or failing is sent to after the bound.
// Webhook first: a connection whose order notifications are healthy brings an order into the panel through its
// notification within seconds, while its scheduled read is only an eight-minute safety net. For it the change is
// covered once the notifications have had time to arrive (WebhookDeliveryGrace) and every notification received so far
// has been ingested; the scheduled read still covers it too, whichever comes first.
// A decrease to 0 does not wait (OrderFreshnessWait.SoldOutAsync): an order not read yet can only make the true stock lower, and a
// 0 raises no marketplace's number. Every other change waits; a store without notifications in a slow package waits up to its
// read interval (8 minutes in the smallest one).
// Residual window: an order placed on the marketplace after that read started and before the send arrives is not in the
// sent number. The marketplace already took it off its own stock, so it shows one unit too many until the next read
// (or its notification) takes it off the panel and the following send corrects it (one order-read interval;
// seconds with webhooks).
public static class OrderFreshnessGatePolicy
{
    public const string OrderReadCursor = "ORDERS_HOT";
    public static readonly TimeSpan DefaultMaxWait = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan RecheckDelay = TimeSpan.FromSeconds(30);
    // How long a marketplace takes to notify an order: measured on 30 Oct 2026 over the week's 32 Trendyol orders that
    // came by notification, order placed to order in the panel was 33 s at the median, 84 s at p90 and 97 s at most
    // (Hepsiburada: 2 s). Ingesting a received notification took 0.4 s at the median and 8 s at p95.
    public static readonly TimeSpan WebhookDeliveryGrace = TimeSpan.FromMinutes(2);
    public const string WaitCode = "ORDER_READ_PENDING";
    public const string WaitMessage = "Değişiklikten sonra başlayan sipariş okuması bekleniyor; araya düşen sipariş önce stoktan düşülecek, sonra gönderilecek.";

    // An order read that started at or after the change and has finished successfully.
    public static bool OrdersReadAfter(DateTimeOffset changedAt, DateTimeOffset? lastAttemptAt, DateTimeOffset? lastSuccessAt) =>
        lastAttemptAt is { } attempt && attempt >= changedAt && lastSuccessAt is { } success && success >= attempt;

    // With healthy notifications, an order placed before the change has been notified once the grace has passed, and
    // it is in the panel once no received notification still waits to be ingested.
    public static bool NotificationsCover(DateTimeOffset changedAt, DateTimeOffset now, bool webhookHealthy, bool notificationsPending) =>
        webhookHealthy && !notificationsPending && now - changedAt >= WebhookDeliveryGrace;

    // Whether the notification rule can apply yet: before the grace has passed only the order read can satisfy the gate,
    // so the webhook state need not be looked up.
    public static bool NotificationGraceElapsed(DateTimeOffset? changedAt, DateTimeOffset now) =>
        changedAt is { } changed && now - changed >= WebhookDeliveryGrace;

    public static OrderFreshnessDecision Decide(bool readsOrders, DateTimeOffset? changedAt, DateTimeOffset? lastAttemptAt, DateTimeOffset? lastSuccessAt, DateTimeOffset now, TimeSpan maxWait,
        bool webhookHealthy = false, bool notificationsPending = false)
    {
        if (!readsOrders || changedAt is not { } changed) return OrderFreshnessDecision.Send;
        if (OrdersReadAfter(changed, lastAttemptAt, lastSuccessAt)) return OrderFreshnessDecision.Send;
        if (NotificationsCover(changed, now, webhookHealthy, notificationsPending)) return OrderFreshnessDecision.Send;
        return now - changed >= maxWait ? OrderFreshnessDecision.SendAfterTimeout : OrderFreshnessDecision.Wait;
    }
}

public static class PriceInventoryOutboxPolicy
{
    // A price-and-stock request writes both values on every marketplace (Trendyol's included), so an
    // automatic send needs both write policies; a send started from the panel is guarded by the
    // connection switch alone, except on PTT AVM, whose manual sends have their own MANUAL_WRITE switch.
    public static IReadOnlyList<string> RequiredWritePolicies(bool manual, string? platformCode = null) =>
        !manual ? [MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock]
        : PttAvmManualWritePolicy.Applies(platformCode) ? [MarketplaceExternalWritePolicies.Manual]
        : [];

    public static bool IsCurrent(PriceInventoryPushLine line, long projectionVersion, long priceVersion) =>
        line.ProjectionVersion == projectionVersion && line.PriceVersion == priceVersion;

    public static string DedupKey(Guid connectionId, IEnumerable<PriceInventoryPushLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var revision = string.Join("\n", lines
            .OrderBy(line => line.OfferId)
            .ThenBy(line => line.VariantId)
            .Select(line => string.Join('|',
                line.VariantId.ToString("N"),
                line.OfferId.ToString("N"),
                line.Barcode,
                line.Quantity.ToString("0.####", CultureInfo.InvariantCulture),
                line.ListPrice.ToString("0.####", CultureInfo.InvariantCulture),
                line.SalePrice.ToString("0.####", CultureInfo.InvariantCulture),
                line.Currency,
                line.ProjectionVersion.ToString(CultureInfo.InvariantCulture),
                line.PriceVersion.ToString(CultureInfo.InvariantCulture),
                line.PriceHash)));
        var revisionHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(revision)));
        return $"price-inventory:{connectionId:N}:revision:{revisionHash}";
    }

    // Q-1/K-1: a job queued, running or succeeded still stands for its values, so the same values are not
    // queued again. A job that ended without getting them through (blocked, dead, cancelled, manual review)
    // gives up its dedup key ("...:retired:{id}") so they can be sent again; before, it kept the key until
    // retention removed it, and the reconcile scan and the panel's send took it as already sent.
    public static bool HoldsDedupKey(JobStatus status) =>
        status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled or JobStatus.Succeeded;

    // A send-log row of another job for an offer a new send carries: the code it went to, when it went, which fields it carried
    // and what came of it.
    public sealed record OtherSendRow(Guid OfferId, string Barcode, DateTimeOffset At, bool CarriedQuantity, bool CarriedPrice, string Result);

    // Second review of 7 Dec 2026: a job that succeeded under the values' key stands for them only while the marketplace may
    // still hold them. The key names the values, not what the marketplace was told in between: a safety stock edit and back
    // (3, 4, 3 at one stock version) or any other round trip builds the first key again, and its old success kept it, so the
    // marketplace kept the middle value (4 while the panel said 3: overselling). A line is built again only when its mark
    // says its values are not on the marketplace, so the success no longer stands once another job sent the same offer and
    // code a field the line carries after it went (any result but a refusal: the marketplace may hold that value). A send
    // to another code (a barcode changed and back) leaves this code's listing as the success left it: it still stands.
    // No loop: the new send succeeds under the key, and stands until yet another job sends the offer after it.
    // ownUnsent (8 Dec 2026): the job's own rows for a part it never got through although it succeeded, a send cut off
    // part-way (PRICE_INVENTORY_LINES_NOT_SENT: a line not sent at all, or its stock not sent after its price was written).
    // The success says nothing of that part, so it does not stand for a new line carrying it: the same values go again, as
    // the job's note promises, instead of waiting for a new value or the hourly or nightly read.
    // Review of 8 Dec 2026: an automatic send (automaticNow set) gives that key up only once the job ended an hour ago
    // (AutomaticResendAfter, the rule of every failure that does not pass): a lasting failure (Shopify writing the price and
    // never the stock) costs one job an hour, not one every 15-minute scan; a rate-limit cut goes again an hour later. The
    // owner's own send (automaticNow null) goes at once: pressing the button is his decision.
    public static bool SucceededSendStillStands(DateTimeOffset wentAt, IEnumerable<OtherSendRow> otherRows, IReadOnlyList<PriceInventoryPushLine> lines, IEnumerable<OwnUnsentRow>? ownUnsent = null,
        DateTimeOffset? completedAt = null, DateTimeOffset? automaticNow = null)
    {
        ArgumentNullException.ThrowIfNull(otherRows);
        ArgumentNullException.ThrowIfNull(lines);
        var rows = otherRows.ToList();
        var unsentWaits = automaticNow is { } now && completedAt is { } ended && now - ended < AutomaticResendAfter;
        var unsent = unsentWaits ? [] : ownUnsent?.ToList() ?? [];
        if (lines.Any(line => unsent.Any(row => row.OfferId == line.OfferId && string.Equals(row.Barcode, line.Barcode, StringComparison.Ordinal)
                && (row.QuantityUnsent && !line.QuantityOmitted || row.PriceUnsent && !line.PriceOmitted))))
            return false;
        return !lines.Any(line => rows.Any(row => row.OfferId == line.OfferId && string.Equals(row.Barcode, line.Barcode, StringComparison.Ordinal) && row.At > wentAt
            && (row.CarriedQuantity && !line.QuantityOmitted || row.CarriedPrice && !line.PriceOmitted)
            && !string.Equals(row.Result, PriceStockSendResults.Rejected, StringComparison.Ordinal)));
    }

    // A send-log row that carried a price, whatever came of it.
    public sealed record SentPriceRow(Guid OfferId, string Barcode, decimal SalePrice, decimal? ListPrice);

    // The key does not name an omitted price, so a job that succeeded with the stock alone (its price was held: a first-ever price before
    // 28 Dec 2026) would swallow the send of the same values with the price, and the price would wait for a new value. It does not
    // stand for a line whose price it left out and no send ever carried. No loop: once sent, the price has its row, taken or refused.
    public static bool LeftAPriceUnsent(IReadOnlyList<PriceInventoryPushLine> held, IReadOnlyCollection<SentPriceRow> sentPrices, IReadOnlyList<PriceInventoryPushLine> lines)
    {
        ArgumentNullException.ThrowIfNull(held);
        ArgumentNullException.ThrowIfNull(sentPrices);
        ArgumentNullException.ThrowIfNull(lines);
        return lines.Any(line => !line.PriceOmitted
            && held.Any(other => other.OfferId == line.OfferId && string.Equals(other.Barcode, line.Barcode, StringComparison.Ordinal) && other.PriceOmitted)
            && !sentPrices.Any(row => row.OfferId == line.OfferId && string.Equals(row.Barcode, line.Barcode, StringComparison.Ordinal)
                && row.SalePrice == line.SalePrice && (row.ListPrice is null || row.ListPrice == line.ListPrice)));
    }

    // A row of the succeeded job itself for a line part it never sent: the stock, the price or both.
    public sealed record OwnUnsentRow(Guid OfferId, string Barcode, bool QuantityUnsent, bool PriceUnsent);

    public const string RetiredMarker = ":retired:";

    public static string RetiredDedupKey(string dedup, Guid jobId) => $"{dedup}{RetiredMarker}{jobId:N}";

    // IND-001 (reviews of 7 Dec 2026): the send a poll's follow-up dispatch queues carries values a job may already have sent and
    // succeeded with BEFORE the stale answer came (the newer send confirmed first); that job's key would swallow the follow-up
    // and nothing would go. So the follow-up gets a key of its own, named after the polled job ({values}:superseded:{job}),
    // and DecideFollowUp looks at every job of the same values (the values' own key and the other follow-ups of them).
    public const string SupersededMarker = ":superseded:";

    public static string SupersededSendDedupKey(string dedup, Guid polledJobId) => $"{dedup}{SupersededMarker}{polledJobId:N}";

    // A job of the follow-up's values. SubmittedAt: when its request went (its first send-log row), null while it has not gone.
    // CarriesEveryField: its lines carry every field the follow-up's lines carry (a price-only job of the same values does not
    // carry the stock, and its rebuild at SUBMIT would end superseded; nor does a line whose price Trendyol refused carry the
    // stock of a stock-only follow-up: CarriesEveryField).
    // IsFollowUp: the job is another follow-up of the same values (its key carries SupersededMarker).
    public sealed record FollowUpHolder(JobStatus Status, string? LastErrorCode, DateTimeOffset? CompletedAt, DateTimeOffset? SubmittedAt, bool CarriesEveryField, bool IsFollowUp = false);

    public enum FollowUpSendDecision { Send, Absorbed, Withheld }

    // Whether a job's lines (held) carry every field the given lines carry, for the same offer and barcode (a price-only job of
    // the same values does not carry the stock). priceRefusedOffers: the offers of the job's lines Trendyol refused for their
    // price alone (TrendyolPriceRefusal; it wrote that line's stock neither). Such a line carried no stock the marketplace
    // judged, so it does not carry the stock of a line that now goes without the price (owner decision of 27 Nov 2026: the
    // stock still goes; review of 7 Dec 2026, YAZMA-B: the same values' key held the stock-only send back for good). A line
    // that carries the price again is carried as before: the refused price is not sent again by the automatic send.
    // Bound (deterministic refusals): such a job gives its key up once, for one request of the same values without the
    // refused prices. In a batch whose other lines were refused for other reasons those lines go again in that request; if
    // it is only partly taken, the still-refused lines go once more under a new key of the smaller batch (the batch-key rule
    // every partly refused batch has), so at most two extra requests carry a refused line, then its own refusal holds it.
    public static bool CarriesEveryField(IReadOnlyList<PriceInventoryPushLine> held, IReadOnlyCollection<Guid> priceRefusedOffers, IReadOnlyList<PriceInventoryPushLine> lines)
    {
        ArgumentNullException.ThrowIfNull(held);
        ArgumentNullException.ThrowIfNull(priceRefusedOffers);
        ArgumentNullException.ThrowIfNull(lines);
        return lines.All(line => held.Any(other => other.OfferId == line.OfferId && string.Equals(other.Barcode, line.Barcode, StringComparison.Ordinal)
            && (line.QuantityOmitted || !other.QuantityOmitted && !(line.PriceOmitted && !other.PriceOmitted && priceRefusedOffers.Contains(other.OfferId)))
            && (line.PriceOmitted || !other.PriceOmitted)));
    }

    // Review of YAZMA-B (7 Dec 2026): a failed job whose key the automatic send would take over because it carried no field of
    // the new send (a price-refused line beside a stock-only send) does not give it up while a follow-up of the same values
    // ({values}:superseded:{job}) carrying every field stands for them: queued or running (the same request would go twice), or
    // refused by the marketplace (those very values would go once more). A follow-up that succeeded does not stand: the line is
    // built again only when its mark says the values are not on the marketplace (a safety stock edit and back, second review
    // of 7 Dec 2026), and then they must go.
    public static bool FollowUpStandsForTheValues(IEnumerable<FollowUpHolder> followUps)
    {
        ArgumentNullException.ThrowIfNull(followUps);
        return followUps.Any(followUp => followUp.CarriesEveryField
            && (followUp.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled || !HoldsDedupKey(followUp.Status) && RefusedValues(followUp.LastErrorCode)));
    }

    // Absorbed: a job of the same values carrying every field went after the stale answer (its request was submitted at or
    // after it; the completion time is written later and says nothing of when it went), or is queued and has not gone yet.
    // Withheld: a job of the same values carrying every field the follow-up carries ended without getting them through and
    // the automatic send's own rule does not send them again yet (the marketplace refused these very values; any other
    // failure for an hour: AutomaticSendMayRetire). A job that left a field out says nothing of that field (a refused
    // price-only job does not hold back the stock; review of 7 Dec 2026). Another follow-up withholds only when the marketplace
    // refused the values: its other failures are seen by nobody once the hour passes (the catch-up scan looks at the values'
    // own key), so they do not hold a new stale answer's follow-up back. Send otherwise.
    public static FollowUpSendDecision DecideFollowUp(IEnumerable<FollowUpHolder> holders, DateTimeOffset staleAnswerAt, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(holders);
        var withheld = false;
        foreach (var holder in holders)
        {
            if (!HoldsDedupKey(holder.Status))
            {
                if (holder.CarriesEveryField)
                    withheld |= holder.IsFollowUp ? RefusedValues(holder.LastErrorCode) : !AutomaticSendMayRetire(holder.Status, holder.LastErrorCode, holder.CompletedAt, now);
                continue;
            }
            if (!holder.CarriesEveryField) continue;
            if (holder.SubmittedAt is { } submitted ? submitted >= staleAnswerAt : holder.Status != JobStatus.Succeeded) return FollowUpSendDecision.Absorbed;
        }
        return withheld ? FollowUpSendDecision.Withheld : FollowUpSendDecision.Send;
    }

    // Codes of a job that stopped before its request: the automatic send checks the same switches first.
    private static readonly string[] PreSendStopCodes = ["EXTERNAL_WRITES_DISABLED", "EXTERNAL_WRITE_POLICY_DISABLED", "CONNECTION_NOT_FOUND"];

    // The marketplace answered and refused these very values; sent again they would be refused again.
    private static readonly string[] RefusedValueCodes = ["PRICE_INVENTORY_REJECTED", "PRICE_INVENTORY_PARTIAL_FAILURE", "PRICE_INVENTORY_PRICE_REFUSED_STOCK_WRITTEN"];

    public static bool RefusedValues(string? lastErrorCode) => RefusedValueCodes.Contains(lastErrorCode, StringComparer.Ordinal);

    public static readonly TimeSpan AutomaticResendAfter = TimeSpan.FromHours(1);

    // The automatic send (a stock dispatch, the reconcile scan every 15 minutes) retires a failed job of the
    // same values on its own terms: at once when the job stopped before its request (a cancelled job, a
    // switch or policy that was off), an hour after it ended otherwise, so a failure that has not cleared
    // (an expired key, an outage) costs one job an hour instead of one every scan; never when the
    // marketplace refused the values, which wait for a new value or the panel's send.
    public static bool AutomaticSendMayRetire(JobStatus status, string? lastErrorCode, DateTimeOffset? completedAt, DateTimeOffset now)
    {
        if (HoldsDedupKey(status)) return false;
        if (status == JobStatus.Cancelled || status == JobStatus.Blocked && PreSendStopCodes.Contains(lastErrorCode, StringComparer.Ordinal)) return true;
        if (RefusedValueCodes.Contains(lastErrorCode, StringComparer.Ordinal)) return false;
        return completedAt is null || now - completedAt.Value >= AutomaticResendAfter;
    }
}
