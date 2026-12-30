using System.Collections.Concurrent;
using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

public enum TenantQuotaKind { Stores, Products, Users, Storage }

// The one reader of what a workspace may use (tenant plan 5.1), and the question asked before a store, a product, a person or a picture is
// added. Tenants:Quotas is "shadow" (the default: what would be refused is written to the log, nothing is stopped) or "enforce". The
// installation's own workspace has no limit; without the marker that names it (HostWorkspace) nobody has one. What is there stays whatever the
// limit becomes. A store, a product and a person are counted and written under one lock per workspace and kind (HoldAsync), so two additions at the
// same moment never share the last place; an import and a picture may pass it by what is under way. A changed limit is in force within a minute.
public sealed class TenantQuotas(bool enforces, TimeProvider timeProvider, ILogger<TenantQuotas>? logger = null)
{
    public const string SwitchKey = "Tenants:Quotas";
    public const string ReachedCode = "TENANT_QUOTA_REACHED";
    internal const long Gigabyte = 1L << 30;
    private static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(1);
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    private readonly ConcurrentDictionary<Guid, (WorkspaceLimits? Limits, long ReadAt)> _limits = new();
    private readonly ConcurrentDictionary<(Guid TenantId, string What), long> _told = new();
    private volatile HostBesideOthers? _besideOthers;

    private sealed record HostBesideOthers(Guid? Host, long ReadAt);

    internal bool Enforces => enforces;

    // The installation's own workspace, when another one is open beside it; null: there is nobody to keep a share from.
    internal async ValueTask<Guid?> HostBesideOthersAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        if (_besideOthers is { } kept && timeProvider.GetElapsedTime(kept.ReadAt) < KeptFor) return kept.Host;
        var readAt = timeProvider.GetTimestamp();
        var host = await HostWorkspace.FindAsync(db, cancellationToken);
        if (host is not null && !await db.Tenants.AsNoTracking().AnyAsync(tenant => tenant.Id != host && tenant.Status == RecordStatus.Active, cancellationToken)) host = null;
        _besideOthers = new(host, readAt);
        return host;
    }

    // Counting only: a job started that the share would have kept waiting. Told at most every five minutes for a workspace and a lane.
    internal void TellWouldWait(TenantJobShare share, Guid tenantId, string? lane)
    {
        if (lane is not null && share.Holds(tenantId) && TellNow(tenantId, lane))
            logger?.LogInformation("Workspace limits (counting only): a job of lane {Lane} of workspace {TenantId} started that would have waited for its share", lane, tenantId);
    }

    // Counting only: a request of a screen that would have waited for a place, and one that took longer than one query may.
    internal void TellWouldWaitForAPlace(Guid tenantId, int places)
    {
        if (TellNow(tenantId, "panel-place")) logger?.LogInformation("Workspace limits (counting only): a request of workspace {TenantId} would have waited, {Places} under way", tenantId, places);
    }

    internal void TellLongRequest(Guid tenantId, string? route, TimeSpan took, int seconds)
    {
        if (TellNow(tenantId, "panel-query"))
            logger?.LogInformation("Workspace limits (counting only): {Route} took {Seconds:0} s for workspace {TenantId}; a query over {Limit} s would have been cut", route, took.TotalSeconds, tenantId, seconds);
    }

    // Counting only: a Hepsiburada catalog request that would have waited for the workspace's allowance or for all workspaces' together.
    internal void TellWouldWaitForCatalog(Guid tenantId, string bucket, TimeSpan wait)
    {
        if (TellNow(tenantId, bucket)) logger?.LogInformation("Workspace limits (counting only): a Hepsiburada catalog request of workspace {TenantId} would have waited {Seconds:0.0} s for {Bucket}", tenantId, wait.TotalSeconds, bucket);
    }

    private bool TellNow(Guid tenantId, string what)
    {
        if (enforces || _told.TryGetValue((tenantId, what), out var last) && timeProvider.GetElapsedTime(last) < TimeSpan.FromMinutes(5)) return false;
        _told[(tenantId, what)] = timeProvider.GetTimestamp();
        return true;
    }

    // Null: no limit.
    internal async Task<WorkspaceLimits?> LimitsAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        if (_limits.TryGetValue(tenantId, out var kept) && timeProvider.GetElapsedTime(kept.ReadAt) < KeptFor) return kept.Limits;
        var readAt = timeProvider.GetTimestamp();
        var tenant = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(row => row.Id == tenantId, cancellationToken);
        var limits = tenant is null || await WorkspacePackageService.PackageOfAsync(db, tenant, cancellationToken) is not { } package ? null
            : (await OwnAsync(db, tenantId, cancellationToken)).Over(package.Limits);
        _limits[tenantId] = (limits, readAt);
        return limits;
    }

    // Of the workspace named, whichever one asks: the lanes' shares and the Admin Paneli read the others' limits (TenantJobShare).
    internal static async Task<WorkspaceLimitOverrides> OwnAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        (await db.TenantQuotas.AcrossTenants("TenantQuota@TenantQuotas.OwnAsync").AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == tenantId, cancellationToken))?.Overrides ?? WorkspaceLimitOverrides.None;

    // Why the addition is refused, in the screen's words; null: it goes on. A picture's size is not known before it is made: adds is 1 then.
    // A context no container made carries no reader and no limit.
    public static async Task<string?> RefusalAsync(AppDbContext db, Guid tenantId, TenantQuotaKind kind, long adds, CancellationToken cancellationToken) =>
        adds > 0 && db.Quotas is { } quotas && await quotas.LimitsAsync(db, tenantId, cancellationToken) is { } limits
            ? await quotas.AskAsync(db, tenantId, limits, kind, adds, cancellationToken) : null;

    // Held from the question until the addition is saved: the next addition of the same kind counts it. Asked before any transaction is opened, so
    // whoever waits here holds no row and what a transaction reads afterwards is what the one before left. Null: nothing would be refused, nobody waits.
    public static async Task<IAsyncDisposable?> HoldAsync(AppDbContext db, Guid tenantId, TenantQuotaKind kind, CancellationToken cancellationToken)
    {
        if (db.Quotas is not { Enforces: true } quotas || await quotas.LimitsAsync(db, tenantId, cancellationToken) is null) return null;
        // One that failed would refuse the unlock as well, and the connection would take the lock back to the pool.
        if (db.Database.CurrentTransaction is not null) throw new InvalidOperationException("A place is held before a transaction is opened.");
        var key = $"tenant-quota:{tenantId:N}:{kind}";
        await db.Database.OpenConnectionAsync(cancellationToken);
        try { await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_lock(hashtextextended({key}, 0))", cancellationToken); }
        catch
        {
            // Cancelled at the moment it was given: the lock is there all the same, and unlocking one that is not held does nothing.
            await new HeldPlace(db, key).DisposeAsync();
            throw;
        }
        return new HeldPlace(db, key);
    }

    private sealed class HeldPlace(AppDbContext db, string key) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_unlock(hashtextextended({key}, 0))", CancellationToken.None); }
            // The connection is gone, and the lock with it.
            catch (NpgsqlException) { }
            finally { await db.Database.CloseConnectionAsync(); }
        }
    }

    // The products the context is about to save beyond those that stand: new cards and cards taken out of the archive, less those that go there.
    internal static async Task<string?> ProductSaveRefusalAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        db.Quotas is { } quotas && await quotas.LimitsAsync(db, tenantId, cancellationToken) is not null
            ? await RefusalAsync(db, tenantId, TenantQuotaKind.Products, db.ChangeTracker.Entries<Product>().Sum(entry =>
                (entry.State is EntityState.Added or EntityState.Modified && entry.Entity.Status != ProductStatus.Archived ? 1 : 0)
                - (entry.State is EntityState.Modified && entry.Property(product => product.Status).OriginalValue != ProductStatus.Archived ? 1 : 0)), cancellationToken) : null;

    private async Task<string?> AskAsync(AppDbContext db, Guid tenantId, WorkspaceLimits limits, TenantQuotaKind kind, long adds, CancellationToken cancellationToken)
    {
        var limit = Limit(limits, kind);
        var used = await UsedAsync(db, tenantId, kind, cancellationToken);
        if (used + adds <= limit) return null;
        logger?.LogInformation("Workspace limits ({Mode}): {Kind} of workspace {TenantId} full, {Used} used and {Adds} more asked, {Limit} allowed", enforces ? "enforce" : "counting only", kind, tenantId, used, adds, limit);
        return enforces ? $"{Message(kind, limit, used, adds)} {PlatformContact.After(WhatToDo, await PlatformContact.TextAsync(db, cancellationToken))}" : null;
    }

    internal static long Limit(WorkspaceLimits limits, TenantQuotaKind kind) => kind switch
    {
        TenantQuotaKind.Stores => limits.Stores,
        TenantQuotaKind.Products => limits.Products,
        TenantQuotaKind.Users => limits.Users,
        _ => limits.StorageGb * Gigabyte,
    };

    // The time matters only to an invitation.
    internal Task<long> UsedAsync(AppDbContext db, Guid tenantId, TenantQuotaKind kind, CancellationToken cancellationToken) =>
        UsedAsync(db, tenantId, kind, kind == TenantQuotaKind.Users ? timeProvider.GetUtcNow() : default, cancellationToken);

    // The rows a limit counts; the platform administrator's screen shows the same numbers.
    internal static async Task<long> UsedAsync(AppDbContext db, Guid tenantId, TenantQuotaKind kind, DateTimeOffset now, CancellationToken cancellationToken) => kind switch
    {
        TenantQuotaKind.Stores => await db.PlatformConnections.AsNoTracking().CountAsync(store => store.TenantId == tenantId && store.Status != ConnectionStatus.Deleted, cancellationToken),
        TenantQuotaKind.Products => await db.Products.AsNoTracking().CountAsync(product => product.TenantId == tenantId && product.Status != ProductStatus.Archived, cancellationToken),
        // Who may enter: a person invited has not joined yet, but takes a place until the invitation ends. One who declined counts as well,
        // since the numbers would tell the inviter of it otherwise.
        TenantQuotaKind.Users => await db.TenantMemberships.AsNoTracking().CountAsync(member => member.TenantId == tenantId && member.Status == RecordStatus.Active, cancellationToken)
            + await db.TenantInvitations.AsNoTracking().CountAsync(invitation => invitation.TenantId == tenantId && invitation.ExpiresAt > now, cancellationToken),
        // The files on the server's disk: what was uploaded, what the panel made, and the archived originals of linked pictures. A linked picture
        // itself (PRODUCT_MEDIA_URL) is on the marketplace's server. The smaller copies of a picture (ProductMediaRenditions) have no record
        // and are not in it.
        _ => await db.FileAssets.AsNoTracking().Where(asset => asset.TenantId == tenantId && asset.Status != Files.FileAssetReferences.DeletedStatus && asset.Classification != "PRODUCT_MEDIA_URL").SumAsync(asset => asset.SizeBytes, cancellationToken)
            + await db.FileAssetArchives.AsNoTracking().Where(copy => copy.TenantId == tenantId && copy.ArchivePath != null).SumAsync(copy => copy.SizeBytes ?? 0, cancellationToken),
    };

    // How a reason ends, and what Paketim says too.
    internal const string WhatToDo = "Paketinizi büyütmek için yazılımın yöneticisiyle görüşün.";

    internal static string Message(TenantQuotaKind kind, long limit, long used, long adds)
    {
        string Number(long value) => value.ToString("N0", Turkish);
        string Size(long bytes) => $"{(bytes / (double)Gigabyte).ToString("0.##", Turkish)} GB";
        string Room(string what) => $"Paketinizin {what} sınırı yetmiyor: en çok {Number(limit)}, kullanılan {Number(used)}, eklenmek istenen {Number(adds)}.";
        return kind switch
        {
            TenantQuotaKind.Stores => Room("mağaza"),
            TenantQuotaKind.Products => $"{Room("ürün")} Arşivdeki ürünler sayılmaz.",
            TenantQuotaKind.Users => $"{Room("kullanıcı")} Yanıt bekleyen davetler de sayılır.",
            _ => $"Paketinizin dosya alanı doldu: en çok {Size(limit)}, kullanılan {Size(used)}. Faturalar, kargo etiketleri ve iade kanıtları kaydedilmeye devam eder.",
        };
    }
}
