using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// Many missing offers opened at once (PanelPriceOffers.OpenMissingAsync) are a store's first automatic price and stock send: they go whole with
// its next full check. So the store is read first (a Pazaryeri Karşılaştırması, which writes nothing there): each offer keeps the price the store
// asks today as the last known one, which the send log shows as the previous price, and a price far off it (FirstSendPolicy.FarOff) stops them
// all and tells the owner. A few late ones, as a price typed today, open without a read, as they always did.
internal static class LateOfferPrices
{
    public const int ReadFirstAbove = FullStockReconcilePolicy.DefaultScheduledPriceChangeLimit;

    // How long a finished read is taken for today's prices, and how long a failed one is left alone.
    internal static readonly TimeSpan Fresh = TimeSpan.FromHours(12);
    internal static readonly TimeSpan Retry = TimeSpan.FromHours(6);

    public sealed record Price(decimal Sale, decimal? List);

    // The prices read; a variant the store did not show has none. Null: not read yet, a read is queued or under way.
    public static async Task<(Guid RunId, Dictionary<Guid, Price> Prices)?> ReadAsync(AppDbContext db, IConfiguration configuration, PlatformConnection connection, IReadOnlyCollection<Guid> variantIds,
        string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var newest = await db.MarketplaceComparisonRuns.AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && x.Purpose == null && x.Scope == MarketplaceComparisonPolicy.ScopeAll && x.RowsPurgedAt == null)
            .OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        var read = newest is { Status: MarketplaceComparisonStatuses.Completed, Error: null } && newest.Fields.Split(',').Contains(MarketplaceComparisonFields.SalePrice);
        if (newest is null || MarketplaceComparisonStatuses.Open(newest.Status) || now - newest.CreatedAt >= (read ? Fresh : Retry))
        {
            // A comparison whose job ended without closing it would hold the connection's slot for ever.
            await FullStockReconcileNightly.Comparisons(db, configuration, now).CloseEndedRunsAsync(connection.TenantId, cancellationToken);
            await FullStockReconcileNightly.QueueReadAsync(db, connection.TenantId, connection, null, null, correlationId, now, cancellationToken);
            return null;
        }
        if (!read) return null;
        var ids = variantIds.ToArray();
        var rows = await db.MarketplaceComparisonRows.AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId && x.RunId == newest.Id && x.VariantId != null && ids.Contains(x.VariantId.Value) && x.Outcome != MarketplaceComparisonOutcomes.SecondListing)
            .Select(x => new { VariantId = x.VariantId!.Value, x.Cells }).ToListAsync(cancellationToken);
        var prices = new Dictionary<Guid, Price>();
        foreach (var row in rows)
            if (Of(row.Cells, MarketplaceComparisonFields.SalePrice) is > 0 and { } sale) prices[row.VariantId] = new(sale, Of(row.Cells, MarketplaceComparisonFields.ListPrice));
        return (newest.Id, prices);
    }

    // Once per read: the next one asks again.
    public static Task NoticeAsync(AppDbContext db, PlatformConnection connection, Guid runId, int farOff, int waiting, DateTimeOffset now, CancellationToken cancellationToken) =>
        ServerNotices.WriteAsync(db, new ServerNotices.Notice(connection.TenantId, $"{ReactivationCatchUpPolicy.KeyPrefix}late-offers:{runId:N}", PanelNotificationSeverities.Warning, "CONNECTION",
            $"{connection.DisplayName}: eksik teklifler onayınızı bekliyor",
            $"{TurkishNumber.Count(farOff)} varyantın panel fiyatı pazaryerindekinin yarısından az ya da iki katından fazla; bu yüzden {TurkishNumber.Count(waiting)} varyantın teklifi kendiliğinden açılmadı. "
                + "Fiyatları düzeltin ya da Eksik Teklifleri Aç'a basın.",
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
