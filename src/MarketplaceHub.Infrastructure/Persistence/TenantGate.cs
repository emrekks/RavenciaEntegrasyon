using System.Linq.Expressions;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// "May this tenant run now?" in one place. A closed tenant (Tenant.Status Disabled, set by TenantLifecycleService.CloseAsync alone):
//   - the main lock: every call of a store's client or of the invoice provider's, a read as much as a write, first loads its connection's
//     credential in one of the seven *AuthenticationHandler.LoadAsync, and each of them asks EnsureOpenAsync before anything else. So a path
//     that forgets to ask still sends nothing. It throws and does not return "no credential": that is read as wrong credentials. A call that
//     is past it (one signing in before its write, the pages of one read) ends as it began;
//   - no job of it is leased or counted as waiting (JobLeaseService, QueueHealthService, LaneWaitMonitor ask in their SQL). A running read
//     loses its lease at its next heartbeat; a running write ends at the main lock or records the answer it waits for;
//   - whatever such a run could not do is no outcome of its job (JobLeaseService.CompleteAsync): the job waits with its try kept. The writes
//     that store "sent" before they send ask here first, so a request that never left is not kept as one with an unknown outcome;
//   - the loops that serve every tenant leave it out (OfOpenTenants), so nothing is queued for it and no alarm rings about its waiting jobs.
// A tenant that has no row is not closed: only a status somebody set closes one.
public static class TenantGate
{
    public const string ClosedCode = "TENANT_CLOSED";
    public const string ClosedSummary = "Çalışma alanı kapalı; işlem çalışma alanı yeniden açılınca devam eder.";
    // Tenant.Status as the database stores it, for raw SQL.
    public const string ClosedStatus = "DISABLED";

    public static Task<bool> IsClosedAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        db.Tenants.AsNoTracking().AnyAsync(tenant => tenant.Id == tenantId && tenant.Status == RecordStatus.Disabled, cancellationToken);

    // The tenants the loops serve.
    public static IQueryable<Tenant> OpenTenants(AppDbContext db) => db.Tenants.AsNoTracking().Where(tenant => tenant.Status != RecordStatus.Disabled);

    public static async Task EnsureOpenAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        if (await IsClosedAsync(db, tenantId, cancellationToken)) throw new TenantClosedException(tenantId);
    }

    // The rows whose tenant is not closed; a row of no tenant (the installation's own) stays.
    public static IQueryable<T> OfOpenTenants<T>(this IQueryable<T> rows, AppDbContext db) where T : class
    {
        var row = Expression.Parameter(typeof(T), "row");
        var tenantId = Expression.Convert(Expression.Property(row, TenantQueryFilter.TenantIdName), typeof(Guid?));
        Expression<Func<Guid?, bool>> open = id => !db.Tenants.Any(tenant => tenant.Id == id && tenant.Status == RecordStatus.Disabled);
        var body = new ReplaceParameter(open.Parameters[0], tenantId).Visit(open.Body);
        return rows.Where(Expression.Lambda<Func<T, bool>>(body, row));
    }

    private sealed class ReplaceParameter(ParameterExpression from, Expression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}

// Thrown by the main lock and by the writes that ask before they store "sent". The worker hands the job back without spending its attempt; a
// request still running answers TENANT_CLOSED.
public sealed class TenantClosedException(Guid tenantId) : Exception($"Tenant {tenantId} is closed.")
{
    public Guid TenantId { get; } = tenantId;
}
