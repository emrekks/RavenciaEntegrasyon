using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// "May this tenant run now?" in one place. A closed tenant (Tenant.Status Disabled, set by TenantLifecycleService.CloseAsync alone):
//   - the main lock: every call of a store's client or of the invoice provider's, a read as much as a write, first loads its connection's
//     credential in one of the seven *AuthenticationHandler.LoadAsync, and each of them asks EnsureOpenAsync before anything else. So a path
//     that forgets to ask still sends nothing. It throws and does not return "no credential": that is read as wrong credentials. A call that
//     is past it (one signing in before its write, the pages of one read, the items of one write) ends as it began;
//   - no job of it is leased or counted as waiting (JobLeaseService, QueueHealthService, LaneWaitMonitor ask in their SQL). A running read
//     loses its lease at its next heartbeat; a running write ends at the main lock or records the answer it waits for;
//   - what the closing kept such a run from doing is no outcome of its job (IsStopOfClosing, ClosedTenantJobs): the job waits
//     with its try kept; what the marketplace answered stands. The writes that store "sent" before they send ask here first and then run to
//     their end (BeginWriteAsync), so a request that never left is not kept as one with an unknown outcome, nor an answer lost;
//   - the loops that serve every tenant leave it out (OfOpenTenants), so nothing is queued for it and no alarm rings about its waiting jobs.
// A tenant that has no row is not closed: only a status somebody set closes one.
public static class TenantGate
{
    public const string ClosedCode = "TENANT_CLOSED";
    public const string ClosedSummary = "Çalışma alanı kapalı; işlem çalışma alanı yeniden açılınca devam eder.";
    // The results by which a run says that a closing kept it from starting: the stores are passive from then on, and the gates that read that
    // name it differently. Nothing was sent under any of them.
    private static readonly HashSet<string> StopsOfClosing = new(StringComparer.Ordinal)
    {
        ClosedCode, "CONNECTION_INACTIVE", "SHOPIFY_CONNECTION_INACTIVE", "EXTERNAL_WRITES_DISABLED", "EXTERNAL_WRITE_POLICY_DISABLED",
        "PRODUCT_IMPORT_CONNECTION_NOT_ELIGIBLE", "CATALOG_STRUCTURE_NOT_SUPPORTED"
    };

    public static bool IsStopOfClosing(string? errorCode) => errorCode is not null && StopsOfClosing.Contains(errorCode);

    // Tenant.Status as the database stores it, for raw SQL.
    public const string ClosedStatus = "DISABLED";

    public static Task<bool> IsClosedAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        db.Tenants.AsNoTracking().AnyAsync(tenant => tenant.Id == tenantId && tenant.Status == RecordStatus.Disabled, cancellationToken);

    // The tenants the loops serve.
    public static IQueryable<Tenant> OpenTenants(AppDbContext db) => db.Tenants.AsNoTracking().Where(tenant => tenant.Status != RecordStatus.Disabled);

    // Not asked again within a write that is under way (BeginWriteAsync).
    public static async Task EnsureOpenAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        if (db.WritesUnderWay > 0) return;
        if (await IsClosedAsync(db, tenantId, cancellationToken)) throw new TenantClosedException(tenantId);
    }

    // Asked once, right before a write records that it is sent; from there to the disposal the write runs to its end whatever is closed
    // meanwhile: the request leaves, the marketplace's state is read back and its answer is recorded. So a record of a send always has a
    // request behind it, and an answer is never lost to a refused read-back (AsTheWriteFoundIt). It holds for this context, which the adapters of the scope share.
    public static async Task<IDisposable> BeginWriteAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        await EnsureOpenAsync(db, tenantId, cancellationToken);
        db.WritesUnderWay++;
        return new WriteUnderWay(db);
    }

    // The last calls for a closed tenant that is being deleted for good: its webhooks are removed at the marketplaces (TenantDeletionService).
    // Everything the context sends until the disposal passes the lock, so nothing else is done in it.
    internal static IDisposable BeginFarewell(AppDbContext db)
    {
        db.WritesUnderWay++;
        return new WriteUnderWay(db);
    }

    // The connection a client of the scope just loaded, untracked. A closing makes the stores passive in the same transaction, and every client
    // refuses a passive store under a code of its own; within a write that is under way it gets the store as the write found it. A store
    // somebody made passive by hand carries no such status, one on its way back after the reopening a ReopenState: both are refused as before.
    [return: NotNullIfNotNull(nameof(connection))]
    public static PlatformConnection? AsTheWriteFoundIt(AppDbContext db, PlatformConnection? connection)
    {
        if (db.WritesUnderWay > 0 && connection is { ReopenState: null, StatusBeforeTenantClose: { } before }) connection.Status = before;
        return connection;
    }

    private sealed class WriteUnderWay(AppDbContext db) : IDisposable
    {
        private bool ended;
        public void Dispose()
        {
            if (ended) return;
            ended = true;
            db.WritesUnderWay--;
        }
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
