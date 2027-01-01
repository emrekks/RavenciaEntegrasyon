using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Sipariş Masrafları of an own store's connection window: what an order costs the shop, read by every report (StoreOrderCosts). The
// installation's own shop sees the figures it is costed at until it saves its own; another shop that saved none sees empty fields.
public sealed class StoreOrderCostsService(AppDbContext db, ConnectionAuditTrail audit, ReportCache? reports = null)
{
    public const string Changed = "CONNECTION_ORDER_COSTS_CHANGED";
    private const decimal MaximumAmount = 100_000m;
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    public async Task<ServiceResult<StoreOrderCostsView>> GetAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var connection = await ShopAsync(db.PlatformConnections.AsNoTracking(), tenantId, connectionId, cancellationToken);
        return connection is null ? MarketplaceConnectionService.NotFound<StoreOrderCostsView>() : ServiceResult<StoreOrderCostsView>.Ok(await ViewAsync(connection, cancellationToken));
    }

    public async Task<ServiceResult<StoreOrderCostsView>> SaveAsync(Guid tenantId, Guid userId, Guid connectionId, long expectedVersion, StoreOrderCostsCommand command, string correlationId,
        CancellationToken cancellationToken)
    {
        if (Refusal(command) is { } refused) return MarketplaceConnectionService.Invalid<StoreOrderCostsView>(refused.Field, refused.Message);
        var connection = await ShopAsync(db.PlatformConnections, tenantId, connectionId, cancellationToken);
        if (connection is null) return MarketplaceConnectionService.NotFound<StoreOrderCostsView>();
        if (connection.Version != expectedVersion) return MarketplaceConnectionService.Precondition<StoreOrderCostsView>(connection.Version);
        var costs = new StoreOrderCosts(command.Cargo!.Value, command.CardPercent!.Value, command.CardFixed!.Value, command.PlatformPercent!.Value, command.PaysReturnCargo);
        if (StoreOrderCosts.Read(connection.SettingsJson) == costs) return ServiceResult<StoreOrderCostsView>.Ok(await ViewAsync(connection, cancellationToken));
        connection.SettingsJson = JsonSerializer.Serialize(MarketplaceConnectionService.ReadShopifySettings(connection) with { OrderCosts = JsonSerializer.SerializeToElement(costs) });
        connection.BumpVersion();
        await audit.RecordAsync(tenantId, userId, Changed, connectionId, $"{connection.PlatformCode}: sipariş masrafları {Text(costs)}.", correlationId, cancellationToken);
        reports?.Forget(tenantId);
        return ServiceResult<StoreOrderCostsView>.Ok(await ViewAsync(connection, cancellationToken));
    }

    private static async Task<PlatformConnection?> ShopAsync(IQueryable<PlatformConnection> connections, Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var connection = await connections.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.Status != "DELETED", cancellationToken);
        return PlatformProfile.TryOf(connection?.PlatformCode)?.ShopEntersOrderCosts == true ? connection : null;
    }

    private async Task<StoreOrderCostsView> ViewAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        var saved = StoreOrderCosts.Read(connection.SettingsJson);
        var costs = saved ?? (await HostWorkspace.IsHostAsync(db, connection.TenantId, cancellationToken) ? StoreOrderCosts.Host : null);
        return new(costs?.Cargo, costs?.CardPercent, costs?.CardFixed, costs?.PlatformPercent, costs?.PaysReturnCargo ?? true, saved is not null, connection.Version);
    }

    private static (string Field, string Message)? Refusal(StoreOrderCostsCommand command)
    {
        static bool Amount(decimal? value) => value is >= 0m and <= MaximumAmount && decimal.Round(value.Value, 2) == value;
        static bool Percent(decimal? value) => value is >= 0m and < 100m && decimal.Round(value.Value, 2) == value;
        if (!Amount(command.Cargo)) return ("cargo", "Sipariş başına kargoyu ₺ olarak girin; ödemiyorsanız 0 yazın.");
        if (!Percent(command.CardPercent)) return ("cardPercent", "Kart kesintisi yüzdesini 0 ile 100 arasında girin; kesinti yoksa 0 yazın.");
        if (!Amount(command.CardFixed)) return ("cardFixed", "Kart işlem ücretini ₺ olarak girin; yoksa 0 yazın.");
        if (!Percent(command.PlatformPercent)) return ("platformPercent", "Shopify kesintisi yüzdesini 0 ile 100 arasında girin; kesinti yoksa 0 yazın.");
        return command.CardPercent + command.PlatformPercent >= 100m ? ("platformPercent", "Kart ve Shopify kesintisinin toplamı %100’den küçük olmalı.") : null;
    }

    internal static string Text(StoreOrderCosts costs) => string.Create(Turkish,
        $"kargo {costs.Cargo:0.##} ₺, kart %{costs.CardPercent:0.##} + {costs.CardFixed:0.##} ₺, Shopify %{costs.PlatformPercent:0.##}, iade kargosu {(costs.PaysReturnCargo ? "mağazada" : "müşteride")}");
}
