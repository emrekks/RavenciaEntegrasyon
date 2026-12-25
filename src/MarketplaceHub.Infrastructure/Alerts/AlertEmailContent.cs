using System.Globalization;
using System.Text;

namespace MarketplaceHub.Infrastructure.Alerts;

// The body of an alert e-mail: the plain text and its HTML form with the logo inside the message, because an alert also goes out
// while the panel or the server is down and no picture could be fetched. The template and the logo are the files the host's
// send-alert.sh reads (deploy/scripts/alert-email/), embedded here; the title and escaping rules are the same in both.
public static class AlertEmailContent
{
    public const string LogoContentId = "ravencia-logo@ravencia.com";
    public const string FallbackTitle = "Ravencia Uyarısı";
    public const int MaximumTitleLength = 120;
    private const string Alternative = "=_ravencia-alternative";
    private const string Related = "=_ravencia-related";
    private const string OwnPrefix = "Ravencia: ";
    private const string LogoImage = $"<img src=\"cid:{LogoContentId}\" width=\"220\" height=\"40\" alt=\"Ravencia\" style=\"display:block;border:0;width:220px;height:40px;font-family:Arial,Helvetica,sans-serif;font-size:20px;color:#ffffff;\">";
    private const string LogoText = "<span style=\"font-family:Arial,Helvetica,sans-serif;font-size:20px;line-height:40px;font-weight:bold;color:#ffffff;\">Ravencia</span>";
    private static readonly TimeZoneInfo Istanbul = TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul");
    private static readonly string Template = Encoding.UTF8.GetString(Resource("alert-email/template.html") ?? []).Replace("\r", string.Empty, StringComparison.Ordinal);

    // False when the build carries no usable template: the e-mails then go as plain text (GmailSmtpAlertSender logs it).
    public static bool HasTemplate => IsUsable(Template);

    // Null when the build carries none: the message then goes with the name in text.
    public static byte[]? Logo { get; } = Resource("alert-email/logo.png");

    // The MIME headers and parts, from Content-Type to the end. Every part is base64, so no line is long, none starts with a dot and
    // none can look like a boundary.
    // Without a usable template there is no HTML part at all, so the reader never shows an empty page instead of the text.
    public static string MimeBody(string text, string message, string source, DateTimeOffset now, byte[]? logo, string? template = null)
    {
        template ??= Template;
        var html = IsUsable(template) ? Html(message, source, now, logo is { Length: > 0 }, template) : null;
        var builder = new StringBuilder();
        builder.Append("Content-Type: multipart/alternative; boundary=\"").Append(Alternative).Append("\"\r\n\r\n");
        Part(builder, Alternative, "text/plain; charset=UTF-8", TextBytes(text));
        if (html is not null && logo is { Length: > 0 })
        {
            builder.Append("--").Append(Alternative).Append("\r\nContent-Type: multipart/related; type=\"text/html\"; boundary=\"").Append(Related).Append("\"\r\n\r\n");
            Part(builder, Related, "text/html; charset=UTF-8", TextBytes(html));
            Part(builder, Related, "image/png; name=\"ravencia.png\"", logo, $"Content-ID: <{LogoContentId}>\r\nContent-Disposition: inline; filename=\"ravencia.png\"\r\n");
            builder.Append("--").Append(Related).Append("--\r\n");
        }
        else if (html is not null)
        {
            Part(builder, Alternative, "text/html; charset=UTF-8", TextBytes(html));
        }
        return builder.Append("--").Append(Alternative).Append("--\r\n").ToString();
    }

    public static string Html(string message, string source, DateTimeOffset now, bool withLogo) => Html(message, source, now, withLogo, Template);

    private static bool IsUsable(string template) =>
        template.Contains("{{TITLE}}", StringComparison.Ordinal) && template.Contains("{{BODY}}", StringComparison.Ordinal);

    private static string Html(string message, string source, DateTimeOffset now, bool withLogo, string template)
    {
        var (title, body) = Split(message);
        // The variable texts have no "{" left (Escape), so none of them can stand for another placeholder.
        return template
            .Replace("{{LOGO}}", withLogo ? LogoImage : LogoText, StringComparison.Ordinal)
            .Replace("{{SOURCE}}", Escape(source), StringComparison.Ordinal)
            .Replace("{{TIME}}", TimeZoneInfo.ConvertTime(now, Istanbul).ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{{TITLE}}", Escape(title), StringComparison.Ordinal)
            .Replace("{{BODY}}", string.Join("<br>\n", Escape(body).Split('\n').Select(line => line.StartsWith("- ", StringComparison.Ordinal) ? "&bull; " + line[2..] : line)), StringComparison.Ordinal);
    }

    // The title is the first sentence (or the first line, or the part before " — ") without the leading "Ravencia: ", the body the
    // rest. A first sentence too long for a title stays in the body under a fixed one, so nothing of the message is lost.
    public static (string Title, string Body) Split(string message)
    {
        var text = message.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
        if (text.StartsWith(OwnPrefix, StringComparison.Ordinal)) text = text[OwnPrefix.Length..].TrimStart();
        var lineEnd = text.IndexOf('\n', StringComparison.Ordinal);
        var line = lineEnd < 0 ? text : text[..lineEnd];
        var after = lineEnd < 0 ? string.Empty : text[lineEnd..];
        var end = new[] { ". ", " — " }
            .Select(separator => (Index: line.IndexOf(separator, StringComparison.Ordinal), separator.Length))
            .Where(found => found.Index > 0).DefaultIfEmpty((Index: line.Length, Length: 0)).MinBy(found => found.Index);
        var title = line[..end.Index].TrimEnd().TrimEnd('.');
        if (title.Length is 0 or > MaximumTitleLength) return (FallbackTitle, text);
        return (title, (line[(end.Index + end.Length)..] + after).Trim());
    }

    // For element text; control characters other than the line end are dropped.
    private static string Escape(string value)
    {
        var builder = new StringBuilder(value.Length + 16);
        foreach (var character in value)
        {
            _ = character switch
            {
                '&' => builder.Append("&amp;"),
                '<' => builder.Append("&lt;"),
                '>' => builder.Append("&gt;"),
                '"' => builder.Append("&quot;"),
                '{' => builder.Append("&#123;"),
                '\n' => builder.Append('\n'),
                '\t' => builder.Append(' '),
                _ => char.IsControl(character) ? builder : builder.Append(character)
            };
        }
        return builder.ToString();
    }

    private static byte[] TextBytes(string text) =>
        Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal));

    private static void Part(StringBuilder builder, string boundary, string contentType, byte[] content, string headers = "")
    {
        builder.Append("--").Append(boundary).Append("\r\nContent-Type: ").Append(contentType).Append("\r\nContent-Transfer-Encoding: base64\r\n").Append(headers).Append("\r\n");
        var encoded = Convert.ToBase64String(content);
        for (var index = 0; index < encoded.Length; index += 76)
            builder.Append(encoded, index, Math.Min(76, encoded.Length - index)).Append("\r\n");
    }

    private static byte[]? Resource(string name)
    {
        using var stream = typeof(AlertEmailContent).Assembly.GetManifestResourceStream(name);
        if (stream is null) return null;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
