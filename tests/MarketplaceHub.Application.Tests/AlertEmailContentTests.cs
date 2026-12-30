using System.Text;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Infrastructure.Alerts;
using MarketplaceHub.Infrastructure.Backups;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The two forms of an alert e-mail (text and HTML) and the logo inside it. The host's script writes the same message; its side is
// tests/ops/test-send-alert.sh.
public sealed class AlertEmailContentTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 21, 5, 0, TimeSpan.Zero);

    private static string Build(string message, byte[]? logo) =>
        AlertEmailRules.BuildMessage("ornek.alarm@gmail.com", ["owner@example.com"], message, Now, "panel", logo);

    // The decoded content of the first part of that type.
    private static byte[] Part(string message, string contentType)
    {
        var start = message.IndexOf($"Content-Type: {contentType}", StringComparison.Ordinal);
        Assert.True(start >= 0, $"No {contentType} part");
        var content = message.IndexOf("\r\n\r\n", start, StringComparison.Ordinal) + 4;
        return Convert.FromBase64String(message[content..message.IndexOf("--=_ravencia", content, StringComparison.Ordinal)]);
    }

    private static string Text(string message, string contentType) => Encoding.UTF8.GetString(Part(message, contentType));

    [Fact]
    public void Message_CarriesTheTextTheHtmlAndTheEmbeddedLogo()
    {
        var logo = AlertEmailContent.Logo;
        Assert.NotNull(logo);
        Assert.InRange(logo.Length, 1, 10_000);
        var message = AlertEmailRules.BuildMessage("ornek.alarm@gmail.com", ["owner@example.com"], AlertEmailRules.TestMessage("Ravencia"), Now, "panel");

        Assert.Equal($"{AlertEmailRules.TestMessage("Ravencia")}\r\n\r\n-- \r\npanel, 2026-12-24 21:05:00 UTC\r\n", Text(message, "text/plain; charset=UTF-8"));
        Assert.Equal(logo, Part(message, "image/png"));
        Assert.Contains("Content-Type: multipart/related; type=\"text/html\"; boundary=\"=_ravencia-related\"\r\n", message, StringComparison.Ordinal);
        Assert.Contains($"Content-ID: <{AlertEmailContent.LogoContentId}>\r\n", message, StringComparison.Ordinal);
        Assert.EndsWith("--=_ravencia-related--\r\n--=_ravencia-alternative--\r\n", message, StringComparison.Ordinal);
        var html = Text(message, "text/html; charset=UTF-8");
        Assert.Contains($"src=\"cid:{AlertEmailContent.LogoContentId}\"", html, StringComparison.Ordinal);
        Assert.Contains(">Ravencia alarm testi</td>", html, StringComparison.Ordinal);
        Assert.Contains(">E-posta kanalı çalışıyor</td>", html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://panel.ravencia.com\"", html, StringComparison.Ordinal);
        Assert.Contains("<strong>Kaynak:</strong> Panel<br>", html, StringComparison.Ordinal);
        Assert.Contains("<strong>Tarih:</strong> 25.12.2026 00:05", html, StringComparison.Ordinal);
        Assert.DoesNotContain("{{", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Message_KeepsSmtpLineRules()
    {
        var lines = Build(new string('x', 5000) + "\n.dot", AlertEmailContent.Logo).Split("\r\n");
        Assert.All(lines, line => Assert.DoesNotContain('\n', line));
        // The Subject is one encoded word of at most 80 characters of text; every body line is short.
        Assert.All(lines.Where(line => !line.StartsWith("Subject: ", StringComparison.Ordinal)), line => Assert.True(line.Length <= 100, line));
        Assert.DoesNotContain(lines, line => line.StartsWith('.'));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Message_WithoutALogoIsStillTextAndHtml(bool empty)
    {
        var message = Build("Disk dolu", empty ? [] : null);
        Assert.Contains("Disk dolu", Text(message, "text/plain"), StringComparison.Ordinal);
        var html = Text(message, "text/html");
        Assert.Contains(">Disk dolu</td>", html, StringComparison.Ordinal);
        Assert.Contains(">Ravencia</span>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("cid:", html, StringComparison.Ordinal);
        Assert.DoesNotContain("image/png", message, StringComparison.Ordinal);
        Assert.DoesNotContain("multipart/related", message, StringComparison.Ordinal);
        Assert.EndsWith("--=_ravencia-alternative--\r\n", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>{{LOGO}}</html>")]
    public void Message_WithoutAUsableTemplateIsTheTextAlone(string template)
    {
        Assert.True(AlertEmailContent.HasTemplate);
        var body = AlertEmailContent.MimeBody("Disk dolu\n", "Disk dolu", "Panel", Now, AlertEmailContent.Logo, template);
        Assert.Equal("Disk dolu\r\n", Text(body, "text/plain"));
        Assert.DoesNotContain("text/html", body, StringComparison.Ordinal);
        Assert.DoesNotContain("image/png", body, StringComparison.Ordinal);
        Assert.EndsWith("--=_ravencia-alternative--\r\n", body, StringComparison.Ordinal);
    }

    [Fact]
    public void PanelMails_AddressTheOwnerInformally()
    {
        var removed = AlertRecipientNotice.Message("Örnek Butik", "owner@example.com", installation: false);
        Assert.StartsWith("Bu adres alarm alıcılarından çıkarıldı", removed, StringComparison.Ordinal);
        Assert.EndsWith("Çalışma alanı: Örnek Butik", removed, StringComparison.Ordinal);
        Assert.Contains("Bu değişikliği sen yapmadıysan Sistem Ayarları › Alarm Bildirimleri'ni hemen denetle.", removed, StringComparison.Ordinal);
        Assert.Contains("sen yapmadıysan Admin Paneli › Sunucu › Alarm E-postası sayfasını hemen denetle.", AlertRecipientNotice.Message("Örnek Butik", "owner@example.com", installation: true), StringComparison.Ordinal);
        Assert.Equal(
            "Ravencia: Google Drive yedeği durdu — Google Drive alanı dolu: Drive'da yer aç ya da saklama süresini kısalt. Ayarı: Admin Paneli › Sunucu › Yedek.",
            OffsiteBackupFailureMail.Text("Google Drive alanı dolu: Drive'da yer açın ya da saklama süresini kısaltın."));
        Assert.Contains("Klasör ve Saklama'dan yeniden seç: Uygulama", OffsiteBackupFailureMail.Text("Klasör ve Saklama'dan yeniden seçin: Uygulama Klasörü yeni bir klasör açar."), StringComparison.Ordinal);
        Assert.Contains("Klasör adı seçeneğini kullan. Ayarı", OffsiteBackupFailureMail.Text("Klasör adı seçeneğini kullanın."), StringComparison.Ordinal);
        Assert.Contains("biraz sonra yeniden dene. Ayarı", OffsiteBackupFailureMail.Text("Google'a ulaşılamadı; biraz sonra yeniden deneyin."), StringComparison.Ordinal);
        Assert.Contains("kontrol et, sonra yeniden bağlan.", OffsiteBackupFailureMail.Text("gizli anahtarı kontrol edin, sonra yeniden bağlanın."), StringComparison.Ordinal);
    }

    [Fact]
    public void VariableTexts_AreEscapedAndNeverBecomeAHeaderOrAPlaceholder()
    {
        var message = Build("Ravencia: Ürün <b>x</b> & \"y\" {{BODY}}. Neden: <script>z</script> {{TIME}}\u0007\r\nBcc: x@example.com\n\n- ilk\n- ikinci", null);
        var html = Text(message, "text/html");
        Assert.Contains(">Ürün &lt;b&gt;x&lt;/b&gt; &amp; &quot;y&quot; &#123;&#123;BODY}}</td>", html, StringComparison.Ordinal);
        Assert.Contains("Neden: &lt;script&gt;z&lt;/script&gt; &#123;&#123;TIME}}<br>\r\nBcc: x@example.com<br>\r\n<br>\r\n&bull; ilk<br>\r\n&bull; ikinci</td>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Bcc:", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Ravencia: Yeni Cihazdan Giriş. Hesabınıza giriş yapıldı. Değiştirin.", "Yeni Cihazdan Giriş", "Hesabınıza giriş yapıldı. Değiştirin.")]
    [InlineData("Ravencia: Google Drive yedeği durdu — Bağlantı kesildi. Bakın.", "Google Drive yedeği durdu", "Bağlantı kesildi. Bakın.")]
    [InlineData("Yayın BAŞARISIZ: abc\n\nAyrıntı. Sonu.", "Yayın BAŞARISIZ: abc", "Ayrıntı. Sonu.")]
    [InlineData("Disk dolu.", "Disk dolu", "")]
    public void Title_IsTheFirstSentenceLineOrPart(string message, string title, string body) =>
        Assert.Equal((title, body), AlertEmailContent.Split(message));

    // A workspace's name may hold full stops ("Ltd. Şti.") and be long: it closes the mail, so the event stays its title.
    [Fact]
    public void ASecurityNoticesTitle_IsTheEventWhateverTheWorkspaceIsCalled()
    {
        var (title, body) = AlertEmailContent.Split(NewSignInNotice.MailText("Yeni Cihazdan Giriş", "Hesabına giriş yapıldı.", "Örnek Tekstil Ltd. Şti."));
        Assert.Equal("Yeni Cihazdan Giriş", title);
        Assert.Equal("Hesabına giriş yapıldı. Çalışma alanı: Örnek Tekstil Ltd. Şti.", body);
    }

    [Fact]
    public void AFirstSentenceTooLongForATitle_StaysWholeInTheBody()
    {
        var text = new string('a', AlertEmailContent.MaximumTitleLength + 1) + ". Son";
        Assert.Equal((AlertEmailContent.FallbackTitle, text), AlertEmailContent.Split(text));
    }
}
