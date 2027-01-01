using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceHub.Infrastructure.Persistence;

// The record of a setting the platform administrator changes in a firm's panel (SupportSettings names them): one row in the firm's history,
// which only the Admin Paneli shows, under his name. It is written before the change, so none goes through without it, and told afterwards
// what the change was: the firm's settings read before and after. Nothing changed (the request was refused): the row goes again. Every read
// and write here is in a scope of the firm's own, whatever the request's context holds.
public sealed class SupportSettingChanges(IServiceScopeFactory scopes, TimeProvider timeProvider)
{
    private const int MaximumReason = 512;
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    private static readonly Dictionary<string, string> Flows = new(StringComparer.Ordinal)
    {
        ["ORDERS"] = "Sipariş Çekimi", ["ORDER_RECOVERY"] = "Sipariş Geçmişi Taraması", ["ORDER_LIFECYCLE"] = "Açık Sipariş Takibi", ["ORDER_RECONCILE_SHORT"] = "Güncel Sipariş Kontrolü",
        ["ORDER_RECONCILE_DAILY"] = "Geniş Sipariş Kontrolü", ["ORDER_INVOICE_RECONCILIATION"] = "Fatura Durumu Takibi", ["RETURNS"] = "İade Çekimi", ["RETURN_LIFECYCLE"] = "Açık İade Takibi",
        ["RETURN_RECONCILE_SHORT"] = "Güncel İade Kontrolü", ["RETURN_RECONCILE_DAILY"] = "Geniş İade Kontrolü", ["STOCK_RECONCILE_SHORT"] = "Bekleyen Stok ve Fiyat Gönderimi",
        [ListingVerificationPolicy.ResourceType] = "Yayın Kontrolü", [MarketplaceExternalWritePolicies.Price] = "Fiyat Gönderimleri", [MarketplaceExternalWritePolicies.Stock] = "Stok Gönderimleri",
        [MarketplaceExternalWritePolicies.Shipment] = "Kargo ve Etiket İşlemleri", [MarketplaceExternalWritePolicies.Return] = "İade Kararları", [MarketplaceExternalWritePolicies.Manual] = "Manuel Dış Yazmalar",
        ["REFERENCE_DATA"] = "Kategori ve Marka Listeleri", ["ORDER_CARGO_INFO"] = "Kargo Bilgisi Takibi", ["QUESTIONS"] = "Müşteri Soruları", ["FINANCE"] = "Cari Hesap ve Masraf Çekimi"
    };

    // What a setting holds: all of it, and the part a person reads (null: it is only told that it changed).
    internal readonly record struct Held(string Whole, string? Shown);

    // A change under way: the row that waits for its outcome, and what the settings were.
    public sealed class Change
    {
        internal Change(Guid tenantId, Guid? connectionId, long row, string label, string? store, bool always, IReadOnlyDictionary<string, Held> before) =>
            (TenantId, ConnectionId, Row, Label, Store, Always, Before) = (tenantId, connectionId, row, label, store, always, before);

        internal Guid TenantId { get; }
        internal Guid? ConnectionId { get; }
        internal long Row { get; }
        internal string Label { get; }
        internal string? Store { get; }
        internal bool Always { get; }
        internal IReadOnlyDictionary<string, Held> Before { get; }
    }

    // connectionId: the store whose setting it is, null for a setting of the whole firm. always: kept also when no setting changed (a test).
    public async Task<(SupportSettingStart Outcome, Change? Change)> BeginAsync(Guid tenantId, Guid userId, Guid? connectionId, string label, bool always, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        string? store = null;
        if (connectionId is { } id)
        {
            if (await StoreAsync(db, tenantId, id, cancellationToken) is not { } connection) return (SupportSettingStart.NotFound, null);
            // The invoice provider's connection is how the firm issues its invoices.
            if (!ActiveIntegrationScope.IsMarketplace(connection.PlatformCode)) return (SupportSettingStart.Closed, null);
            store = connection.DisplayName;
        }
        var before = await ReadAsync(db, tenantId, connectionId, cancellationToken);
        var row = new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = userId,
            Action = TenantLifecycleService.SupportSettingChangedAction,
            TargetType = nameof(Tenant),
            TargetId = tenantId.ToString("D"),
            Reason = Sentence(store, $"{label}, sonucu kaydedilemedi"),
            CorrelationId = correlationId,
            CreatedAt = timeProvider.GetUtcNow()
        };
        db.AuditLogs.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        return (SupportSettingStart.Begun, new Change(tenantId, connectionId, row.Id, label, store, always, before));
    }

    public async Task EndAsync(Change change, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(change.TenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var after = await ReadAsync(db, change.TenantId, change.ConnectionId, cancellationToken);
        var told = Changes(change.Before, after);
        var row = db.AuditLogs.Where(entry => entry.TenantId == change.TenantId && entry.Id == change.Row);
        if (told.Length == 0 && !change.Always) await row.ExecuteDeleteAsync(cancellationToken);
        else
        {
            var reason = Sentence(change.Store, told.Length == 0 ? $"{change.Label} yapıldı" : told);
            await row.ExecuteUpdateAsync(set => set.SetProperty(entry => entry.Reason, reason), cancellationToken);
        }
    }

    private static string Sentence(string? store, string what)
    {
        var text = store is null ? $"{what}." : $"{store}: {what}.";
        return text.Length <= MaximumReason ? text : text[..MaximumReason];
    }

    private static string Changes(IReadOnlyDictionary<string, Held> before, IReadOnlyDictionary<string, Held> after) =>
        string.Join("; ", after.Keys.Union(before.Keys).Select(name =>
        {
            var (had, has) = (before.TryGetValue(name, out var old) ? old : default, after.TryGetValue(name, out var now) ? now : default);
            return (had.Whole ?? string.Empty) == (has.Whole ?? string.Empty) ? null : had.Shown == has.Shown ? $"{name} değişti" : $"{name} {had.Shown ?? "boş"} → {has.Shown ?? "boş"}";
        }).Where(text => text is not null));

    private static Task<PlatformConnection?> StoreAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == tenantId && row.Id == connectionId && row.Status != ConnectionStatus.Deleted, cancellationToken);

    // The settings a change of this address can touch, by the name the panel gives them.
    private static async Task<IReadOnlyDictionary<string, Held>> ReadAsync(AppDbContext db, Guid tenantId, Guid? connectionId, CancellationToken cancellationToken)
    {
        var held = new Dictionary<string, Held>(StringComparer.Ordinal);
        void Say(string name, string? value) => held[name] = new(value ?? string.Empty, value);
        void Only(string name, string whole) => held[name] = new(whole, null);
        if (connectionId is not { } id)
        {
            foreach (var setting in await db.TenantSettings.AsNoTracking().Where(row => row.TenantId == tenantId && SettingNames.Keys.Contains(row.Key)).Select(row => new { row.Key, row.Version }).ToListAsync(cancellationToken))
                Only(SettingNames[setting.Key], setting.Version.ToString(CultureInfo.InvariantCulture));
            return held;
        }
        if (await StoreAsync(db, tenantId, id, cancellationToken) is not { } connection) return held;
        Say("Bağlantı Adı", connection.DisplayName);
        Say("Mağaza No", connection.ExternalStoreId);
        Say("Durum", connection.Status switch { ConnectionStatus.Active => "Aktif", ConnectionStatus.Verified => "Doğrulandı", ConnectionStatus.Draft => "Taslak", _ => "Pasif" });
        Say("Dış Yazma", Switch(ConnectionSettings.ExternalWritesEnabled(connection.SettingsJson)));
        Say("Fatura Oluşturma", Switch(MarketplaceInvoiceCreationPolicy.IsEnabled(connection.PlatformCode, connection.SettingsJson)));
        Say("Fatura Takibi", Switch(MarketplaceInvoiceTrackingPolicy.IsTracked(connection.PlatformCode, connection.SettingsJson)));
        if (connection.PlatformCode == PlatformCodes.N11)
        {
            var settings = MarketplaceConnectionService.ReadN11Settings(connection);
            Say("Hazırlık Günü", settings.N11PreparingDay.ToString(CultureInfo.InvariantCulture));
            Say("Kargo Şablonu", settings.N11ShipmentTemplate);
        }
        if (StoreOrderCosts.Read(connection.SettingsJson) is { } costs) Say("Sipariş Masrafları", StoreOrderCostsService.Text(costs));
        // Of the keys only that they are others now: a row's own number, never what it holds.
        var keys = await db.PlatformCredentials.AsNoTracking().Where(row => row.TenantId == tenantId && row.ConnectionId == id && row.RevokedAt == null).OrderBy(row => row.Id).Select(row => new { row.Id, row.Version }).ToListAsync(cancellationToken);
        Only("API Bilgileri", string.Join(',', keys.Select(row => $"{row.Id:N}.{row.Version}")));
        foreach (var flow in await db.ConnectionSyncPolicies.AsNoTracking().Where(row => row.TenantId == tenantId && row.ConnectionId == id).ToListAsync(cancellationToken))
            if (Flows.TryGetValue(flow.ResourceType, out var name))
                held[name] = new(JsonSerializer.Serialize(new { flow.Enabled, flow.IntervalSeconds, flow.OverlapSeconds, flow.JitterSeconds, flow.IdleBackoffEnabled, flow.IdleIntervalSeconds }),
                    !flow.Enabled ? "kapalı" : MarketplaceExternalWritePolicies.IsPermissionPolicy(flow.ResourceType) ? "açık" : $"açık ({Pace(flow.IntervalSeconds)})");
        if (await db.FullStockReconcileSchedules.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == tenantId && row.ConnectionId == id, cancellationToken) is { } nightly)
            held["Stok ve Fiyat Kontrolü"] = new(JsonSerializer.Serialize(new { nightly.Frequency, nightly.Hour, nightly.Minute, nightly.DayOfWeek, nightly.Mode, nightly.CycleMode }),
                nightly.Frequency == FullStockReconcilePolicy.Off ? "kapalı" : $"açık ({nightly.Hour:00}:{nightly.Minute:00})");
        if (await db.StoreCostFigures.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == tenantId && row.ConnectionId == id, cancellationToken) is { } figures)
        {
            Say("Komisyon", Number(figures.CommissionRate, "%{0:0.##}"));
            Say("Kargo", Number(figures.Cargo, "{0:0.##} ₺"));
            Say("Hizmet Bedeli", Number(figures.ServiceFee, "{0:0.##} ₺") ?? Number(figures.ServiceFeeRate, "%{0:0.##}"));
            Say("İade Kargosu", figures.PaysReturnCargo switch { true => "mağazada", false => "mağazada değil", _ => null });
        }
        return held;
    }

    // The settings documents of the firm that may be changed (SettingsEndpoints keeps them under these keys).
    private static readonly Dictionary<string, string> SettingNames = new(StringComparer.Ordinal) { ["appearance"] = "Görünüm", ["shipping-label"] = "Kargo Etiketi", ["shipping-label-templates"] = "Etiket Şablonları" };

    private static string Switch(bool on) => on ? "açık" : "kapalı";

    private static string Pace(int seconds) => seconds == 0 ? "anında" : seconds < 60 ? $"{seconds} sn" : seconds % 3600 == 0 ? $"{seconds / 3600} saat" : $"{seconds / 60} dk";

    private static string? Number(decimal? value, string format) => value is { } number ? string.Format(Turkish, format, number) : null;
}

public enum SupportSettingStart { Begun, NotFound, Closed }
