using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// The packages the platform administrator gives the workspaces, and the limits he gives one of them alone (tenant plan 5.1). Limits only
// close what is added from now on: a smaller package or number deletes nothing. The installation's own workspace has no package.
public sealed class WorkspacePackageService(AppDbContext db, IServiceScopeFactory scopes, TimeProvider timeProvider)
{
    public const int NameLength = 40;
    public const string PackageChangedAction = "PLATFORM_PACKAGE_CHANGED";
    // What all the workspaces but the installation's own may use together: jobs at once and Hepsiburada catalogue requests a minute. No
    // package or workspace may be given more than the whole pool.
    public const int JobPool = 12;
    public const int CatalogRequestPool = 60;

    public async Task<IReadOnlyList<WorkspacePackageView>> ListAsync(CancellationToken cancellationToken)
    {
        var packages = await db.WorkspacePackages.AsNoTracking().OrderBy(package => package.Position).ToListAsync(cancellationToken);
        var host = await HostWorkspace.FindAsync(db, cancellationToken);
        var given = await db.Tenants.AsNoTracking().Where(tenant => tenant.Id != host)
            .GroupBy(tenant => tenant.PackageId).Select(group => new { group.Key, Count = group.Count() }).ToListAsync(cancellationToken);
        return [.. packages.Select((package, index) => new WorkspacePackageView(package.Id, package.Name, given.Where(row => row.Key == package.Id || row.Key == null && index == 0).Sum(row => row.Count), package.Version, package.Limits))];
    }

    public async Task<WorkspacePackageChange> SaveAsync(Guid packageId, long version, string name, WorkspaceLimits limits, Guid actorUserId, string correlationId, CancellationToken cancellationToken)
    {
        if (Refusal(limits) is { } refusal) return new(WorkspacePackageOutcome.Invalid, refusal);
        if (await db.WorkspacePackages.SingleOrDefaultAsync(row => row.Id == packageId, cancellationToken) is not { } package) return new(WorkspacePackageOutcome.NotFound);
        if (package.Version != version) return new(WorkspacePackageOutcome.Stale);
        if (package.Name == name && package.Limits == limits) return new(WorkspacePackageOutcome.Done);
        var now = timeProvider.GetUtcNow();
        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actorUserId,
            Action = PackageChangedAction,
            TargetType = nameof(WorkspacePackage),
            TargetId = packageId.ToString("D"),
            CorrelationId = correlationId,
            CreatedAt = now,
            Reason = package.Name == name ? $"{name}: {package.Limits} -> {limits}" : $"{package.Name} -> {name}: {package.Limits} -> {limits}"
        });
        (package.Name, package.Limits, package.UpdatedAt) = (name, limits, now);
        package.BumpVersion();
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException) { return new(WorkspacePackageOutcome.Stale); }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }) { return new(WorkspacePackageOutcome.NameTaken); }
        return new(WorkspacePackageOutcome.Done);
    }

    public async Task<WorkspacePackageChange> GiveAsync(Guid tenantId, long version, Guid packageId, WorkspaceLimitOverrides own, Guid actorUserId, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenantId);
        var tenantDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (await tenantDb.WorkspacePackages.AsNoTracking().SingleOrDefaultAsync(row => row.Id == packageId, cancellationToken) is not { } package) return new(WorkspacePackageOutcome.NotFound);
        if (await tenantDb.Tenants.SingleOrDefaultAsync(row => row.Id == tenantId, cancellationToken) is not { } tenant) return new(WorkspacePackageOutcome.NotFound);
        if (await HostWorkspace.IsHostAsync(tenantDb, tenantId, cancellationToken)) return new(WorkspacePackageOutcome.Host);
        if (tenant.Version != version) return new(WorkspacePackageOutcome.Stale);
        var limits = own.Over(package.Limits);
        if (Refusal(limits) is { } refusal) return new(WorkspacePackageOutcome.Invalid, refusal);
        var now = timeProvider.GetUtcNow();
        var quota = await tenantDb.TenantQuotas.SingleOrDefaultAsync(row => row.TenantId == tenantId, cancellationToken);
        if (tenant.PackageId == packageId && (quota?.Overrides ?? WorkspaceLimitOverrides.None) == own) return new(WorkspacePackageOutcome.Done);
        if (own == WorkspaceLimitOverrides.None) { if (quota is not null) tenantDb.TenantQuotas.Remove(quota); }
        else
        {
            if (quota is null) tenantDb.TenantQuotas.Add(quota = new TenantQuota { TenantId = tenantId });
            (quota.Overrides, quota.UpdatedAt) = (own, now);
        }
        (tenant.PackageId, tenant.UpdatedAt) = (packageId, now);
        tenant.BumpVersion();
        tenantDb.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = actorUserId,
            Action = TenantLifecycleService.PackageSetAction,
            TargetType = nameof(Tenant),
            TargetId = tenantId.ToString("D"),
            Reason = own == WorkspaceLimitOverrides.None ? package.Name : $"{package.Name}, bu firmaya özel: {OwnText(own)}",
            CorrelationId = correlationId,
            CreatedAt = now
        });
        try { await tenantDb.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException exception) when (exception is DbUpdateConcurrencyException || exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }) { return new(WorkspacePackageOutcome.Stale); }
        return new(WorkspacePackageOutcome.Done);
    }

    // What the workspace runs with and how much of it is in use; null for the installation's own. It is asked in the workspace's own scope.
    internal static async Task<TenantPackageView?> OfAsync(AppDbContext db, Tenant tenant, int stores, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await PackageOfAsync(db, tenant, cancellationToken) is not { } package) return null;
        var own = (await db.TenantQuotas.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == tenant.Id, cancellationToken))?.Overrides ?? WorkspaceLimitOverrides.None;
        var products = await db.Products.AsNoTracking().CountAsync(product => product.TenantId == tenant.Id && product.Status != ProductStatus.Archived, cancellationToken);
        // Who may enter: a person invited has not joined yet, but takes a place until the invitation ends. One who declined counts as well, since
        // the numbers would tell the inviter of it otherwise.
        var users = await db.TenantMemberships.AsNoTracking().CountAsync(member => member.TenantId == tenant.Id && member.Status == RecordStatus.Active, cancellationToken)
            + await db.TenantInvitations.AsNoTracking().CountAsync(invitation => invitation.TenantId == tenant.Id && invitation.ExpiresAt > now, cancellationToken);
        return new(package.Id, package.Name, own, own.Over(package.Limits), new(stores, products, users, await StoredBytesAsync(db, tenant.Id, cancellationToken)), tenant.Version);
    }

    internal static async Task<WorkspacePackage?> PackageOfAsync(AppDbContext db, Tenant tenant, CancellationToken cancellationToken) =>
        await HostWorkspace.IsHostAsync(db, tenant.Id, cancellationToken) ? null
            : await db.WorkspacePackages.AsNoTracking().Where(package => tenant.PackageId == null || package.Id == tenant.PackageId).OrderBy(package => package.Position).FirstOrDefaultAsync(cancellationToken);

    // The workspace's files on the server's disk: what it uploaded and what the panel made for it, and the archived originals of its linked
    // pictures. A linked picture itself (PRODUCT_MEDIA_URL) is on the marketplace's server. The smaller copies the panel makes of a picture
    // (ProductMediaRenditions) have no record and are not in it.
    private static async Task<long> StoredBytesAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        await db.FileAssets.AsNoTracking().Where(asset => asset.TenantId == tenantId && asset.Status != "DELETED" && asset.Classification != "PRODUCT_MEDIA_URL").SumAsync(asset => asset.SizeBytes, cancellationToken)
        + await db.FileAssetArchives.AsNoTracking().Where(copy => copy.TenantId == tenantId && copy.ArchivePath != null).SumAsync(copy => copy.SizeBytes ?? 0, cancellationToken);

    // The number's own bounds, in the screen's words; null: accepted.
    private static string? Refusal(WorkspaceLimits limits)
    {
        foreach (var (label, value, least, most) in (ReadOnlySpan<(string, int, int, int)>)[("Mağaza", limits.Stores, 1, 100), ("Ürün", limits.Products, 1, 500_000), ("Kullanıcı", limits.Users, 1, 100), ("Dosya Alanı", limits.StorageGb, 1, 1_000),
            // One screen opens with about seventeen requests: below four it would come in many waves.
            ("Aynı Anda Panel İsteği", limits.PanelRequests, 4, 64), ("Ekran Sorgusu Süresi", limits.QuerySeconds, 5, 120)])
            if (value < least || value > most) return $"{label} {least} ile {most} arasında olmalıdır.";
        // The last place is always left to orders, returns, stock and price, so one place would run no long job.
        if (limits.Jobs is < 2 or > JobPool) return $"Aynı Anda Çalışan İş 2 ile {JobPool} arasında olmalıdır; kiracıların bütün payı {JobPool}.";
        return limits.CatalogRequests is < 1 or > CatalogRequestPool ? $"Hepsiburada Katalog İsteği dakikada 1 ile {CatalogRequestPool} arasında olmalıdır; kiracıların bütün payı {CatalogRequestPool}." : null;
    }

    private static string OwnText(WorkspaceLimitOverrides own) => string.Join(", ", new (string Label, int? Value)[]
    {
        ("Mağaza", own.Stores), ("Ürün", own.Products), ("Kullanıcı", own.Users), ("Dosya Alanı (GB)", own.StorageGb), ("Aynı Anda Çalışan İş", own.Jobs), ("Hepsiburada Katalog İsteği", own.CatalogRequests),
        ("Aynı Anda Panel İsteği", own.PanelRequests), ("Ekran Sorgusu Süresi (saniye)", own.QuerySeconds)
    }.Where(entry => entry.Value is not null).Select(entry => $"{entry.Label} {entry.Value}"));
}

public enum WorkspacePackageOutcome { Done, NotFound, Stale, NameTaken, Host, Invalid }
public sealed record WorkspacePackageChange(WorkspacePackageOutcome Outcome, string? Message = null);
// Tenants: the workspaces that run with it.
public sealed record WorkspacePackageView(Guid Id, string Name, int Tenants, long Version, WorkspaceLimits Limits);
public sealed record WorkspacePackageList(IReadOnlyList<WorkspacePackageView> Items);
public sealed record WorkspaceUse(int Stores, int Products, int Users, long StorageBytes);
// Own: the limits given to this workspace alone; Limits: what it runs with; Version: the workspace's, which a change of its package is made over.
public sealed record TenantPackageView(Guid PackageId, string PackageName, WorkspaceLimitOverrides Own, WorkspaceLimits Limits, WorkspaceUse Used, long Version);
