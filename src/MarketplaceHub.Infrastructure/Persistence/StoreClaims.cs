using System.Security.Cryptography;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// The installation's directory of stores (integration.store_claims): one store, or one marketplace account, belongs to one workspace.
// Two workspaces on the same store would overwrite each other's stock and prices. A store is entered when its connection test passes,
// never when its number is typed: anybody could type somebody else's number. Kept as keyed digests, no store name or key.
//   - Trendyol, Hepsiburada, Shopify and PTT AVM are known by the store id (the test corrects the last two);
//   - n11 by its App Key, and by the seller number once the store has a product (N11HttpClient.TestAsync answers it from the first one);
//   - Pazarama names no store, so by the Client Id; E-Faturam by the account's e-mail.
// Only live stores: a marketplace's test store is shared by everybody who develops against it. A workspace may connect one store twice.
// Database:TenantStoreClaims: "shadow" (the default: stores are entered, a clash is only written to the log) or "enforce" (the test of
// the later one fails with CONNECTION_USED_ELSEWHERE and its connection does not open). The other workspace is never named.
public sealed class StoreClaims(AppDbContext db, TokenHasher hasher, IDataProtectionProvider dataProtection, IConfiguration configuration, TimeProvider timeProvider, ILogger<StoreClaims> logger)
{
    public const string SwitchKey = "Database:TenantStoreClaims";
    public const string UsedElsewhereCode = "CONNECTION_USED_ELSEWHERE";
    internal const string StoreKind = "STORE";
    internal const string KeyKind = "KEY";
    private const int CatchUpBatch = 200;

    private bool Enforces { get; } = TenantIsolationChecks.Enforces(configuration[SwitchKey]);

    // A test of the connection passed. The error the test ends with instead, null when the store is this workspace's.
    // sellerNumber: what n11 answered; null where the marketplace gives none.
    public async Task<AdapterError?> AfterTestAsync(PlatformConnection connection, string? sellerNumber, CancellationToken cancellationToken)
    {
        var claims = await ClaimsOfAsync(connection, sellerNumber, cancellationToken);
        if (claims.Count == 0) return null;
        var clash = await EnterAsync(connection, claims, cancellationToken);
        if (clash is null) return null;
        // Known here before the other one entered: an n11 store without products is known by its key only until its first product.
        // The one connected later is stopped.
        if (clash.ThisOneWasFirst)
        {
            logger.LogWarning("Store directory: connection {ConnectionId} ({Platform}) was here before the one of another workspace that holds its store; {Outcome}", connection.Id, connection.PlatformCode, Outcome("the later one is stopped"));
            if (Enforces) await TakeOverAsync(connection, claims, clash.HolderConnectionId, cancellationToken);
            return null;
        }
        logger.LogWarning("Store directory: the store of connection {ConnectionId} ({Platform}) belongs to another workspace; {Outcome}", connection.Id, connection.PlatformCode, Outcome("the connection is not opened"));
        if (!Enforces) return null;
        // One that is not opened holds nothing here, not even the key of its own it was entered with a moment ago.
        await db.StoreClaims.Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id).ExecuteDeleteAsync(cancellationToken);
        return new(AdapterErrorClass.BusinessConflict, UsedElsewhereCode, "Bu mağaza bu panelde başka bir çalışma alanına bağlı. Bir mağaza aynı anda tek çalışma alanında kullanılabilir; bağlantı açılmadı.", null, null, null);
    }

    // Stores whose test passed before the directory was there are entered from what is saved, the oldest first; a healthy connection is
    // not tested again by itself. Returns how many were entered.
    public async Task<int> EnterTestedStoresAsync(CancellationToken cancellationToken)
    {
        var entered = 0;
        for (var after = Guid.Empty; ;)
        {
            var missing = await db.PlatformConnections.AcrossTenants("PlatformConnection@StoreClaims.EnterTestedStoresAsync").AsNoTracking()
                .Where(x => x.Id > after && x.Environment == "PRODUCTION" && x.Status != ConnectionStatus.Deleted && x.LastSuccessAt != null
                    && (x.LastErrorCode == null || x.LastErrorCode != UsedElsewhereCode)
                    && !db.StoreClaims.Any(claim => claim.TenantId == x.TenantId && claim.ConnectionId == x.Id))
                .OrderBy(x => x.Id).Take(CatchUpBatch).ToListAsync(cancellationToken);
            foreach (var connection in missing)
            {
                using var part = db.ServeTenant(connection.TenantId);
                var claims = await ClaimsOfAsync(connection, null, cancellationToken);
                if (claims.Count == 0) continue;
                if (await EnterAsync(connection, claims, cancellationToken) is null) entered++;
                else logger.LogWarning("Store directory: the store of connection {ConnectionId} ({Platform}) belongs to another workspace; only written down here", connection.Id, connection.PlatformCode);
            }
            if (missing.Count < CatchUpBatch) return entered;
            after = missing[^1].Id;
        }
    }

    private string Outcome(string enforced) => Enforces ? enforced : "counting only, nothing is refused";

    private sealed record Claim(string Kind, string Fingerprint);

    private sealed record Clash(Guid HolderConnectionId, bool ThisOneWasFirst);

    private async Task<IReadOnlyList<Claim>> ClaimsOfAsync(PlatformConnection connection, string? sellerNumber, CancellationToken cancellationToken)
    {
        if (connection.Environment != "PRODUCTION") return [];
        (string Kind, string? Value)[] known;
        if (PlatformProfile.TryOf(connection.PlatformCode)?.StoreIdNamesStore == true) known = [(StoreKind, connection.ExternalStoreId)];
        else
        {
            var key = await SavedKeyAsync(connection, cancellationToken);
            known = [(KeyKind, key?.ApiKey ?? key?.Email), (StoreKind, sellerNumber)];
        }
        return [.. known.Where(x => !string.IsNullOrWhiteSpace(x.Value))
            .Select(x => new Claim(x.Kind, hasher.Hash($"store-claim|{connection.PlatformCode}|{x.Kind}|{x.Value!.Trim().ToLowerInvariant()}")))];
    }

    private sealed record SavedKey(string? ApiKey, string? Email);

    private async Task<SavedKey?> SavedKeyAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        var payload = await db.PlatformCredentials.AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && x.RevokedAt == null)
            .OrderByDescending(x => x.CreatedAt).Select(x => x.ProtectedPayload).FirstOrDefaultAsync(cancellationToken);
        if (payload is null) return null;
        try
        {
            return JsonSerializer.Deserialize<SavedKey>(BoundSecret.UnprotectForConnection(dataProtection.CreateProtector(BoundSecret.CredentialPurpose), connection.TenantId, connection.Id, payload));
        }
        catch (CryptographicException) { return null; }
        catch (JsonException) { return null; }
    }

    // Takes what is free. Two tests of one store at the same time: the unique index lets one in, the other reads it as the holder.
    private async Task<Clash?> EnterAsync(PlatformConnection connection, IReadOnlyList<Claim> claims, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, now) = (connection.TenantId, connection.Id, timeProvider.GetUtcNow());
        // What this connection was known by before its key or store changed.
        foreach (var claim in claims)
            await db.StoreClaims.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Kind == claim.Kind && x.Fingerprint != claim.Fingerprint).ExecuteDeleteAsync(cancellationToken);
        var fingerprints = claims.Select(x => x.Fingerprint).ToArray();
        var since = await db.StoreClaims.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && fingerprints.Contains(x.Fingerprint))
            .MinAsync(x => (DateTimeOffset?)x.ClaimedAt, cancellationToken);
        foreach (var claim in claims)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO integration.store_claims ("TenantId", "ConnectionId", "Kind", "PlatformCode", "Fingerprint", "ClaimedAt")
                SELECT c."TenantId", c."Id", {claim.Kind}, c."PlatformCode", {claim.Fingerprint}, {now}
                FROM integration.platform_connections c WHERE c."TenantId" = {tenantId} AND c."Id" = {connectionId}
                ON CONFLICT DO NOTHING
                """, cancellationToken);
        var holder = await db.StoreClaims.AcrossTenants("StoreClaim@StoreClaims.EnterAsync").AsNoTracking()
            .Where(x => x.TenantId != tenantId && fingerprints.Contains(x.Fingerprint))
            .OrderBy(x => x.ClaimedAt).Select(x => new { x.ConnectionId, x.ClaimedAt }).FirstOrDefaultAsync(cancellationToken);
        return holder is null ? null : new(holder.ConnectionId, since < holder.ClaimedAt);
    }

    private async Task TakeOverAsync(PlatformConnection connection, IReadOnlyList<Claim> claims, Guid holderConnectionId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        await db.StoreClaims.AcrossTenants("StoreClaim@StoreClaims.TakeOverAsync").Where(x => x.ConnectionId == holderConnectionId).ExecuteDeleteAsync(cancellationToken);
        // Passive from now on: opening it again asks for a test newer than this (ConnectionActivationPolicy), which refuses it.
        await db.PlatformConnections.AcrossTenants("PlatformConnection@StoreClaims.TakeOverAsync")
            .Where(x => x.Id == holderConnectionId && x.Status != ConnectionStatus.Deleted)
            .ExecuteUpdateAsync(set => set
                .SetProperty(x => x.DisabledAt, now)
                .SetProperty(x => x.Status, x => x.Status == ConnectionStatus.Hidden ? x.Status : ConnectionStatus.Disabled)
                .SetProperty(x => x.LastErrorCode, UsedElsewhereCode)
                .SetProperty(x => x.LastErrorClass, nameof(AdapterErrorClass.BusinessConflict))
                .SetProperty(x => x.Version, x => x.Version + 1), cancellationToken);
        await EnterAsync(connection, claims, cancellationToken);
    }

    // What the refused test leaves on the connection: the code, and one that was in use is taken out of it.
    internal void Refuse(PlatformConnection connection, AdapterError error)
    {
        connection.LastErrorCode = error.Code;
        connection.LastErrorClass = error.Class.ToString();
        connection.LastSuccessAt = null;
        if (!ConnectionStatus.IsOperational(connection)) return;
        connection.Status = ConnectionStatus.Disabled;
        connection.DisabledAt = timeProvider.GetUtcNow();
    }
}
