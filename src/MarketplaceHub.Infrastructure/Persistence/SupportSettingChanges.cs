using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// The record of a setting the platform administrator changes in a firm's panel (SupportSettings names them): one row in the firm's history,
// which only the Admin Paneli shows, under his name. It is written as soon as the change is through and says what it was: the firm's settings
// read before and after. Nothing changed (the request was refused): no row, the history is only ever added to. Every read and write here is in
// a scope of the firm's own, whatever the request's context holds.
public sealed partial class SupportSettingChanges(IServiceScopeFactory scopes, TimeProvider timeProvider, ILogger<SupportSettingChanges> logger)
{
    private const int MaximumReason = 512;
    private const int Tries = 3;
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(5);
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    private static readonly Dictionary<string, string> Flows = new(StringComparer.Ordinal)
    {
        ["ORDERS"] = "Sipariş Çekimi",
        ["ORDER_RECOVERY"] = "Sipariş Geçmişi Taraması",
        ["ORDER_LIFECYCLE"] = "Açık Sipariş Takibi",
        ["ORDER_RECONCILE_SHORT"] = "Güncel Sipariş Kontrolü",
        ["ORDER_RECONCILE_DAILY"] = "Geniş Sipariş Kontrolü",
        ["ORDER_INVOICE_RECONCILIATION"] = "Fatura Durumu Takibi",
        ["RETURNS"] = "İade Çekimi",
        ["RETURN_LIFECYCLE"] = "Açık İade Takibi",
        ["RETURN_RECONCILE_SHORT"] = "Güncel İade Kontrolü",
        ["RETURN_RECONCILE_DAILY"] = "Geniş İade Kontrolü",
        ["STOCK_RECONCILE_SHORT"] = "Bekleyen Stok ve Fiyat Gönderimi",
        [ListingVerificationPolicy.ResourceType] = "Yayın Kontrolü",
        [MarketplaceExternalWritePolicies.Price] = "Fiyat Gönderimleri",
        [MarketplaceExternalWritePolicies.Stock] = "Stok Gönderimleri",
        [MarketplaceExternalWritePolicies.Shipment] = "Kargo ve Etiket İşlemleri",
        [MarketplaceExternalWritePolicies.Return] = "İade Kararları",
        [MarketplaceExternalWritePolicies.Manual] = "Manuel Dış Yazmalar",
        ["REFERENCE_DATA"] = "Kategori ve Marka Listeleri",
        ["ORDER_CARGO_INFO"] = "Kargo Bilgisi Takibi",
        ["QUESTIONS"] = "Müşteri Soruları",
        ["FINANCE"] = "Cari Hesap ve Masraf Çekimi"
    };

    // What a setting holds: all of it, and the part a person reads (null: it is only told that it changed).
    internal readonly record struct Held(string Whole, string? Shown);

    // A change under way: whose it is, and what the settings were.
    public sealed class Change
    {
        internal Change(Guid tenantId, Guid userId, Guid? connectionId, string label, string? store, bool always, string correlationId, IReadOnlyDictionary<string, Held> before) =>
            (TenantId, UserId, ConnectionId, Label, Store, Always, CorrelationId, Before) = (tenantId, userId, connectionId, label, store, always, correlationId, before);

        internal Guid TenantId { get; }
        internal Guid UserId { get; }
        internal Guid? ConnectionId { get; }
        internal string Label { get; }
        internal string? Store { get; }
        internal bool Always { get; }
        internal string CorrelationId { get; }
        internal IReadOnlyDictionary<string, Held> Before { get; }
    }

    // connectionId: the store whose setting it is, null for a setting of the whole firm. always: recorded also when no setting changed (a test).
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
        return (SupportSettingStart.Begun, new Change(tenantId, userId, connectionId, label, store, always, correlationId, await ReadAsync(db, tenantId, connectionId, cancellationToken)));
    }

    // The setting is saved by now, so a database fault here is tried again and then logged: it must not turn the answer into a failure.
    public async Task EndAsync(Change change, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= Tries; attempt++)
        {
            if (attempt > 1) await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), timeProvider, cancellationToken);
            var (recorded, _) = await SideRead.TryAsync("The firm's history of a support session", async token => { await RecordAsync(change, token); return true; }, logger, cancellationToken, onCallersContext: true, longest: Longest);
            if (recorded) return;
        }
        NotRecorded(logger, change.TenantId, change.UserId, change.ConnectionId, change.Label, change.CorrelationId);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A setting changed in a support session is missing from the firm's history: firm {TenantId}, by {UserId}, store {ConnectionId}, {Setting}, request {CorrelationId}.")]
    private static partial void NotRecorded(ILogger logger, Guid tenantId, Guid userId, Guid? connectionId, string setting, string correlationId);

    private async Task RecordAsync(Change change, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(change.TenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var told = Changes(change.Before, await ReadAsync(db, change.TenantId, change.ConnectionId, cancellationToken));
        if (told.Length == 0 && !change.Always) return;
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = change.TenantId,
            ActorUserId = change.UserId,
            Action = TenantLifecycleService.SupportSettingChangedAction,
            TargetType = nameof(Tenant),
            TargetId = change.TenantId.ToString("D"),
            Reason = Sentence(change.Store, told.Length == 0 ? $"{change.Label} yapıldı" : told),
            CorrelationId = change.CorrelationId,
            CreatedAt = timeProvider.GetUtcNow()
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    private static string Sentence(string? store, string what)
    {
        var text = store is null ? $"{what}." : $"{store}: {what}.";
        return text.Length <= MaximumReason ? text : $"{text[..(MaximumReason - 1)]}…";
    }

    private static string Changes(IReadOnlyDictionary<string, Held> before, IReadOnlyDictionary<string, Held> after) =>
        string.Join("; ", after.Keys.Union(before.Keys).Select(name =>
        {
            var (had, has) = (before.TryGetValue(name, out var old) ? old : default, after.TryGetValue(name, out var now) ? now : default);
            return (had.Whole ?? string.Empty) == (has.Whole ?? string.Empty) ? null : had.Shown == has.Shown ? $"{name} değişti" : $"{name} {had.Shown ?? "boş"} iken {has.Shown ?? "boş"} oldu";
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
        // A new store's automatic price and stock: switched before its first send they only change this, the rows below stay off until then.
        Say("Yeni Mağazanın Otomatik Fiyat ve Stok Gönderimi", connection.FirstSendState switch { FirstSendStates.Off => "kapalı", { } state when FirstSendStates.Waits(state) => "açık (ilk okumalardan sonra)", _ => "başladı" });
        // n11's own; a store of another marketplace has them as they are by default, before and after.
        var publishing = MarketplaceConnectionService.ReadN11Settings(connection);
        Say("Hazırlık Günü", publishing.N11PreparingDay.ToString(CultureInfo.InvariantCulture));
        Say("Kargo Şablonu", publishing.N11ShipmentTemplate);
        if (StoreOrderCosts.Read(connection.SettingsJson) is { } costs) Say("Sipariş Masrafları", StoreOrderCostsService.Text(costs));
        // Of the keys only that they are others now: a row's own number, never what it holds.
        var keys = await db.PlatformCredentials.AsNoTracking().Where(row => row.TenantId == tenantId && row.ConnectionId == id && row.RevokedAt == null).OrderBy(row => row.Id).Select(row => new { row.Id, row.Version }).ToListAsync(cancellationToken);
        Only("API Bilgileri", string.Join(',', keys.Select(row => $"{row.Id:N}.{row.Version}")));
        foreach (var flow in await db.ConnectionSyncPolicies.AsNoTracking().Where(row => row.TenantId == tenantId && row.ConnectionId == id).OrderBy(row => row.ResourceType).ToListAsync(cancellationToken))
            // One the panel no longer shows, or has no name for here yet, is told by its code.
            held[Flows.GetValueOrDefault(flow.ResourceType, flow.ResourceType)] = new(JsonSerializer.Serialize(new { flow.Enabled, flow.IntervalSeconds, flow.OverlapSeconds, flow.JitterSeconds, flow.IdleBackoffEnabled, flow.IdleIntervalSeconds }),
                    !flow.Enabled ? "kapalı" : MarketplaceExternalWritePolicies.IsPermissionPolicy(flow.ResourceType) ? "açık" : $"açık ({Pace(flow.IntervalSeconds)})");
        // No row is the same as off: the night's control does not run.
        var nightly = await db.FullStockReconcileSchedules.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == tenantId && row.ConnectionId == id, cancellationToken);
        held["Stok ve Fiyat Kontrolü"] = nightly is null || nightly.Frequency == FullStockReconcilePolicy.Off
            ? new("kapalı", "kapalı")
            : new(JsonSerializer.Serialize(new { nightly.Frequency, nightly.Hour, nightly.Minute, nightly.DayOfWeek, nightly.Mode, nightly.CycleMode }), $"açık ({nightly.Hour:00}:{nightly.Minute:00})");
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
