using System.Globalization;

namespace MarketplaceHub.Application;

// Owner, 2 Dec 2026: "PTT AVM'de hepsi gidiyor ... sadece stoğu azalan ürünü gönderebiliyorsa o da öyle çalışsın." PTT AVM's
// Fiyat Stok Güncelle docs ask for the variants that need an update and the changed fields only, and say a request without
// variants deletes none (marketplace-docs/pttavm.md). They also say the variants' total becomes the product's stock, which
// leaves open whether a request naming some variants sets it to the sum of those or of all of them, and nothing says what
// happens to a variant's price difference when a request leaves its price out. Neither is proven, so an automatic stock
// send whose prices PTT AVM already holds carries just the variants whose stock changed, without any price, and every such
// product checks itself on PTT AVM (review of 2 Dec 2026: a wrong assumption may cost one product, briefly):
// - before the send the product (StokKontrolListesi: Miktar, KDVli) and its variant records (GetProductsWithVariants:
//   PriceDifference, Quantity) are read; a read that fails or lacks one of them sends that product whole instead;
// - once PTT AVM confirmed the send they are read again. A record gone, the product price or any record's price difference
//   changed (nothing sent a price), a record not sent dropped to zero stock, or a product stock that only the zeroing of the
//   variants not sent explains, means partial sends are not safe: the products go whole at once and the connection never
//   sends partially again (the mark is data on the connection's state row, not a setting);
// - a stock change the panel cannot explain proves nothing: the family goes whole at once. A read after the send that
//   fails is read again later (never a second write on no evidence); one that never comes leaves the result unknown.
//   Three unproven checks in a row (of different products) pause partial sends for the connection (everything goes whole,
//   as before) and one try is made again after seven days; a product unproven twice in a row, or one the product list does
//   not hold, is sent whole from then on.
// Trial (review of 2 Dec 2026): until TrialStreak checks in a row held, a request carries at most one partial product,
// every other product of it whole; after that at most MaxCheckedPerRequest, each checked. Only one checked request is on
// its way per connection at a time (a lease on the state row); a request that cannot take it goes whole. The catch-up scan,
// every resend and the full reconciliation always go whole.
// The state lives on a sync cursor row: a full reset that deletes the connection's sync cursors forgets it (accepted, owner
// review of 2 Dec 2026: the next partial send is checked again from the start).
public static class PttAvmPartialVariantPolicy
{
    // The connection's state row (integration.sync_cursors): OpaqueCursor holds the counters (PttAvmPartialVariantState),
    // LastErrorAt the time partial sends were found unsafe (never cleared by the worker) and LastError why.
    public const string StateResource = "PTTAVM_PARTIAL_VARIANT_STATE";
    public const string UnsafeCode = "PTTAVM_PARTIAL_VARIANT_UNSAFE";
    public const string UnverifiedCode = "PTTAVM_PARTIAL_VARIANT_UNVERIFIED";
    public const string PausedCode = "PTTAVM_PARTIAL_VARIANT_PAUSED_UNVERIFIED";
    public const string NotListedCode = "PTTAVM_PRODUCT_NOT_LISTED";
    public const string VerifyPendingCode = "PTTAVM_PARTIAL_VARIANT_VERIFY_PENDING";
    // Three checks in a row: one could hold by chance (PTT AVM's stock happening to equal the panel's), three on separate
    // sends make it unlikely, and the trial costs at most three products, one at a time.
    public const int TrialStreak = 3;
    // After the trial a checked request reads each partial product before and after: one StokKontrolListesi per product and
    // the variant list once (its pages, about 3 live) per read, so 2 × (3 + 3) = 12 of PTT AVM's 30 reads a minute at most,
    // and only one such request is on its way per connection.
    public const int MaxCheckedPerRequest = 3;
    public const int PauseAfterUnproven = 3;
    public const int ProductUnprovenLimit = 2;
    public static readonly TimeSpan PauseFor = TimeSpan.FromDays(7);
    // A try after the pause whose answer never came (its lines were not applied) lets another try go a day later.
    public static readonly TimeSpan TrialTimeout = TimeSpan.FromDays(1);
    // The checked request's lease: PTT AVM's tracking answer is waited for four hours, the read after it up to an hour more.
    public static readonly TimeSpan CheckLease = TimeSpan.FromHours(5);
    // A read after the send that fails is tried again this many times (2, 4, 8, 16 minutes later) before the result is unknown.
    public const int VerifyReadsMax = 4;

    public static TimeSpan VerifyDelay(int failedReads) => TimeSpan.FromMinutes(2 << Math.Clamp(failedReads - 1, 0, 4));

    // Review of 3 Dec 2026: the value records prove nothing per combination, so inconclusive results could repeat without
    // end; this many in a row (no check holding between them) pause partial sends for InconclusivePauseFor.
    public const int PauseAfterInconclusive = 3;
    public static readonly TimeSpan InconclusivePauseFor = TimeSpan.FromHours(24);

    // Whether the connection may send partially now: not paused after inconclusive results, and not paused after unproven
    // ones or paused for a week with no try on its way.
    public static bool PartialAllowed(PttAvmPartialVariantState state, DateTimeOffset now) =>
        (state.PausedUntil is not { } until || now >= until)
        && (state.PausedAt is not { } paused
            || now - paused >= PauseFor && (state.TrialAt is not { } trial || trial < paused || now - trial >= TrialTimeout));

    public static bool InTrial(PttAvmPartialVariantState state, DateTimeOffset now) => state.PausedAt is not null && PartialAllowed(state, now);

    public static bool ProductAllowed(PttAvmPartialVariantState state, string productCode) =>
        !(state.ExcludedProducts ?? []).Contains(productCode, StringComparer.OrdinalIgnoreCase);

    // How many products one request may carry partially: one during the trial, then MaxCheckedPerRequest.
    public static int PartialLimit(PttAvmPartialVariantState state) => state.Streak < TrialStreak ? 1 : MaxCheckedPerRequest;

    // Another job's checked request is still on its way (its lease has not run out; whether that job still runs is asked apart).
    public static bool LeasedToOther(PttAvmPartialVariantState state, Guid jobId, DateTimeOffset now) =>
        state.CheckJobId is { } holder && holder != jobId && state.CheckUntil is { } until && until > now;

    // A check that held: the streak grows; the run of unproven checks, the pause and the product's own misses end.
    public static PttAvmPartialVariantState AfterVerified(PttAvmPartialVariantState state, string productCode) =>
        state with { Verified = state.Verified + 1, Streak = state.Streak + 1, Unproven = 0, Inconclusive = 0, PausedAt = null, TrialAt = null, ProductMisses = Without(state.ProductMisses, productCode) };

    // Review of 2 Dec 2026: a difference PTT AVM answered that the send cannot explain (another sale, a send between the
    // reads) is not counted against the connection as unproven: the product goes whole and the trial starts over. Review of
    // 3 Dec 2026: the third in a row pauses partial sends for a day (Paused: this result started the pause).
    public static (PttAvmPartialVariantState State, bool Paused) AfterInconclusive(PttAvmPartialVariantState state, DateTimeOffset now)
    {
        var next = state with { Streak = 0, Inconclusive = state.Inconclusive + 1 };
        return next.Inconclusive >= PauseAfterInconclusive
            ? (next with { Inconclusive = 0, PausedUntil = (now + InconclusivePauseFor).ToUniversalTime() }, true)
            : (next, false);
    }

    // A check whose result stayed unknown (the read after the send never came). A product counts once towards the connection's streak; its second miss in a row takes it
    // off the partial path. Paused: true when this check started the pause (the one that raises the notice).
    public static (PttAvmPartialVariantState State, bool Paused) AfterUnproven(PttAvmPartialVariantState state, string productCode, DateTimeOffset now)
    {
        var misses = state.ProductMisses?.FirstOrDefault(x => string.Equals(x.Key, productCode, StringComparison.OrdinalIgnoreCase)).Value ?? 0;
        var next = misses + 1 >= ProductUnprovenLimit
            ? Exclude(state with { ProductMisses = Without(state.ProductMisses, productCode) }, productCode)
            : state with { ProductMisses = With(state.ProductMisses, productCode, misses + 1) };
        next = next with { Streak = 0 };
        if (misses == 0) next = next with { Unproven = next.Unproven + 1 };
        // The try after a pause proved nothing: paused again for a week, the streak kept.
        if (state.PausedAt is not null) return (next with { PausedAt = now.ToUniversalTime() }, false);
        if (next.Unproven >= PauseAfterUnproven) return (next with { PausedAt = now.ToUniversalTime(), TrialAt = null }, true);
        return (next, false);
    }

    public static PttAvmPartialVariantState Exclude(PttAvmPartialVariantState state, string productCode) =>
        ProductAllowed(state, productCode) ? state with { ExcludedProducts = [.. state.ExcludedProducts ?? [], productCode] } : state;

    private static Dictionary<string, int> With(IReadOnlyDictionary<string, int>? misses, string code, int count)
    {
        var copy = Without(misses, code) ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        copy[code] = count;
        return copy;
    }

    private static Dictionary<string, int>? Without(IReadOnlyDictionary<string, int>? misses, string code)
    {
        if (misses is null) return null;
        var copy = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in misses) if (!string.Equals(key, code, StringComparison.OrdinalIgnoreCase)) copy[key] = value;
        return copy;
    }

    // A read the check can judge: the product's stock and price, and every variant record with its price difference.
    public static bool Complete(PttAvmProductStockRead? read) => IncompleteReason(read) is null;

    // Why a read cannot be judged (null: it can), in the order Complete asks: no read, no stock, no price (KDVli missing or 0),
    // no variant record, a record without its price difference.
    public static string? IncompleteReason(PttAvmProductStockRead? read) =>
        read is null ? PttAvmReadFallbackReasons.ReadFailed
        : read.Quantity is null ? PttAvmReadFallbackReasons.QuantityMissing
        : read.PriceWithVat is null && !(read.PriceWithoutVat > 0 && read.VatRate is not null) ? PttAvmReadFallbackReasons.PriceMissingOrZero
        : read.Variants.Count == 0 ? PttAvmReadFallbackReasons.NoVariantRecords
        : read.Variants.Any(x => x.PriceDifference is null) ? PttAvmReadFallbackReasons.PriceDifferenceMissing
        : null;

    // 3 Dec 2026: the read before a send sent the product whole and nothing said why. What the read lacked, as counts and
    // present/missing/zero marks only (no raw answer, nothing but the product code and the price's presence).
    public static PttAvmReadFallback DescribeFallback(PttAvmPartialProduct product, PttAvmProductStockResult? result, string? wholeReadError)
    {
        var read = result?.Read;
        var errorCode = read is null ? result?.ErrorCode ?? wholeReadError : null;
        var expected = (product.FamilyVariantIds ?? product.SentVariantIds).Count;
        var records = read?.Variants.Count ?? 0;
        return new(product.ProductCode, IncompleteReason(read)!, errorCode, records, expected,
            read?.Variants.Count(x => x.PriceDifference is null) ?? 0,
            read is null ? PttAvmReadValueStates.Unread : read.PriceWithVatState ?? (read.PriceWithVat is null ? PttAvmReadValueStates.Missing : PttAvmReadValueStates.Present),
            read is null ? PttAvmReadValueStates.Unread : ValueState(read.Quantity),
            read?.RawEntries, read is not null && records != expected, read?.RowFields, read?.RecordFields, read?.CombinationNamedRecords);
    }

    public static string ValueState(decimal? value) => value is null ? PttAvmReadValueStates.Missing : value == 0 ? PttAvmReadValueStates.Zero : PttAvmReadValueStates.Present;

    // The job's note for the products a read sent whole.
    public static string FallbackNote(IReadOnlyList<PttAvmReadFallback> fallbacks) =>
        "PttAVM'de yalnız değişen varyant gönderilemedi (gönderim öncesi okuma eksik ya da varyant fiyatları farklı); ürün bütün gönderildi: "
        + string.Join("; ",
            fallbacks.Select(x => x.Reason == PttAvmReadFallbackReasons.MixedPrices ? $"{x.ProductCode} {x.Reason} (varyantlar farklı fiyatlı)"
                : $"{x.ProductCode} {x.Reason}{(x.ErrorCode is { } code ? $" ({code})" : "")}, kayıt {x.Records}/{x.Expected}, boş fiyat farkı {x.MissingDifferences}, KDVli {x.PriceWithVat}, Miktar {x.Quantity}"))
        + ".";

    // Interfered: between the read before the send and the one after, another send carried a variant of the family (another
    // job, a send from the panel, a price), or the family's stock moved in the panel (an order, a cancellation, an edit).
    // Review of 2 Dec 2026: then a stock or price difference proves nothing about the partial send; only a record gone stays
    // unsafe.
    public static (PttAvmPartialVerdict Verdict, string Reason) Judge(PttAvmPartialProduct product, PttAvmProductStockRead? before, PttAvmProductStockRead? after, bool interfered = false)
    {
        if (before is null || after is null) return (PttAvmPartialVerdict.Unreadable, $"PttAVM'de {product.ProductCode} ürünü gönderimden önce veya sonra okunamadı.");
        if (!Complete(before) || !Complete(after))
            return (PttAvmPartialVerdict.Unreadable, $"PttAVM {product.ProductCode} ürününün stoğunu, fiyatını veya varyant fiyat farklarını eksik bildirdi.");
        // A price without VAT read before the send must be read after it too, or the price cannot be compared.
        if (before.PriceWithoutVat is not null && (after.PriceWithoutVat is null || after.VatRate is null))
            return (PttAvmPartialVerdict.Unreadable, $"PttAVM {product.ProductCode} ürününün KDV'siz fiyatını veya KDV oranını gönderimden sonra bildirmedi.");
        var afterByKey = after.Variants.GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);
        var gone = before.Variants.Where(x => !afterByKey.ContainsKey(x.Key)).ToList();
        if (gone.Count > 0)
            return (PttAvmPartialVerdict.Unsafe, $"PttAVM'de {product.ProductCode} ürününün {gone.Count} varyant kaydı yalnız değişen varyantlar gönderildikten sonra listeden düştü.");
        if (interfered)
            return (PttAvmPartialVerdict.Inconclusive, $"PttAVM'de {product.ProductCode} ürün ailesi iki okuma arasında başka bir gönderimle ya da panelde bir stok hareketiyle değişti; karşılaştırma yapılamadı.");
        // Nothing sent a price: the product's price and every record's difference must be as they were.
        if (after.PriceWithVat != before.PriceWithVat)
            return (PttAvmPartialVerdict.Unsafe, string.Create(CultureInfo.InvariantCulture, $"PttAVM'de {product.ProductCode} ürününün fiyatı fiyat gönderilmeden "
                + $"{TurkishNumber.Amount(before.PriceWithVat)} TL'den {TurkishNumber.Amount(after.PriceWithVat)} TL'ye değişti."));
        // 3 Dec 2026: live a product with variants answers KDVli 0 and its price as KDVsiz with KDVOran; both must be as they
        // were (compared whenever the read before the send gave them).
        if (before.PriceWithoutVat is not null && (after.PriceWithoutVat != before.PriceWithoutVat || after.VatRate != before.VatRate))
            return (PttAvmPartialVerdict.Unsafe,
                string.Create(CultureInfo.InvariantCulture, $"PttAVM'de {product.ProductCode} ürününün KDV'siz fiyatı veya KDV oranı fiyat gönderilmeden değişti "
                    + $"({TurkishNumber.Amount(before.PriceWithoutVat)} TL, %{TurkishNumber.Rate(before.VatRate)} → {TurkishNumber.Amount(after.PriceWithoutVat)} TL, %{TurkishNumber.Rate(after.VatRate)})."));
        var repriced = before.Variants.Where(x => afterByKey[x.Key].PriceDifference != x.PriceDifference).ToList();
        if (repriced.Count > 0)
            return (PttAvmPartialVerdict.Unsafe,
                string.Create(CultureInfo.InvariantCulture, $"PttAVM'de {product.ProductCode} ürününün {repriced.Count} varyantının fiyat farkı fiyat gönderilmeden değişti "
                    + $"({TurkishNumber.Amount(repriced[0].PriceDifference)} → {TurkishNumber.Amount(afterByKey[repriced[0].Key].PriceDifference)} TL)."));
        // A record's Limit (live on every colour and size value record) is compared where the read before the send gave one.
        var relimited = before.Variants.Where(x => x.Limit is not null && afterByKey[x.Key].Limit != x.Limit).ToList();
        if (relimited.Count > 0)
            return (PttAvmPartialVerdict.Unsafe, $"PttAVM'de {product.ProductCode} ürününün {relimited.Count} varyant kaydının limiti yalnız değişen varyantlar gönderildikten sonra değişti.");
        // The two reads must hold the same records: one more after the send leaves them unequal and proves nothing.
        if (after.Variants.Count != before.Variants.Count || afterByKey.Count != before.Variants.Count)
            return (PttAvmPartialVerdict.Inconclusive, $"PttAVM'de {product.ProductCode} ürününün varyant kaydı sayısı gönderimden önce {before.Variants.Count}, sonra {after.Variants.Count}; karşılaştırma yapılamadı.");
        // Live the records are the product's colour and size values (keyed "{model}/{VariantId}"), not its combinations, and
        // each answers Quantity 0: there is no per-variant stock evidence, only the product's Miktar below.
        // A record not sent keeps its stock where PTT AVM gives one per record (live it gives 0 for every record). Record stock
        // is evidence only when every variant sent is found among the records by its code: otherwise a sent record could be
        // taken for one not sent. Review of 3 Dec 2026: on live this never applies. The codes sent are the variants' barcodes,
        // the records are colour and size values keyed "{model}/{VariantId}", so recordsMatched is false and nothing below
        // judges a record's stock; it stays for a store whose records are combinations under the sent codes.
        var sent = new HashSet<string>(product.SentCodes ?? [], StringComparer.OrdinalIgnoreCase);
        var recordsMatched = sent.Count > 0 && sent.All(afterByKey.ContainsKey);
        var unsent = recordsMatched ? before.Variants.Where(x => !sent.Contains(x.Key)).ToList() : [];
        var zeroed = unsent.Where(x => x.Quantity > 0 && afterByKey[x.Key].Quantity == 0).ToList();
        if (zeroed.Count > 0)
            return (PttAvmPartialVerdict.Unsafe, $"PttAVM'de {product.ProductCode} ürününün gönderilmeyen {zeroed.Count} varyantının stoğu yalnız değişen varyantlar gönderildikten sonra sıfırlandı.");
        var unsentMoved = unsent.Any(x => afterByKey[x.Key].Quantity != x.Quantity);
        var previous = before.Quantity!.Value;
        var now = after.Quantity!.Value;
        (PttAvmPartialVerdict, string) Held(string reason) => unsentMoved
            ? (PttAvmPartialVerdict.Inconclusive, $"PttAVM'de {product.ProductCode} ürününün gönderilmeyen bir varyantının stoğu gönderim sırasında değişti; karşılaştırma yapılamadı.")
            : (PttAvmPartialVerdict.Verified, reason);
        var unexplained = (PttAvmPartialVerdict.Inconclusive,
            $"PttAVM'de {product.ProductCode} ürününün stoğu gönderimden önce {previous:0}, sonra {now:0}; panelin toplamı {product.FamilyQuantity:0}, gönderilen değişiklik {product.SentQuantity - (product.SentPreviousQuantity ?? product.SentQuantity):0}. Karşılaştırma yapılamadı.");
        // Review of 2 Dec 2026: of the stock differences only the zeroing signature is unsafe, and it is looked at first: the
        // product's stock went to exactly the sent variants' stock while the panel holds more in the variants not sent.
        if (now == product.SentQuantity && now != previous && product.FamilyQuantity > product.SentQuantity)
            return (PttAvmPartialVerdict.Unsafe,
                $"PttAVM'de {product.ProductCode} ürününün stoğu yalnız değişen varyantlar gönderildikten sonra gönderilen varyantların adedine ({now:0}) indi; tüm varyantların toplamı {product.FamilyQuantity:0}, gönderilmeyen varyantlar sıfırlanmış görünüyor.");
        // PTT AVM held the panel's stock before the send: the family total as it was last sent, or (a sale PTT AVM counted
        // itself) the total being sent now. Then the product's stock must be the family total afterwards.
        if (previous == product.FamilyQuantity || previous == product.PreviousFamilyQuantity)
            return now == product.FamilyQuantity ? Held($"PttAVM'de {product.ProductCode} ürününün stoğu tüm varyantların toplamı ({now:0}), fiyatı ve fiyat farkları aynı.") : unexplained;
        if (product.SentPreviousQuantity is { } sentBefore)
        {
            // PTT AVM held only the sent variants' stock before (the others already 0 there): the send cannot show anything.
            if (previous == sentBefore && product.FamilyQuantity > product.SentQuantity) return unexplained;
            // Otherwise (the stock also changes outside the panel) the product's stock must have moved exactly as the sent
            // variants did against what PTT AVM last confirmed for them.
            if (now - previous == product.SentQuantity - sentBefore)
                return Held($"PttAVM'de {product.ProductCode} ürününün stoğu gönderilen değişiklik kadar değişti ({previous:0} → {now:0}), fiyatı ve fiyat farkları aynı.");
        }
        return unexplained;
    }
}

public enum PttAvmPartialVerdict { Verified, Unsafe, Inconclusive, Unreadable }

// Why a read before the send sent a product whole (PttAvmPartialVariantPolicy.IncompleteReason).
public static class PttAvmReadFallbackReasons
{
    public const string ReadFailed = "READ_FAILED";
    public const string QuantityMissing = "QUANTITY_MISSING";
    public const string PriceMissingOrZero = "PRICE_MISSING_OR_ZERO";
    public const string NoVariantRecords = "NO_VARIANT_RECORDS";
    public const string PriceDifferenceMissing = "PRICE_DIFFERENCE_MISSING";
    // Not a read: the family's variants are priced apart, so it never goes partially (review of 3 Dec 2026).
    public const string MixedPrices = "MIXED_PRICES";
    // The job's note code when a read sent a product whole and the job has nothing else to say.
    public const string NoteCode = "PTTAVM_PARTIAL_READ_INCOMPLETE";
}

public static class PttAvmReadValueStates
{
    public const string Present = "present";
    public const string Missing = "missing";
    public const string Zero = "zero";
    public const string Unread = "unread";
}

// One product a read before the send sent whole: its code, the reason (PttAvmReadFallbackReasons) and the read's error code
// when it failed, the variant records read against the panel variants expected, the records without a price difference, the
// presence of KDVli and Miktar (present / missing / zero / unread), the variant list's raw entries for the product, and
// whether the records read differ in number from the panel variants (shown only: the check never asked for that).
// RowFields / RecordFields / CombinationNamedRecords: the shape of the answer (PttAvmProductStockRead), null when unread.
public sealed record PttAvmReadFallback(string ProductCode, string Reason, string? ErrorCode, int Records, int Expected, int MissingDifferences, string PriceWithVat, string Quantity, int? RawEntries, bool RecordCountMismatch,
    string? RowFields = null, string? RecordFields = null, int? CombinationNamedRecords = null);

// The last time a read sent a product whole: reason, when, which product.
public sealed record PttAvmPartialFallback(string Reason, DateTimeOffset At, string? Product = null);

// One PTT AVM product an automatic send carried with only the variants whose stock changed. FamilyQuantity: the stock of
// every variant of the family the panel knows, as PTT AVM should hold it after the send; PreviousFamilyQuantity: the same
// total as it was last sent (null when a variant has none); SentQuantity: the variants carried; SentPreviousQuantity: what
// PTT AVM last confirmed for those (null when one has none); SentCodes: the PTT AVM codes of the variants carried (the keys
// of their records in GetProductsWithVariants); FamilyVariantIds: every panel variant of the PTT AVM product.
public sealed record PttAvmPartialProduct(string ProductCode, IReadOnlyList<Guid> SentVariantIds, int SentQuantity, int FamilyQuantity,
    int? PreviousFamilyQuantity, int? SentPreviousQuantity = null, IReadOnlyList<string>? SentCodes = null,
    IReadOnlyList<Guid>? FamilyVariantIds = null);

// The check of one product of a send: what PTT AVM held before the send, and when it was read.
public sealed record PttAvmPartialCheck(string ProductCode, PttAvmProductStockRead Before, DateTimeOffset? ReadAt = null);

// A PTT AVM product's own stock (StokKontrolListesi Miktar), VAT-inclusive price (KDVli; live 0 for a product with variants)
// and, as live it answers instead, its price without VAT (KDVsiz, null when 0 or missing) with its VAT rate (KDVOran), and its variant records
// (GetProductsWithVariants) with their price difference and stock.
public sealed record PttAvmProductStockRead(decimal? Quantity, decimal? PriceWithVat, IReadOnlyList<PttAvmVariantRecordRead> Variants, decimal? PriceWithoutVat = null, decimal? VatRate = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> Entries => Variants.Select(x => x.Key).ToList();

    // For the fallback's diagnosis only (never stored): KDVli as answered (present / missing / zero; PriceWithVat holds no
    // price for the last two) and the variant list's entries for the product before they became records.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? PriceWithVatState { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public int? RawEntries { get; init; }

    // The product row's and the first variant entry's fields with how each was answered (set / zero / empty / nil / listN),
    // never a value, and the entries whose VariantName joins values with "/" (a combination rather than a single value).
    [System.Text.Json.Serialization.JsonIgnore]
    public string? RowFields { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string? RecordFields { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public int? CombinationNamedRecords { get; init; }
}

// One variant record: its key (the variant's barcode, else "{product barcode}/{VariantId}", as the variant links name it), its
// price difference, stock and Limit. Live (3 Dec 2026) a record is a colour or size value, with Quantity 0.
public sealed record PttAvmVariantRecordRead(string Key, decimal? PriceDifference, decimal? Quantity, decimal? Limit = null);

// One product's read: the read, or the code it failed with (PTTAVM_PRODUCT_NOT_LISTED: the product list does not hold it).
public sealed record PttAvmProductStockResult(string ProductCode, PttAvmProductStockRead? Read, string? ErrorCode);

public interface IPttAvmProductStockPort
{
    // The products named, the variant list read once for all of them. A failure of the whole read (the variant list) fails
    // the call; a product that cannot be read carries its own error code.
    Task<AdapterResult<IReadOnlyList<PttAvmProductStockResult>>> ReadProductStocksAsync(AdapterContext context, IReadOnlyList<string> productBarcodes, CancellationToken cancellationToken);
}

// Verified: checks that held in all; Streak: in a row (the trial ends at TrialStreak); Unproven: checks in a row that proved
// nothing (each product once); PausedAt: partial sends paused since; TrialAt: when the try after the pause went;
// ProductMisses: a product's unproven checks in a row; ExcludedProducts: products sent whole for good; CheckJobId/CheckUntil:
// the job whose checked request is on its way and until when it holds that lease; LastFallback: the last read before a send
// that sent a product whole (shown only, nothing decides by it); Inconclusive: inconclusive results in a row since a check
// last held; PausedUntil: partial sends paused after PauseAfterInconclusive of them, until then (review of 3 Dec 2026).
public sealed record PttAvmPartialVariantState(int Verified = 0, int Unproven = 0, DateTimeOffset? PausedAt = null, DateTimeOffset? TrialAt = null,
    IReadOnlyDictionary<string, int>? ProductMisses = null, IReadOnlyList<string>? ExcludedProducts = null, int Streak = 0, Guid? CheckJobId = null, DateTimeOffset? CheckUntil = null,
    PttAvmPartialFallback? LastFallback = null, int Inconclusive = 0, DateTimeOffset? PausedUntil = null)
{
    private static readonly System.Text.Json.JsonSerializerOptions Options = new(System.Text.Json.JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    // The row's OpaqueCursor holds at most 4096 characters; the oldest exclusions give way first.
    private const int MaximumJson = 4000;

    public static PttAvmPartialVariantState Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return System.Text.Json.JsonSerializer.Deserialize<PttAvmPartialVariantState>(json, Options) ?? new(); }
        catch (System.Text.Json.JsonException) { return new(); }
    }

    public string ToJson()
    {
        var state = this;
        var json = System.Text.Json.JsonSerializer.Serialize(state, Options);
        while (json.Length > MaximumJson && state.ExcludedProducts is { Count: > 0 } excluded)
        {
            state = state with { ExcludedProducts = excluded.Skip(1).ToList() };
            json = System.Text.Json.JsonSerializer.Serialize(state, Options);
        }
        return json;
    }

    public bool Equals(PttAvmPartialVariantState? other) => other is not null && ToJson() == other.ToJson();
    public override int GetHashCode() => ToJson().GetHashCode(StringComparison.Ordinal);
}
