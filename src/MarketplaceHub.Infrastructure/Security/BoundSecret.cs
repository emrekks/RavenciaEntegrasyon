using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace MarketplaceHub.Infrastructure.Security;

// Secrets stored with Data Protection are bound to what they belong to: a marketplace credential or
// webhook secret to its tenant and connection, an authenticator secret to its user. A value copied onto
// another row (another tenant's connection, another user) no longer decrypts there.
//
// Bound values carry the "b1." prefix (Data Protection output is base64url and never contains a dot).
// Values written before binding have no prefix and are still read with the plain purpose; they are
// re-written bound the next time the secret is saved (credential rotation, new webhook, new authenticator).
// A connection made since binding never had one: there an unbound value was copied in, and it is refused.
public static class BoundSecret
{
    public const string Prefix = "b1.";
    // The one data-protection purpose of a connection's saved credential: every writer and reader of PlatformCredential.ProtectedPayload creates its protector with it.
    public const string CredentialPurpose = "MarketplaceHub.PlatformCredential.v1";
    // The same for a user's authenticator secret (UserSecurity.ProtectedTotpSecret).
    public const string TotpPurpose = "MarketplaceHub.Totp.v1";

    // Every secret is saved bound since 20 October 2026. The day is later than that, so that no connection of the change-over is caught.
    private static readonly DateTimeOffset EveryConnectionBoundSince = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public static string ConnectionScope(Guid tenantId, Guid connectionId) => $"tenant:{tenantId:N}/connection:{connectionId:N}";
    public static string UserScope(Guid userId) => $"user:{userId:N}";

    public static string Protect(IDataProtector purpose, string scope, string plaintext) =>
        Prefix + purpose.CreateProtector(scope).Protect(plaintext);

    public static string Unprotect(IDataProtector purpose, string scope, string stored) =>
        stored.StartsWith(Prefix, StringComparison.Ordinal)
            ? purpose.CreateProtector(scope).Unprotect(stored[Prefix.Length..])
            : purpose.Unprotect(stored);

    public static bool IsBound(string? stored) => stored?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    // Marketplace credentials and webhook verifier secrets.
    public static string ProtectForConnection(IDataProtector purpose, Guid tenantId, Guid connectionId, string plaintext) =>
        Protect(purpose, ConnectionScope(tenantId, connectionId), plaintext);

    public static string UnprotectForConnection(IDataProtector purpose, Guid tenantId, Guid connectionId, string stored) =>
        IsBound(stored) || MadeAt(connectionId) is not { } madeAt || madeAt < EveryConnectionBoundSince
            ? Unprotect(purpose, ConnectionScope(tenantId, connectionId), stored)
            : throw new CryptographicException("The saved secret is not bound to its connection, which was made after every secret was.");

    // A connection's id is a version 7 one: its first 48 bits are the moment it was made. Null for any other id.
    private static DateTimeOffset? MadeAt(Guid id) =>
        id.Version == 7 ? DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(id.ToString("N")[..12], 16)) : null;
}
