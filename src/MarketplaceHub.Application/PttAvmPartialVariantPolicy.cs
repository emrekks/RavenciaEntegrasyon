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
//   size values with no stock of their own), so the check is the product's stock against the panel's family total and the
//   entry list against the one before;
// - an entry gone, or a product stock other than the family total where PTT AVM held the panel's stock before, means
//   partial sends are not safe: the family goes whole at once and the connection never sends partially again (the mark
//   is data on the connection's state row, not a setting);
// - a read that fails, or a product stock that did not match the panel before the send, proves nothing: the family goes
//   whole at once and the mark is left alone.
// The first 20 sends that check out are each checked; after that every 50th.
public static class PttAvmPartialVariantPolicy
{
    // The connection's state row (integration.sync_cursors): OpaqueCursor holds the counters (PttAvmPartialVariantState),
    // LastErrorAt the time partial sends were found unsafe (never cleared by the worker) and LastError why.
    public const string StateResource = "PTTAVM_PARTIAL_VARIANT_STATE";
    public const string UnsafeCode = "PTTAVM_PARTIAL_VARIANT_UNSAFE";
    public const string UnverifiedCode = "PTTAVM_PARTIAL_VARIANT_UNVERIFIED";
    public const int CheckEachUntil = 20;
    public const int CheckEvery = 50;

    // Whether the next partial send is checked: each of the first 20 that check out, then every 50th.
    public static bool CheckDue(PttAvmPartialVariantState state) => state.Verified < CheckEachUntil || state.SinceCheck + 1 >= CheckEvery;

    public static (PttAvmPartialVerdict Verdict, string Reason) Judge(PttAvmPartialProduct product, PttAvmProductStockRead? before, PttAvmProductStockRead? after)
    {
        if (before is null || after is null) return (PttAvmPartialVerdict.Unreadable, $"PttAVM'de {product.ProductCode} ürünü gönderimden önce veya sonra okunamadı.");
        var gone = before.Entries.Except(after.Entries, StringComparer.OrdinalIgnoreCase).ToList();
        if (gone.Count > 0)
            return (PttAvmPartialVerdict.Unsafe, $"PttAVM'de {product.ProductCode} ürününün {gone.Count} varyant kaydı yalnız değişen varyantlar gönderildikten sonra listeden düştü.");
        if (before.Quantity is not { } previous || after.Quantity is not { } now)
            return (PttAvmPartialVerdict.Unreadable, $"PttAVM {product.ProductCode} ürününün stoğunu bildirmedi.");
        // PTT AVM held the panel's stock before the send: the family total as it was last sent, or (a sale PTT AVM counted
        // itself) the total being sent now. Anything else is a difference the panel cannot explain, and the check proves nothing.
        if (previous != product.FamilyQuantity && previous != product.PreviousFamilyQuantity)
            return (PttAvmPartialVerdict.Inconclusive, $"PttAVM'de {product.ProductCode} ürününün stoğu gönderimden önce {previous:0} idi; panelin toplamı {product.PreviousFamilyQuantity?.ToString("0", System.Globalization.CultureInfo.InvariantCulture) ?? "bilinmiyor"} / {product.FamilyQuantity:0}. Karşılaştırma yapılamadı.");
        if (now == product.FamilyQuantity) return (PttAvmPartialVerdict.Verified, $"PttAVM'de {product.ProductCode} ürününün stoğu tüm varyantların toplamı ({now:0}).");
        return (PttAvmPartialVerdict.Unsafe, $"PttAVM'de {product.ProductCode} ürününün stoğu yalnız değişen varyantlar gönderildikten sonra {now:0} oldu; tüm varyantların toplamı {product.FamilyQuantity:0}, gönderilen varyantlarınki {product.SentQuantity:0}.");
    }
}

public enum PttAvmPartialVerdict { Verified, Unsafe, Inconclusive, Unreadable }

// One PTT AVM product an automatic send carried with only the variants whose stock changed. FamilyQuantity: the stock of
// every variant of the family the panel knows, as PTT AVM should hold it after the send; PreviousFamilyQuantity: the same
// total as it was last sent (null when a variant has none); SentQuantity: the variants carried.
public sealed record PttAvmPartialProduct(string ProductCode, IReadOnlyList<Guid> SentVariantIds, int SentQuantity, int FamilyQuantity, int? PreviousFamilyQuantity);

// The check of one send: the product checked and what PTT AVM held before (null: that read failed).
public sealed record PttAvmPartialCheck(string ProductCode, PttAvmProductStockRead? Before);

// A PTT AVM product's own stock and the ids of the variant entries listed for it.
public sealed record PttAvmProductStockRead(decimal? Quantity, IReadOnlyList<string> Entries);

public interface IPttAvmProductStockPort
{
    Task<AdapterResult<PttAvmProductStockRead>> ReadProductStockAsync(AdapterContext context, string productBarcode, CancellationToken cancellationToken);
}

public sealed record PttAvmPartialVariantState(int Verified = 0, int SinceCheck = 0)
{
    private static readonly System.Text.Json.JsonSerializerOptions Options = new(System.Text.Json.JsonSerializerDefaults.Web);

    public static PttAvmPartialVariantState Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return System.Text.Json.JsonSerializer.Deserialize<PttAvmPartialVariantState>(json, Options) ?? new(); }
        catch (System.Text.Json.JsonException) { return new(); }
    }

    public string ToJson() => System.Text.Json.JsonSerializer.Serialize(this, Options);
}
