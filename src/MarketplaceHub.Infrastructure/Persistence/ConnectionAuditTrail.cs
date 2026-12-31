using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// A connection or a webhook subscription outlives the session that made it (G2): the audit log keeps who set it up. The line
// is written on the request's context and saved at once (with whatever else that context holds).
public sealed class ConnectionAuditTrail(AppDbContext db, TimeProvider timeProvider)
{
    // The store's own write switch, as the reason of a settings change names it.
    public const string ExternalWrites = "dış yazma";
    public const string SettingsChanged = "CONNECTION_SETTINGS_CHANGED";
    public const string CredentialChanged = "CONNECTION_CREDENTIAL_CHANGED";
    public const string Activated = "CONNECTION_ACTIVATED";
    public const string Deactivated = "CONNECTION_DEACTIVATED";
    private const int MaximumReason = 512;

    // L11-02: what a settings save changed, old → new, or empty when it changed nothing.
    public static string SettingChanges(ConnectionView before, ConnectionView after)
    {
        var changes = new List<string>();
        void Add(string setting, string? old, string? now)
        {
            if (!string.Equals(old, now, StringComparison.Ordinal)) changes.Add($"{setting} {old ?? "boş"} → {now ?? "boş"}");
        }
        static string Switch(bool on) => on ? "açık" : "kapalı";
        Add(ExternalWrites, Switch(before.ExternalWritesEnabled), Switch(after.ExternalWritesEnabled));
        Add("fatura oluşturma", Switch(before.InvoiceCreationEnabled), Switch(after.InvoiceCreationEnabled));
        Add("fatura takibi", Switch(before.InvoiceTrackingEnabled), Switch(after.InvoiceTrackingEnabled));
        Add("durum", before.Status, after.Status);
        Add("N11 hazırlık günü", before.N11PreparingDay?.ToString(CultureInfo.InvariantCulture), after.N11PreparingDay?.ToString(CultureInfo.InvariantCulture));
        Add("N11 kargo şablonu", before.N11ShipmentTemplate, after.N11ShipmentTemplate);
        Add("ad", before.DisplayName, after.DisplayName);
        if (changes.Count == 0) return string.Empty;
        var reason = $"{after.PlatformCode}: {string.Join("; ", changes)}.";
        return reason.Length <= MaximumReason ? reason : reason[..MaximumReason];
    }

    // userId null: the panel did it by itself.
    public async Task RecordAsync(Guid tenantId, Guid? userId, string action, Guid connectionId, string reason, string correlationId, CancellationToken cancellationToken)
    {
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = userId,
            Action = action,
            TargetType = "PlatformConnection",
            TargetId = connectionId.ToString("D"),
            Reason = reason,
            CorrelationId = correlationId,
            CreatedAt = timeProvider.GetUtcNow()
        });
        await db.SaveChangesAsync(cancellationToken);
    }
}
