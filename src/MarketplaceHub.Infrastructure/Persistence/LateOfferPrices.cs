using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// Many missing offers opened at once (PanelPriceOffers.OpenMissingAsync) are a store's first automatic price and stock send: they go whole with
// its next full check. So the store is read first (a Pazaryeri Karşılaştırması, which writes nothing there): each offer keeps the price the store
// asks today as the last known one, which the send log shows as the previous price; a price far off it (FirstSendPolicy.FarOff) stops them all,
// and a variant whose price the read did not show is not opened by it. A few late ones, as a price typed today, open without a read, as they
// always did; a store that was ever read for its late offers is read for them too, at most once a day.
internal static class LateOfferPrices
{
    public const int ReadFirstAbove = FullStockReconcilePolicy.DefaultScheduledPriceChangeLimit;

    // How long a finished read is taken for today's prices, and how long a failed one is left alone.
    internal static readonly TimeSpan Fresh = TimeSpan.FromHours(24);
    internal static readonly TimeSpan Retry = TimeSpan.FromHours(6);

    public sealed record Price(decimal Sale, decimal? List);

    // The prices the last good read showed; a variant it did not show has none. Null: the offers wait for a read, queued, under way or failed.
    public static async Task<Dictionary<Guid, Price>?> ReadAsync(AppDbContext db, IConfiguration configuration, PlatformConnection connection, IReadOnlyCollection<Guid> variantIds, bool many,
        string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // A comparison whose job ended without closing it is a failed read, and would hold the connection's slot for ever.
        await FullStockReconcileNightly.Comparisons(db, configuration, now).CloseEndedRunsAsync(connection.TenantId, cancellationToken);
        var runs = await db.MarketplaceComparisonRuns.AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && x.Purpose == MarketplaceComparisonPurposes.OfferPrices && x.RowsPurgedAt == null)
            .OrderByDescending(x => x.CreatedAt).Take(10).Select(x => new { x.Id, x.Status, x.Error, x.CreatedAt }).ToListAsync(cancellationToken);
        var good = runs.Find(x => x is { Status: MarketplaceComparisonStatuses.Completed, Error: null });
        if (!many && runs.Count == 0) return [];
        if (good is null || good != runs[0] || now - good.CreatedAt >= Fresh)
        {
            var newest = runs.FirstOrDefault();
            var failed = newest is not null && newest != good && !MarketplaceComparisonStatuses.Open(newest.Status);
            if (failed)
                await NoticeAsync(db, connection, "unread", variantIds.Count, "Mağazanın bugünkü fiyatları okunamadı; panel 6 saatte bir yeniden dener.", now, cancellationToken);
            if (failed && now - newest!.CreatedAt < Retry) return null;
            await FullStockReconcileNightly.QueueReadAsync(db, connection.TenantId, connection, MarketplaceComparisonPurposes.OfferPrices, null, correlationId, now, cancellationToken);
            return null;
        }
        var prices = new Dictionary<Guid, Price>();
        var ids = variantIds.ToArray();
        var rows = await db.MarketplaceComparisonRows.AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId && x.RunId == good.Id && x.VariantId != null && ids.Contains(x.VariantId.Value) && x.Outcome != MarketplaceComparisonOutcomes.SecondListing)
            .Select(x => new { VariantId = x.VariantId!.Value, x.Cells }).ToListAsync(cancellationToken);
        foreach (var row in rows)
            if (Of(row.Cells, MarketplaceComparisonFields.SalePrice) is > 0 and { } sale) prices[row.VariantId] = new(sale, Of(row.Cells, MarketplaceComparisonFields.ListPrice));
        return prices;
    }

    public static Task FarOffNoticeAsync(AppDbContext db, PlatformConnection connection, int farOff, int waiting, DateTimeOffset now, CancellationToken cancellationToken) =>
        NoticeAsync(db, connection, "far-off", waiting, $"{TurkishNumber.Count(farOff)} varyantın panel fiyatı pazaryerindekinin yarısından az ya da iki katından fazla. Fiyatları düzeltin.", now, cancellationToken);

    public static Task NotShownNoticeAsync(AppDbContext db, PlatformConnection connection, int waiting, DateTimeOffset now, CancellationToken cancellationToken) =>
        NoticeAsync(db, connection, "not-shown", waiting, "Pazaryeri bu varyantların bugünkü fiyatını bildirmedi.", now, cancellationToken);

    // Once a week for each reason, however often the store is read or the pass runs.
    private static Task NoticeAsync(AppDbContext db, PlatformConnection connection, string reason, int waiting, string why, DateTimeOffset now, CancellationToken cancellationToken) =>
        ServerNotices.WriteAsync(db, new ServerNotices.Notice(connection.TenantId,
            $"{ReactivationCatchUpPolicy.KeyPrefix}late-offers:{connection.Id:N}:{reason}:{now.UtcTicks / TimeSpan.TicksPerDay / 7}", PanelNotificationSeverities.Warning, "CONNECTION",
            $"{connection.DisplayName}: eksik teklifler bekliyor",
            $"{TurkishNumber.Count(waiting)} varyantın teklifi kendiliğinden açılmadı, stoğu ve fiyatı gitmiyor. {why} Beklemeden açmak için Eksik Teklifleri Aç'a basın.",
            $"/integrations?baglanti={connection.Id}&sekme=yaz", "Bağlantıya Git", connection.PlatformCode, connection.DisplayName, At: now), ServerNotices.Repeat.Keep, cancellationToken);

    private static decimal? Of(string? cells, string field)
    {
        if (string.IsNullOrWhiteSpace(cells)) return null;
        try
        {
            var text = JsonSerializer.Deserialize<List<MarketplaceComparisonCell>>(cells, new JsonSerializerOptions(JsonSerializerDefaults.Web))?.FirstOrDefault(cell => cell.Field == field)?.Marketplace;
            return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
        }
        catch (JsonException) { return null; }
    }
}
