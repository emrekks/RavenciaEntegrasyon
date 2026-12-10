using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The tenant's stored settings documents (identity.tenant_settings, one row per tenant and key) for the API's settings pages
// (ARC-004): read one, or change one on the request's own context (the idempotency record of the same request is saved with it).
// Every read and every write is filtered by the tenant id it is given. The pages decide the If-Match rule and the answer;
// this holds the row.
public sealed class TenantSettingStore(AppDbContext db, TimeProvider timeProvider)
{
    public Task<TenantSetting?> ReadAsync(Guid tenantId, string key, CancellationToken cancellationToken) =>
        db.TenantSettings.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Key == key, cancellationToken);

    public Task<TenantSetting?> FindForWriteAsync(Guid tenantId, string key, CancellationToken cancellationToken) =>
        db.TenantSettings.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Key == key, cancellationToken);

    // The first save inserts version 1; a later one replaces the value and takes the next version. Nothing is saved yet.
    public TenantSetting Put(TenantSetting? setting, Guid tenantId, string key, string valueJson)
    {
        if (setting is null)
        {
            setting = new TenantSetting { TenantId = tenantId, Key = key, ValueJson = valueJson, UpdatedAt = timeProvider.GetUtcNow(), Version = 1 };
            db.TenantSettings.Add(setting);
        }
        else
        {
            setting.ValueJson = valueJson;
            setting.UpdatedAt = timeProvider.GetUtcNow();
            setting.BumpVersion();
        }

        return setting;
    }

    // Two first saves of the same setting at once both insert (the second hits the primary key), and two
    // updates of one version both pass the If-Match check (the second hits the version token): the loser is
    // told so (false) instead of a 500.
    public async Task<bool> TrySaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException exception) when (exception is DbUpdateConcurrencyException || IsUniqueViolation(exception))
        {
            // The refused row must not be saved again with the idempotency record.
            foreach (var entry in db.ChangeTracker.Entries<TenantSetting>().ToList()) entry.State = EntityState.Detached;
            return false;
        }
    }

    public static bool IsUniqueViolation(DbUpdateException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation }) return true;
        return false;
    }
}
