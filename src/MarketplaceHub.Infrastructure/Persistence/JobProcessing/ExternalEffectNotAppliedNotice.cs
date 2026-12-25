using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The bell's notice for an action whose answer was unclear and whose check then found it not applied: the check itself ends
// well, so no job alert tells it. Once per action; a decision of a bulk run is told by the run's own end notice.
internal static class ExternalEffectNotAppliedNotice
{
    public const string KeyPrefix = JobFailureAlertPolicy.KeyPrefix + "effect:";
    public const string Title = "İşlem Uygulanmamış Görünüyor";

    public static string What(string? action) => action switch
    {
        "PICKING" => "Siparişi işleme alma isteği",
        "CHANGE_CARGO_PROVIDER" => "Kargo firması değişikliği",
        "CREATE_PACKAGE" => "Paket oluşturma isteği",
        "RETURN_APPROVE" => "İade onayı",
        "RETURN_REJECT" => "İade reddi",
        _ => "Gönderilen işlem"
    };

    public static string Message(string? action) =>
        $"{What(action)} yanıtsız kalmıştı; pazaryerinden yapılan okumada uygulanmamış görünüyor. Panelden yeniden deneyebilirsiniz.";

    public static Task RaiseAsync(AppDbContext db, ExternalEffectRecord effect, DateTimeOffset now, CancellationToken cancellationToken) =>
        WriteAsync(db, effect, Title, Message(effect.Action), now, cancellationToken);

    // The one notice of an action whose check ended without "applied" (ExternalEffectUnresolvedNotice too): a warning, so it
    // never goes to a phone (PushKinds.Qualifies).
    internal static async Task WriteAsync(AppDbContext db, ExternalEffectRecord effect, string title, string message, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (effect.IdempotencyKey.StartsWith("return-bulk:", StringComparison.Ordinal)) return;
        var connection = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == effect.TenantId && x.Id == effect.ConnectionId)
            .Select(x => new { x.PlatformCode, x.DisplayName }).SingleOrDefaultAsync(cancellationToken);
        await ServerNotices.WriteAsync(db, new ServerNotices.Notice(effect.TenantId, $"{KeyPrefix}{effect.Id:N}", PanelNotificationSeverities.Warning, JobFailureAlertPolicy.Category,
            title, message, OperationalIssueAlerts.ProblemsHref, "Sorunlara Git", connection?.PlatformCode.ToUpperInvariant(), connection?.DisplayName, At: now),
            ServerNotices.Repeat.Keep, cancellationToken);
    }
}
