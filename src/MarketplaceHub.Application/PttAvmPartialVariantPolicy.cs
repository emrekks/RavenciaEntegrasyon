namespace MarketplaceHub.Application;

// Owner, 2 Dec 2026: "PTT AVM'de hepsi gidiyor ... sadece stoğu azalan ürünü gönderebiliyorsa o da öyle çalışsın." PTT AVM's
// Fiyat Stok Güncelle asks for the variants that need an update only ("yalnızca güncellenmesi gereken varyant
// gönderilmelidir"; "Hiçbir varyant gönderilmezse, ürünün hiçbir varyantı silinmeyecektir!") and for the fields that
// changed only. It also says "Varyantların toplam stoğu ana ürünün stoğu olarak ayarlanacaktır", which leaves open whether
// a request naming some variants sets the product's stock to the sum of those or of all of them. So an automatic stock send
// whose prices PTT AVM already holds carries just the variants whose stock changed, without any price, and the first sends
// check themselves on PTT AVM:
// - before the send the product's stock (StokKontrolListesi Miktar) and its variant entries (GetProductsWithVariants) are
//   read, after it again. A variant's own stock cannot be read (live, 2 Dec 2026: the entries are the model's colour and
//   size values with no stock of their own), so the check is at product level: the product's stock against the panel's
//   family total (where PTT AVM held the panel's stock before), else its change against the change sent (where PTT AVM
//   last confirmed the sent variants' stock), and the entry list against the one before;
// - an entry gone, or a product stock that only the zeroing of the variants not sent explains, means partial sends are not
//   safe: the family goes whole at once and the connection never sends partially again (the mark is data on the
//   connection's state row, not a setting);
// - a read that fails, or a stock change the panel cannot explain, proves nothing: the family goes whole at once. Review of
//   2 Dec 2026: three such checks in a row (of different products) pause partial sends for the connection (everything goes
//   whole, as before) and one try is made again after seven days; a check that holds ends the streak and the pause. A
//   product unproven twice in a row, or one the product list does not hold, is sent whole from then on.
// The first 20 sends that check out are each checked; after that every 50th.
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
    public const int CheckEachUntil = 20;
    public const int CheckEvery = 50;
    public const int PauseAfterUnproven = 3;
    public const int ProductUnprovenLimit = 2;
    public static readonly TimeSpan PauseFor = TimeSpan.FromDays(7);
    // A try after the pause whose answer never came (its lines were not applied) lets another try go a day later.
    public static readonly TimeSpan TrialTimeout = TimeSpan.FromDays(1);

    // Whether the connection may send partially now: not paused, or paused for a week with no try on its way.
    public static bool PartialAllowed(PttAvmPartialVariantState state, DateTimeOffset now) =>
        state.PausedAt is not { } paused
        || now - paused >= PauseFor && (state.TrialAt is not { } trial || trial < paused || now - trial >= TrialTimeout);

    public static bool InTrial(PttAvmPartialVariantState state, DateTimeOffset now) => state.PausedAt is not null && PartialAllowed(state, now);

    public static bool ProductAllowed(PttAvmPartialVariantState state, string productCode) =>
        !(state.ExcludedProducts ?? []).Contains(productCode, StringComparer.OrdinalIgnoreCase);

    // Whether the next partial send is checked: each of the first 20 that check out, then every 50th, and the try after a pause.
    public static bool CheckDue(PttAvmPartialVariantState state, DateTimeOffset? now = null) =>
        state.Verified < CheckEachUntil || state.SinceCheck + 1 >= CheckEvery || now is { } at && InTrial(state, at);

    // A check that held: the streak, the pause and the product's own misses end.
    public static PttAvmPartialVariantState AfterVerified(PttAvmPartialVariantState state, string productCode) =>
        state with { Verified = state.Verified + 1, SinceCheck = 0, Unproven = 0, PausedAt = null, TrialAt = null, ProductMisses = Without(state.ProductMisses, productCode) };

    // A check that proved nothing. A product counts once towards the connection's streak; its second miss in a row takes it
    // off the partial path. Paused: true when this check started the pause (the one that raises the notice).
    public static (PttAvmPartialVariantState State, bool Paused) AfterUnproven(PttAvmPartialVariantState state, string productCode, DateTimeOffset now)
    {
        var misses = state.ProductMisses?.FirstOrDefault(x => string.Equals(x.Key, productCode, StringComparison.OrdinalIgnoreCase)).Value ?? 0;
        var next = misses + 1 >= ProductUnprovenLimit
            ? Exclude(state with { ProductMisses = Without(state.ProductMisses, productCode) }, productCode)
            : state with { ProductMisses = With(state.ProductMisses, productCode, misses + 1) };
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

    public static (PttAvmPartialVerdict Verdict, string Reason) Judge(PttAvmPartialProduct product, PttAvmProductStockRead? before, PttAvmProductStockRead? after)
    {
        if (before is null || after is null) return (PttAvmPartialVerdict.Unreadable, $"PttAVM'de {product.ProductCode} ürünü gönderimden önce veya sonra okunamadı.");
        var gone = before.Entries.Except(after.Entries, StringComparer.OrdinalIgnoreCase).ToList();
        if (gone.Count > 0)
            return (PttAvmPartialVerdict.Unsafe, $"PttAVM'de {product.ProductCode} ürününün {gone.Count} varyant kaydı yalnız değişen varyantlar gönderildikten sonra listeden düştü.");
        if (before.Quantity is not { } previous || after.Quantity is not { } now)
            return (PttAvmPartialVerdict.Unreadable, $"PttAVM {product.ProductCode} ürününün stoğunu bildirmedi.");
        // PTT AVM held the panel's stock before the send: the family total as it was last sent, or (a sale PTT AVM counted
        // itself) the total being sent now. Then the product's stock must be the family total afterwards.
        if (previous == product.FamilyQuantity || previous == product.PreviousFamilyQuantity)
            return now == product.FamilyQuantity
                ? (PttAvmPartialVerdict.Verified, $"PttAVM'de {product.ProductCode} ürününün stoğu tüm varyantların toplamı ({now:0}).")
                : (PttAvmPartialVerdict.Unsafe, $"PttAVM'de {product.ProductCode} ürününün stoğu yalnız değişen varyantlar gönderildikten sonra {now:0} oldu; tüm varyantların toplamı {product.FamilyQuantity:0}, gönderilen varyantlarınki {product.SentQuantity:0}.");
        // Otherwise (the stock also changes outside the panel) the product's stock must have moved exactly as the sent variants
        // did against what PTT AVM last confirmed for them.
        if (product.SentPreviousQuantity is { } sentBefore)
        {
            var expected = product.SentQuantity - sentBefore;
            if (now - previous == expected)
                return (PttAvmPartialVerdict.Verified, $"PttAVM'de {product.ProductCode} ürününün stoğu gönderilen değişiklik kadar değişti ({previous:0} → {now:0}).");
            if (now == product.SentQuantity && now != previous && product.FamilyQuantity > product.SentQuantity)
                return (PttAvmPartialVerdict.Unsafe, $"PttAVM'de {product.ProductCode} ürününün stoğu yalnız değişen varyantlar gönderildikten sonra gönderilen varyantların adedine ({now:0}) indi; gönderilmeyen varyantlar sıfırlanmış görünüyor.");
        }
        return (PttAvmPartialVerdict.Inconclusive, $"PttAVM'de {product.ProductCode} ürününün stoğu gönderimden önce {previous:0}, sonra {now:0}; panelin toplamı {product.FamilyQuantity:0}, gönderilen değişiklik {product.SentQuantity - (product.SentPreviousQuantity ?? product.SentQuantity):0}. Karşılaştırma yapılamadı.");
    }
}

public enum PttAvmPartialVerdict { Verified, Unsafe, Inconclusive, Unreadable }

// One PTT AVM product an automatic send carried with only the variants whose stock changed. FamilyQuantity: the stock of
// every variant of the family the panel knows, as PTT AVM should hold it after the send; PreviousFamilyQuantity: the same
// total as it was last sent (null when a variant has none); SentQuantity: the variants carried; SentPreviousQuantity: what
// PTT AVM last confirmed for those (null when one has none).
public sealed record PttAvmPartialProduct(string ProductCode, IReadOnlyList<Guid> SentVariantIds, int SentQuantity, int FamilyQuantity, int? PreviousFamilyQuantity, int? SentPreviousQuantity = null);

// The check of one send: the product checked and what PTT AVM held before (null: that read failed).
public sealed record PttAvmPartialCheck(string ProductCode, PttAvmProductStockRead? Before);

// A PTT AVM product's own stock and the ids of the variant entries listed for it.
public sealed record PttAvmProductStockRead(decimal? Quantity, IReadOnlyList<string> Entries);

public interface IPttAvmProductStockPort
{
    Task<AdapterResult<PttAvmProductStockRead>> ReadProductStockAsync(AdapterContext context, string productBarcode, CancellationToken cancellationToken);
}

// Unproven: checks in a row that proved nothing (each product once); PausedAt: partial sends paused since; TrialAt: when the
// try after the pause went; ProductMisses: a product's unproven checks in a row; ExcludedProducts: products sent whole for good.
public sealed record PttAvmPartialVariantState(int Verified = 0, int SinceCheck = 0, int Unproven = 0, DateTimeOffset? PausedAt = null, DateTimeOffset? TrialAt = null,
    IReadOnlyDictionary<string, int>? ProductMisses = null, IReadOnlyList<string>? ExcludedProducts = null)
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
