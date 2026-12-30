using System.Text.Json;
using System.Text.Json.Serialization;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceHub.Infrastructure.Persistence;

// How whoever runs the installation is reached: one optional line, written in Admin Paneli, shown with every text that sends a person to them.
// It is public by design, since the sign-in screen shows it to anybody. One for the whole installation, so it stands in the settings of the
// installation's own workspace, as the server's alert e-mail does; without the marker that names it (HostWorkspace) there is none.
public sealed class PlatformContact(AppDbContext db, IServiceScopeFactory scopes, TimeProvider timeProvider)
{
    public const string SettingKey = "platform-contact";
    public const int MaxLength = 120;

    private sealed class Stored
    {
        [JsonPropertyName("text")] public string? Text { get; set; }
    }

    public async Task<PlatformContactView> GetAsync(CancellationToken cancellationToken) => View(await RowAsync(db, cancellationToken));

    // Null: none is written, and the texts read as they do without it.
    internal static async Task<string?> TextAsync(AppDbContext db, CancellationToken cancellationToken) => View(await RowAsync(db, cancellationToken)).Text;

    internal static string After(string text, string? contact) => contact is null ? text : $"{text} İletişim: {contact}";

    // Over the version that was read; 0: none was written yet. An empty text takes the contact away.
    public async Task<PlatformContactOutcome> SaveAsync(string text, long version, Guid actorUserId, string correlationId, CancellationToken cancellationToken)
    {
        if (await HostWorkspace.FindAsync(db, cancellationToken) is not { } host) return PlatformContactOutcome.NoHost;
        await using var scope = scopes.CreateTenantScope(host);
        var (hostDb, settings) = (scope.ServiceProvider.GetRequiredService<AppDbContext>(), scope.ServiceProvider.GetRequiredService<TenantSettingStore>());
        var setting = await settings.FindForWriteAsync(host, SettingKey, cancellationToken);
        if ((setting?.Version ?? 0) != version) return PlatformContactOutcome.Stale;
        var before = View(setting).Text ?? string.Empty;
        if (before == text) return PlatformContactOutcome.Done;
        settings.Put(setting, host, SettingKey, JsonSerializer.Serialize(new Stored { Text = text }));
        hostDb.AuditLogs.Add(new AuditLog
        {
            TenantId = host,
            ActorUserId = actorUserId,
            Action = TenantLifecycleService.ContactChangedAction,
            TargetType = nameof(Tenant),
            TargetId = host.ToString("D"),
            Reason = $"{Shown(before)} -> {Shown(text)}",
            CorrelationId = correlationId,
            CreatedAt = timeProvider.GetUtcNow()
        });
        return await settings.TrySaveAsync(cancellationToken) ? PlatformContactOutcome.Done : PlatformContactOutcome.Stale;
    }

    private static string Shown(string text) => text.Length == 0 ? "(boş)" : text;

    private static async Task<TenantSetting?> RowAsync(AppDbContext db, CancellationToken cancellationToken) =>
        await HostWorkspace.FindAsync(db, cancellationToken) is { } host
            ? await db.TenantSettings.AcrossTenants("TenantSetting@PlatformContact.RowAsync").AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == host && row.Key == SettingKey, cancellationToken) : null;

    private static PlatformContactView View(TenantSetting? setting)
    {
        string? text = null;
        try { text = setting is null ? null : JsonSerializer.Deserialize<Stored>(setting.ValueJson)?.Text; }
        catch (JsonException) { }
        return new(string.IsNullOrWhiteSpace(text) ? null : text, setting?.Version ?? 0);
    }
}

public enum PlatformContactOutcome { Done, Stale, NoHost }
public sealed record PlatformContactView(string? Text, long Version);
