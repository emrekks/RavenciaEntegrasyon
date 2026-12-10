using System.Net;
using MarketplaceHub.Infrastructure.Security;

namespace MarketplaceHub.Infrastructure.Persistence;

// The pure rules of the product picture writes (ARC-004): which address may be linked, how a stored picture is named in a
// request, and the shape of a role and an alt text. No database, no request.
public static class ProductMediaRules
{
    public static bool IsPublicHost(string host)
    {
        var normalized = host.TrimEnd('.');
        return !string.Equals(normalized, "localhost", StringComparison.OrdinalIgnoreCase)
            && !normalized.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            && !normalized.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            && !normalized.EndsWith(".lan", StringComparison.OrdinalIgnoreCase);
    }

    // The address a stored picture has in the panel: /api/v1/files/product-media/{asset id}/content.
    public static bool TryGetStoredProductMediaAssetId(string? value, out Guid assetId)
    {
        assetId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var parts = value.Trim().Split('/', StringSplitOptions.None);
        return parts.Length == 7
            && parts[0].Length == 0
            && parts[1] == "api"
            && parts[2] == "v1"
            && parts[3] == "files"
            && parts[4] == "product-media"
            && parts[6] == "content"
            && Guid.TryParseExact(parts[5], "D", out assetId);
    }

    public static bool TryNormalizePublicProductMediaUrl(string? value, out string? normalized, out string? issue)
    {
        normalized = null;
        issue = null;
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) || uri.AbsoluteUri.Length > 512)
        {
            issue = "Kalıcı, kullanıcı bilgisi içermeyen ve en fazla 512 karakterlik HTTPS görsel URL'si gereklidir.";
            return false;
        }
        if (uri.IsLoopback || !IsPublicHost(uri.Host) || IPAddress.TryParse(uri.Host, out var address) && !PublicNetwork.IsPublic(address))
        {
            issue = "Yerel, özel ağ veya loopback görsel adresi kullanılamaz.";
            return false;
        }
        normalized = uri.AbsoluteUri;
        return true;
    }

    public static string MediaRole(string? value)
    {
        var role = string.IsNullOrWhiteSpace(value) ? "GALLERY" : value.Trim().ToUpperInvariant();
        return role[..Math.Min(role.Length, 32)];
    }

    public static string? SafeAltText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        return text[..Math.Min(text.Length, 320)];
    }
}
