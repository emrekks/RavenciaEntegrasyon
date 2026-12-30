using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Alerts;

// L11-06: the addresses taken off the alert e-mail hear of it once, from the account that sent their alerts until now, so a change
// nobody expected does not silence the alarms unseen. Best effort: a failure never undoes or refuses the change.
public sealed class AlertRecipientNotice(IAlertEmailSender sender, ILogger<AlertRecipientNotice> logger)
{
    // The installation's own workspace keeps its alarm e-mail in the Admin Paneli, every other firm in Sistem Ayarları.
    public static string Message(string workspace, string actor, bool installation)
    {
        var check = installation ? "Admin Paneli › Sunucu › Alarm E-postası sayfasını" : "Sistem Ayarları › Alarm Bildirimleri'ni";
        return $"Bu adres alarm alıcılarından çıkarıldı ({actor}); artık alarm e-postası almayacak. Bu değişikliği sen yapmadıysan {check} hemen denetle. Çalışma alanı: {workspace}";
    }

    public async Task SendAsync(AlertEmailCredentials? before, IReadOnlyList<string> recipients, string workspace, string actor, bool installation)
    {
        if (before is null || before.Recipients.Except(recipients, StringComparer.Ordinal).ToList() is not { Count: > 0 } removed) return;
        try
        {
            await sender.SendAsync(before with { Recipients = removed }, Message(workspace, actor, installation), CancellationToken.None);
        }
        catch (AlertEmailException exception)
        {
            logger.LogWarning(exception, "The removed alert recipients could not be told of the change");
        }
    }
}
