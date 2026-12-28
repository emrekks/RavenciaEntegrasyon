using System.Security.Cryptography;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Adapters.Shopify;

// The Client Secret a Shopify connection is saved with now; a connection that runs on an access token has none. Shopify signs its
// webhooks with the oldest secret of the app that is not revoked yet, so after a rotation both this one and the one the webhook was
// opened with can be the right one (shopify.dev, "Manage your app credentials", 28 Dec 2026).
internal static class ShopifyAppSecret
{
    public static async Task<string?> StoredAsync(IQueryable<PlatformCredential> credentials, IDataProtectionProvider dataProtection, Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var protectedPayload = await credentials.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.RevokedAt == null)
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => x.ProtectedPayload)
            .FirstOrDefaultAsync(cancellationToken);
        if (protectedPayload is null) return null;
        try
        {
            var stored = JsonSerializer.Deserialize<ShopifyAuthenticationHandler.ShopifyCredentialPayload>(
                BoundSecret.UnprotectForConnection(dataProtection.CreateProtector(BoundSecret.CredentialPurpose), tenantId, connectionId, protectedPayload));
            return string.IsNullOrWhiteSpace(stored?.ResolvedClientSecret) ? null : stored.ResolvedClientSecret.Trim();
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException) { return null; }
    }
}
