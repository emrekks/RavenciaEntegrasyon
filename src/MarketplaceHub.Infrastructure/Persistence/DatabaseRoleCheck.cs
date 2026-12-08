using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// Audit SEC-001 (VERITABANI-DAGITIM-1): API and Worker should log in as the least-privilege role marketplacehub_app, not
// the image's superuser (docs/RUNBOOK-GERI-ALMA.md section 7). Once at start the role in use is written to the log, as a
// warning while it is a superuser. Never stops the host: a failed check is a warning too.
public sealed class DatabaseRoleCheck(IServiceScopeFactory scopes, ILogger<DatabaseRoleCheck> logger) : BackgroundService
{
    public sealed class Role
    {
        public string Name { get; set; } = "";
        public bool IsSuperuser { get; set; }
    }

    internal const string Query = """SELECT current_user::text AS "Name", r.rolsuper AS "IsSuperuser" FROM pg_roles r WHERE r.rolname = current_user""";

    public static async Task<Role?> ReadAsync(AppDbContext db, CancellationToken cancellationToken) =>
        (await db.Database.SqlQueryRaw<Role>(Query).ToListAsync(cancellationToken)).SingleOrDefault();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var role = await ReadAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), stoppingToken);
            if (role is null)
                logger.LogWarning("Database role check: the connection's role was not found in pg_roles");
            else if (role.IsSuperuser)
                logger.LogWarning("Database role check: connected as {Role}, a SUPERUSER; switch to marketplacehub_app (docs/RUNBOOK-GERI-ALMA.md section 7)", role.Name);
            else
                logger.LogInformation("Database role check: connected as {Role} (not a superuser)", role.Name);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Database role check could not run");
        }
    }
}
