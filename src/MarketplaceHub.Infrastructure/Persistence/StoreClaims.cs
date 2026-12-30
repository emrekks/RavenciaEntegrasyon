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

// The installation's directory of stores (integration.store_claims): one store, or one marketplace account, belongs to one workspace,
// the one that connected it first. Two workspaces on one store would overwrite each other's stock and prices. A store is entered when
// its connection test passes, never when its number is typed: anybody could type somebody else's number. Kept as keyed digests.
//   - Trendyol, Hepsiburada, Shopify and PTT AVM are known by the store id (the test corrects the last two);
//   - n11 by its App Key, and by the seller number once the store has a product (N11HttpClient.TestAsync answers it from the first one);
//   - Pazarama names no store, so by the Client Id; E-Faturam by the account's e-mail.
// Only live stores: a marketplace's test store is shared by everybody who develops against it. A workspace may connect one store twice.
// Database:TenantStoreClaims: "shadow" (the default: stores are entered, a clash is only written to the log) or "enforce" (the test and
// the opening of the later one fail with CONNECTION_USED_ELSEWHERE, and the hourly pass takes one that is open out of use: two n11 keys
// of one store meet only when it gets its first product, and two tests of one moment may both pass). The other workspace is never named.
public sealed class StoreClaims(AppDbContext db, TokenHasher hasher, IDataProtectionProvider dataProtection, IConfiguration configuration, TimeProvider timeProvider, ILogger<StoreClaims> logger)
{
    public const string SwitchKey = "Database:TenantStoreClaims";
    public const string UsedElsewhereCode = "CONNECTION_USED_ELSEWHERE";
    internal const string StoreKind = "STORE";
    internal const string KeyKind = "KEY";
    internal const string UsedElsewhereMessage = "Bu mağaza bu panelde başka bir çalışma alanına bağlı. Bir mağaza aynı anda tek çalışma alanında kullanılabilir.";
    internal const string NumberTestPrefix = "store-number:";
    private const string Savepoint = "store_claims";
    private const int Batch = 200;

    private bool Enforces { get; } = TenantIsolationChecks.Enforces(configuration[SwitchKey]);

    // A test of the connection passed. The error the test ends with instead, null when the store is this workspace's.
    // sellerNumber: what n11 answered; null where the marketplace gives none.
    public async Task<AdapterError?> AfterTestAsync(PlatformConnection connection, string? sellerNumber, CancellationToken cancellationToken)
    {
        // Counting only, a fault of the directory must not fail the test, nor the transaction a credential save runs it in.
        var transaction = Enforces ? null : db.Database.CurrentTransaction;
        if (transaction is not null) await transaction.CreateSavepointAsync(Savepoint, cancellationToken);
        var elsewhere = false;
        var fault = await StoreFaultOfAsync(async () =>
        {
            await EnterAsync(connection, sellerNumber, cancellationToken);
            elsewhere = await UsedElsewhereAsync(db, connection.TenantId, connection.Id, cancellationToken);
        }, kept: !Enforces);
        if (fault is not null)
        {
            if (transaction is not null) await transaction.RollbackToSavepointAsync(Savepoint, cancellationToken);
            logger.LogWarning(fault, "The store directory could not enter connection {ConnectionId}; its test goes on", connection.Id);
            return null;
        }
        if (!elsewhere) return null;
        logger.LogWarning("Store directory: the store of connection {ConnectionId} ({Platform}) belongs to another workspace; {Outcome}", connection.Id, connection.PlatformCode, Outcome("the connection is not opened"));
        if (!Enforces) return null;
        await ForgetAsync(connection, cancellationToken);
        return new(AdapterErrorClass.BusinessConflict, UsedElsewhereCode, UsedElsewhereMessage, null, null, null);
    }

    // Asked again when a tested connection is opened: its test may have passed while a clash was only counted, or the hourly pass may have
    // refused it since; it holds no entry then and only the code says so, until its next test.
    internal static async Task<bool> RefusesOpeningAsync(AppDbContext db, IConfiguration configuration, PlatformConnection connection, CancellationToken cancellationToken) =>
        TenantIsolationChecks.Enforces(configuration[SwitchKey]) && (connection.LastErrorCode == UsedElsewhereCode || await UsedElsewhereAsync(db, connection.TenantId, connection.Id, cancellationToken));

    // The hourly pass. Stores whose test passed before the directory was there are entered from what is saved, the oldest first (a
    // healthy connection is not tested again by itself), and an n11 store known by its key alone is tested once a day for its number, once
    // there is another workspace that could connect it. Then every connection whose store another workspace connected first is refused: an open
    // one is taken out of use and its workspace told, one that is not holds the store no longer. Counting, the open ones are only written down.
    // Returns how many were entered.
    public async Task<int> SettleAsync(CancellationToken cancellationToken)
    {
        var entered = 0;
        for (var after = Guid.Empty; ;)
        {
            var missing = await db.PlatformConnections.AcrossTenants("PlatformConnection@StoreClaims.SettleAsync").AsNoTracking()
                .Where(x => x.Id > after && x.Environment == "PRODUCTION" && x.Status != ConnectionStatus.Deleted && x.LastSuccessAt != null
                    && (x.LastErrorCode == null || x.LastErrorCode != UsedElsewhereCode)
                    && !db.StoreClaims.Any(claim => claim.TenantId == x.TenantId && claim.ConnectionId == x.Id))
                .OrderBy(x => x.Id).Take(Batch).ToListAsync(cancellationToken);
            foreach (var connection in missing)
            {
                using var part = db.ServeTenant(connection.TenantId);
                if (await EnterAsync(connection, null, cancellationToken)) entered++;
            }
            if (missing.Count < Batch) break;
            after = missing[^1].Id;
        }

        if (await db.Tenants.AsNoTracking().CountAsync(x => x.Status == RecordStatus.Active, cancellationToken) > 1)
        {
            var now = timeProvider.GetUtcNow();
            var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
            var numbered = PlatformProfile.All.Where(x => x.TestAnswersStoreNumber).Select(x => x.Code).ToArray();
            var numberless = await db.PlatformConnections.AcrossTenants("PlatformConnection@StoreClaims.SettleAsync").AsNoTracking()
                .Where(x => numbered.Contains(x.PlatformCode) && x.Environment == "PRODUCTION" && (x.Status == ConnectionStatus.Active || x.Status == ConnectionStatus.Verified)
                    && db.StoreClaims.Any(claim => claim.TenantId == x.TenantId && claim.ConnectionId == x.Id)
                    && !db.StoreClaims.Any(claim => claim.TenantId == x.TenantId && claim.ConnectionId == x.Id && claim.Kind == StoreKind)
                    && !db.IntegrationJobs.Any(job => job.TenantId == x.TenantId && job.ConnectionId == x.Id && job.JobDedupKey.StartsWith(NumberTestPrefix) && job.CreatedAt >= today))
                .OrderBy(x => x.Id).Select(x => new { x.TenantId, x.Id, x.PlatformCode }).Take(Batch).ToListAsync(cancellationToken);
            foreach (var store in numberless)
            {
                using var part = db.ServeTenant(store.TenantId);
                var key = $"{NumberTestPrefix}{store.Id:N}:{now:yyyyMMdd}";
                await Jobs.JobEnqueuer.EnqueueAsync(db, new(store.TenantId, store.Id, ActiveIntegrationScope.ConnectionTestJob(store.PlatformCode), JsonSerializer.Serialize(new { connectionId = store.Id }), key, key, now),
                    JobDedupPolicy.ReuseAnyWithKey, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
            }
        }

        var later = await Clashes(db).Where(x => Enforces || db.PlatformConnections.Any(c => c.TenantId == x.TenantId && c.Id == x.ConnectionId
                && (c.Status == ConnectionStatus.Active || c.Status == ConnectionStatus.Verified)))
            .Select(x => new { x.TenantId, x.ConnectionId, x.PlatformCode }).Distinct().OrderBy(x => x.ConnectionId).Take(Batch).ToListAsync(cancellationToken);
        foreach (var claim in later)
        {
            logger.LogWarning("Store directory: the store of connection {ConnectionId} ({Platform}) belongs to another workspace; {Outcome}", claim.ConnectionId, claim.PlatformCode, Outcome("it is taken out of use"));
            if (!Enforces) continue;
            // One that could not be closed keeps nobody else's from being closed; the next pass takes it again.
            if (await StoreFaultOfAsync(() => TakeOutOfUseAsync(claim.TenantId, claim.ConnectionId, cancellationToken), kept: true) is not { } fault) continue;
            db.ChangeTracker.Clear();
            logger.LogWarning(fault, "The store directory could not take connection {ConnectionId} out of use; the next pass tries again", claim.ConnectionId);
        }
        return entered;
    }

    // What the database refused, for the caller to write down; anything else, and with kept false a refusal too, goes up as it is.
    private static async Task<Exception?> StoreFaultOfAsync(Func<Task> work, bool kept)
    {
        try { await work(); return null; }
        catch (Exception exception) when (kept && DatabaseFaults.IsStoreFault(exception)) { return exception; }
    }

    // Closed, its entries gone and its notices written, or none of it. The workspace hears that its store stopped, and the installation's own
    // that two workspaces claim one store: who may use it is the administrator's to settle. Neither names the other.
    private async Task TakeOutOfUseAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        ServerNotices.Notice? hostNotice = null;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        using (db.ServeTenant(tenantId))
        {
            if (await db.PlatformConnections.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken) is not { } connection) return;
            var open = ConnectionStatus.IsOperational(connection);
            Refuse(connection);
            connection.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            await ForgetAsync(connection, cancellationToken);
            if (open)
            {
                await ServerNotices.WriteAsync(db, new(tenantId, $"{ReactivationCatchUpPolicy.KeyPrefix}{connection.Id:N}:used-elsewhere:{connection.Version}", PanelNotificationSeverities.Warning, "CONNECTION",
                    "Mağaza Bağlantısı Pasife Alındı", $"{connection.DisplayName}: {UsedElsewhereMessage} Bu bağlantının okuması ve gönderimi durdu.", "/integrations", ReactivationCatchUpPolicy.ConnectionActionLabel,
                    connection.PlatformCode, At: now), ServerNotices.Repeat.Keep, cancellationToken);
                if (await HostWorkspace.FindAsync(db, cancellationToken) is { } host && host != tenantId)
                {
                    var name = await db.Tenants.AsNoTracking().Where(x => x.Id == tenantId).Select(x => x.DisplayName).SingleAsync(cancellationToken);
                    hostNotice = TenantHealthReader.Notice(host, $"{InstallationRoomPolicy.KeyPrefix}store-used-elsewhere:{connection.Id:N}:{connection.Version}", PanelNotificationSeverities.Warning, "Bir mağaza iki firmada bağlı",
                        $"{name} firmasındaki {connection.DisplayName} bağlantısı pasife alındı: bu mağazayı daha önce başka bir firma bağlamış.", now);
                }
            }
        }
        if (hostNotice is not null) using (db.ServeTenant(hostNotice.TenantId)) await ServerNotices.WriteAsync(db, hostNotice, ServerNotices.Repeat.Keep, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private string Outcome(string enforced) => Enforces ? enforced : "counting only, nothing is refused";

    private sealed record Claim(string Kind, string Fingerprint);

    private async Task<IReadOnlyList<Claim>> ClaimsOfAsync(PlatformConnection connection, string? sellerNumber, CancellationToken cancellationToken)
    {
        if (connection.Environment != "PRODUCTION") return [];
        (string Kind, string? Value)[] known;
        if (PlatformProfile.TryOf(connection.PlatformCode)?.StoreIdNamesStore == true) known = [(StoreKind, StoreNumber(connection.ExternalStoreId))];
        else
        {
            var key = await SavedKeyAsync(connection, cancellationToken);
            known = [(KeyKind, key?.ApiKey ?? key?.Email), (StoreKind, sellerNumber)];
        }
        return [.. known.Where(x => !string.IsNullOrWhiteSpace(x.Value))
            .Select(x => new Claim(x.Kind, hasher.Hash($"store-claim|{connection.PlatformCode}|{x.Kind}|{x.Value!.Trim().ToLowerInvariant()}")))];
    }

    // 0123 and 123 are one store to a marketplace that numbers them.
    private static string StoreNumber(string storeId) => storeId.Trim() is var number && number.All(char.IsAsciiDigit) ? number.TrimStart('0') : number;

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

    // Writes down what the connection is known by now. The time decides who was first, so it is carried over: from the workspace's own
    // other connection to the store, and from the connection itself while it is known to be the same store: the number is the one it was
    // entered with, or the key is, and only the number is new. A new key on a store without a number yet may be another store's: it starts over.
    private async Task<bool> EnterAsync(PlatformConnection connection, string? sellerNumber, CancellationToken cancellationToken)
    {
        var claims = await ClaimsOfAsync(connection, sellerNumber, cancellationToken);
        if (claims.Count == 0) return false;
        var (tenantId, connectionId) = (connection.TenantId, connection.Id);
        var fingerprints = claims.Select(x => x.Fingerprint).ToArray();
        var known = await db.StoreClaims.AsNoTracking().Where(x => x.TenantId == tenantId && (x.ConnectionId == connectionId || fingerprints.Contains(x.Fingerprint))
                && db.PlatformConnections.Any(c => c.TenantId == tenantId && c.Id == x.ConnectionId && c.Status != ConnectionStatus.Deleted))
            .Select(x => new { x.ConnectionId, x.Kind, x.Fingerprint, x.ClaimedAt }).ToListAsync(cancellationToken);
        var own = known.Where(x => x.ConnectionId == connectionId).ToList();
        var store = claims.FirstOrDefault(x => x.Kind == StoreKind);
        var number = own.FirstOrDefault(x => x.Kind == StoreKind)?.Fingerprint;
        var sameStore = sellerNumber is not null && (number is null ? own.Any(x => fingerprints.Contains(x.Fingerprint)) : number == store?.Fingerprint);
        foreach (var claim in claims)
        {
            var since = known.Where(x => x.Fingerprint == claim.Fingerprint || (sameStore && x.ConnectionId == connectionId)).Select(x => x.ClaimedAt).Append(timeProvider.GetUtcNow()).Min();
            if (own.Any(x => x.Kind == claim.Kind && x.Fingerprint == claim.Fingerprint && x.ClaimedAt == since)) continue;
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO integration.store_claims ("TenantId", "ConnectionId", "Kind", "PlatformCode", "Fingerprint", "ClaimedAt")
                SELECT c."TenantId", c."Id", {claim.Kind}, c."PlatformCode", {claim.Fingerprint}, {since}
                FROM integration.platform_connections c WHERE c."TenantId" = {tenantId} AND c."Id" = {connectionId}
                ON CONFLICT ("TenantId", "ConnectionId", "Kind") DO UPDATE SET "Fingerprint" = EXCLUDED."Fingerprint", "ClaimedAt" = EXCLUDED."ClaimedAt"
                """, cancellationToken);
        }
        return true;
    }

    // The entries of a store that another workspace came to first: its connection, not deleted, was entered for it before any of this
    // workspace's. A workspace that came first keeps all of its connections to the store.
    private static IQueryable<StoreClaim> Clashes(AppDbContext db)
    {
        var claims = db.StoreClaims.AcrossTenants("StoreClaim@StoreClaims.SettleAsync", "StoreClaim@StoreClaims.UsedElsewhereAsync").AsNoTracking();
        var live = claims.Where(x => db.PlatformConnections.Any(c => c.TenantId == x.TenantId && c.Id == x.ConnectionId && c.Status != ConnectionStatus.Deleted));
        return claims.Where(mine => live.Any(other => other.Fingerprint == mine.Fingerprint && other.TenantId != mine.TenantId
            && (other.ClaimedAt < mine.ClaimedAt || (other.ClaimedAt == mine.ClaimedAt && other.ConnectionId < mine.ConnectionId))
            && !live.Any(own => own.Fingerprint == mine.Fingerprint && own.TenantId == mine.TenantId
                && (own.ClaimedAt < other.ClaimedAt || (own.ClaimedAt == other.ClaimedAt && own.ConnectionId < other.ConnectionId)))));
    }

    private static Task<bool> UsedElsewhereAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        Clashes(db).AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId, cancellationToken);

    // One that is not opened holds nothing here.
    private Task<int> ForgetAsync(PlatformConnection connection, CancellationToken cancellationToken) =>
        db.StoreClaims.Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id).ExecuteDeleteAsync(cancellationToken);

    // What the refusal leaves on the connection: the code, and one that was in use is taken out of it.
    internal void Refuse(PlatformConnection connection)
    {
        connection.LastErrorCode = UsedElsewhereCode;
        connection.LastErrorClass = nameof(AdapterErrorClass.BusinessConflict);
        connection.LastSuccessAt = null;
        if (!ConnectionStatus.IsOperational(connection)) return;
        connection.Status = ConnectionStatus.Disabled;
        connection.DisabledAt = timeProvider.GetUtcNow();
    }
}
