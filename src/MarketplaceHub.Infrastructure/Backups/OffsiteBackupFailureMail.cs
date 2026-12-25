namespace MarketplaceHub.Infrastructure.Backups;

// The alert e-mail of a Drive copy that stopped. The reason is the text the settings page shows, written there in the polite form;
// the e-mails address the owner as "sen", so its known instructions are turned here. Any other text goes as it is.
public static class OffsiteBackupFailureMail
{
    private static readonly (string Polite, string Mail)[] Instructions =
    [
        ("yeniden bağlanın", "yeniden bağlan"),
        ("kontrol edin", "kontrol et"),
        ("yer açın", "yer aç"),
        ("süresini kısaltın", "süresini kısalt"),
        ("yeniden seçin", "yeniden seç"),
        ("seçeneğini kullanın", "seçeneğini kullan"),
        ("yeniden deneyin", "yeniden dene")
    ];

    public static string Text(string reason) =>
        $"Ravencia: Google Drive yedeği durdu — {Instructions.Aggregate(reason, (text, pair) => text.Replace(pair.Polite, pair.Mail, StringComparison.Ordinal))} Ayarı: Sistem Ayarları › Google Drive Yedeği.";
}
