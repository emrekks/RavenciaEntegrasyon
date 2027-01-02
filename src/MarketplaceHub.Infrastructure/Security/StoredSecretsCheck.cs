using System.Security.Cryptography;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceHub.Infrastructure.Security;

// "secrets check": do the encrypted values in the database open with this key ring and certificate? The monthly restore drill asks it of a
// restored set (deploy/backup/restore-drill.sh), because a panel without its keys starts and answers "healthy" all the same. It only
// reads, prints counts and never a value, a name or an id, and makes no key (Program.cs switches that off for this command).
public static class StoredSecretsCheck
{
    public static async Task<bool> RunAsync(string[] args, IServiceProvider services, TextWriter output, CancellationToken cancellationToken)
    {
        if (args is not ["secrets", "check"]) return false;
        await using var scope = services.CreateAsyncScope();
        await output.WriteLineAsync(await CountAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>(), cancellationToken));
        return true;
    }

    internal static async Task<string> CountAsync(AppDbContext db, IDataProtectionProvider protection, CancellationToken cancellationToken)
    {
        var credentialPurpose = protection.CreateProtector(BoundSecret.CredentialPurpose);
        var stores = (await db.PlatformCredentials.AcrossTenants("PlatformCredential@StoredSecretsCheck.CountAsync").AsNoTracking()
                .Where(x => x.RevokedAt == null).Select(x => new { x.TenantId, x.ConnectionId, x.ProtectedPayload }).ToListAsync(cancellationToken))
            .ConvertAll(x => Opens(() => BoundSecret.UnprotectForConnection(credentialPurpose, x.TenantId, x.ConnectionId, x.ProtectedPayload)));
        var webhookPurpose = protection.CreateProtector("MarketplaceHub.WebhookVerifier.v1");
        var webhooks = (await db.WebhookSubscriptions.AcrossTenants("WebhookSubscription@StoredSecretsCheck.CountAsync").AsNoTracking()
                .Where(x => x.ProtectedVerifierSecret != "").Select(x => new { x.TenantId, x.ConnectionId, x.ProtectedVerifierSecret }).ToListAsync(cancellationToken))
            .ConvertAll(x => Opens(() => BoundSecret.UnprotectForConnection(webhookPurpose, x.TenantId, x.ConnectionId, x.ProtectedVerifierSecret)));
        var totpPurpose = protection.CreateProtector(BoundSecret.TotpPurpose);
        var authenticators = (await db.UserSecurities.AsNoTracking()
                .Where(x => x.ProtectedTotpSecret != null).Select(x => new { x.UserId, x.ProtectedTotpSecret }).ToListAsync(cancellationToken))
            .ConvertAll(x => Opens(() => BoundSecret.Unprotect(totpPurpose, BoundSecret.UserScope(x.UserId), x.ProtectedTotpSecret!)));
        // The recipients of every invoice ever issued, so they hold the old keys of the ring too: one for each key. The first 26 characters
        // are Data Protection's fixed start and the key's id. Never bound to a row (InvoiceDraftService), so the scope is not used.
        var recipientPurpose = protection.CreateProtector("MarketplaceHub.InvoicePartySnapshot.v1");
        var recipientKeys = (await db.InvoicePartySnapshots.AcrossTenants("InvoicePartySnapshot@StoredSecretsCheck.CountAsync").AsNoTracking()
                .GroupBy(x => x.ProtectedContent.Substring(0, 26)).Select(x => x.Min(row => row.ProtectedContent)!).ToListAsync(cancellationToken))
            .ConvertAll(x => Opens(() => BoundSecret.Unprotect(recipientPurpose, "", x)));
        List<bool>[] all = [stores, webhooks, authenticators, recipientKeys];
        return $"Secrets check: readable={all.Sum(Readable)} total={all.Sum(x => x.Count)} storeKeys={Share(stores)} webhooks={Share(webhooks)} "
            + $"authenticators={Share(authenticators)} invoiceRecipientKeys={Share(recipientKeys)}";
    }

    private static int Readable(List<bool> opened) => opened.Count(x => x);
    private static string Share(List<bool> opened) => $"{Readable(opened)}/{opened.Count}";

    private static bool Opens(Func<string> read)
    {
        try { read(); return true; }
        catch (CryptographicException) { return false; }
    }
}
