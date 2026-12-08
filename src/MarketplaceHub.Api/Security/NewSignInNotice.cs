using System.Globalization;
using System.Net;
using System.Net.Sockets;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Alerts;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Api.Security;

// The device a sign-in came from, as far as the request tells: the browser and system family named by its User-Agent and
// the network it came from (an IPv4 /24, an IPv6 /48). Coarse on purpose: a browser update or a new address from the same
// provider is not a new device. The key goes into the sign-in's audit row ("device=chrome.windows@203.0.113.0/24").
public readonly record struct SignInDevice(string Browser, string System, string Network)
{
    public string Key => $"{Browser}.{System}@{Network}";

    public string Label => $"{BrowserName(Browser)} ({SystemName(System)}), {Network} ağı";

    public static SignInDevice Of(HttpContext context) => Of(context.Request.Headers.UserAgent.ToString(), context.Connection.RemoteIpAddress);

    public static SignInDevice Of(string? userAgent, IPAddress? address) => new(BrowserOf(userAgent ?? string.Empty), SystemOf(userAgent ?? string.Empty), NetworkOf(address));

    internal static string BrowserOf(string agent) =>
        Has(agent, "Edg/") || Has(agent, "EdgA/") || Has(agent, "EdgiOS/") ? "edge"
        : Has(agent, "OPR/") || Has(agent, "Opera") ? "opera"
        : Has(agent, "SamsungBrowser/") ? "samsung"
        : Has(agent, "Firefox/") || Has(agent, "FxiOS/") ? "firefox"
        : Has(agent, "Chrome/") || Has(agent, "CriOS/") || Has(agent, "Chromium/") ? "chrome"
        : Has(agent, "Safari/") && Has(agent, "Version/") ? "safari"
        : "other";

    internal static string SystemOf(string agent) =>
        Has(agent, "iPhone") || Has(agent, "iPad") || Has(agent, "iPod") ? "ios"
        : Has(agent, "Android") ? "android"
        : Has(agent, "Windows") ? "windows"
        : Has(agent, "CrOS") ? "chromeos"
        : Has(agent, "Macintosh") || Has(agent, "Mac OS X") ? "macos"
        : Has(agent, "Linux") ? "linux"
        : "other";

    internal static string NetworkOf(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            bytes[3] = 0;
            return $"{new IPAddress(bytes)}/24";
        }
        Array.Clear(bytes, 6, bytes.Length - 6);
        return $"{new IPAddress(bytes)}/48";
    }

    private static string BrowserName(string browser) => browser switch
    {
        "edge" => "Edge",
        "opera" => "Opera",
        "samsung" => "Samsung Internet",
        "firefox" => "Firefox",
        "chrome" => "Chrome",
        "safari" => "Safari",
        _ => "Bilinmeyen tarayıcı"
    };

    private static string SystemName(string system) => system switch
    {
        "ios" => "iOS",
        "android" => "Android",
        "windows" => "Windows",
        "chromeos" => "ChromeOS",
        "macos" => "macOS",
        "linux" => "Linux",
        _ => "bilinmeyen sistem"
    };

    private static bool Has(string agent, string part) => agent.Contains(part, StringComparison.OrdinalIgnoreCase);
}

// IND-002 (c): a completed sign-in (password, and the second factor when it is on) from a device this account has not
// completed a sign-in from in the last Lookback is announced: in the person's own notification center (İşlem Takibi ›
// Bildirimler), and for an owner or administrator also by the Alarm Bildirimleri e-mail when one is set up. "Not seen":
// no earlier completed sign-in of the account carries the same device key (SignInDevice). An account without any keyed
// sign-in yet (every account right after this shipped) only starts its history and is not announced.
// Never in the way of the sign-in: the notice is written in a scope of its own after the sign-in is saved, the e-mail is
// sent in the background, and any failure is logged and dropped.
public sealed class NewSignInNotice(IServiceScopeFactory scopes, ILogger<NewSignInNotice> logger)
{
    public static readonly TimeSpan Lookback = TimeSpan.FromDays(90);
    public const string KeyPrefix = "sign-in:";
    public const string Title = "Yeni Cihazdan Giriş";
    public const string Href = "/settings?tab=sessions";
    private static readonly TimeZoneInfo Istanbul = TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul");

    // The audit reason part that names the device.
    public static string ReasonPart(SignInDevice device) => $"device={device.Key}";

    // True when the account has a keyed sign-in history and none of it is from this device.
    public static async Task<bool> IsNewDeviceAsync(AppDbContext db, Guid userId, Guid sessionId, SignInDevice device, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var since = now - Lookback;
        var session = sessionId.ToString("D");
        var completed = db.AuditLogs.AsNoTracking().Where(x => x.ActorUserId == userId && x.CreatedAt >= since && x.TargetId != session && x.Reason.Contains("device=")
            && (x.Action == AuthAudit.MfaSucceeded || x.Action == AuthAudit.LoginSucceeded && !x.Reason.StartsWith("state=MFA_CHALLENGE")));
        if (!await completed.AnyAsync(cancellationToken)) return false;
        var part = ReasonPart(device) + ";";
        return !await completed.AnyAsync(x => x.Reason.Contains(part), cancellationToken);
    }

    public static string Message(SignInDevice device, DateTimeOffset at, string? who = null)
    {
        var local = TimeZoneInfo.ConvertTime(at, Istanbul).ToString("d MMMM yyyy HH:mm", CultureInfo.GetCultureInfo("tr-TR"));
        var subject = who is null ? "Hesabınıza" : $"{who} hesabına";
        return $"{subject} daha önce görülmeyen bir cihaz veya ağdan giriş yapıldı: {device.Label}, {local} (TSİ). Bu giriş size ait değilse parolayı değiştirin ve Oturumlar bölümünden diğer oturumları kapatın.";
    }

    // Called after a completed sign-in was saved.
    public async Task AfterSignInAsync(AppDbContext db, Guid userId, Guid tenantId, Guid sessionId, string who, SignInDevice device, DateTimeOffset now)
    {
        MarketplaceHub.Domain.MembershipRole? role;
        try
        {
            if (!await IsNewDeviceAsync(db, userId, sessionId, device, now, CancellationToken.None)) return;
            role = await db.TenantMemberships.AsNoTracking().Where(x => x.TenantId == tenantId && x.UserId == userId).Select(x => (MarketplaceHub.Domain.MembershipRole?)x.Role).FirstOrDefaultAsync(CancellationToken.None);
            await using var scope = scopes.CreateAsyncScope();
            var notifications = scope.ServiceProvider.GetRequiredService<IPanelNotificationService>();
            await notifications.SaveAsync(tenantId, userId, [new PanelNotificationInput($"{KeyPrefix}new-device:{sessionId:N}", PanelNotificationSeverities.Warning, "ACCOUNT", Title, Message(device, now),
                Href: Href, ActionLabel: "Oturumlara Git")], CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "New sign-in notice could not be saved for user {UserId}", userId);
            return;
        }
        if (role is not (MarketplaceHub.Domain.MembershipRole.Owner or MarketplaceHub.Domain.MembershipRole.Administrator)) return;
        _ = Task.Run(() => MailAsync(tenantId, userId, Message(device, now, who)));
    }

    private async Task MailAsync(Guid tenantId, Guid userId, string message)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            if (await scope.ServiceProvider.GetRequiredService<AlertEmailSettingsService>().LoadCredentialsAsync(tenantId, CancellationToken.None) is not { } credentials)
            {
                logger.LogInformation("New sign-in of user {UserId} not e-mailed: Alarm Bildirimleri has no sender saved", userId);
                return;
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await scope.ServiceProvider.GetRequiredService<IAlertEmailSender>().SendAsync(credentials, $"Ravencia: {Title}. {message}", timeout.Token);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "New sign-in e-mail could not be sent for user {UserId}", userId);
        }
    }
}
