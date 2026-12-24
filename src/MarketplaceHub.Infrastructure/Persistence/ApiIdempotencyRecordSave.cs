using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// How a keyed request's outcome reaches its row (IdempotencyMiddleware): with everything the request still tracks, in one save. An endpoint
// that dropped everything tracked (ChangeTracker.Clear: the credential save, the jobs and invoices a request runs itself) dropped the record
// too, so its row is then written by its id. The record is never attached again: a panel reset deletes these rows, and a row that is gone is
// nothing to write, not a failure of a request that succeeded.
public static class ApiIdempotencyRecordSave
{
    public static async Task SaveAsync(DbContext db, ApiIdempotencyRecord record)
    {
        try { await db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateConcurrencyException exception) when (exception.Entries.Count > 0 && exception.Entries.All(entry => ReferenceEquals(entry.Entity, record)))
        {
            db.Entry(record).State = EntityState.Detached;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        if (db.Entry(record).State != EntityState.Detached) return;
        await db.Set<ApiIdempotencyRecord>().Where(x => x.TenantId == record.TenantId && x.Id == record.Id).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.State, record.State)
            .SetProperty(x => x.ExpiresAt, record.ExpiresAt)
            .SetProperty(x => x.ResponseStatus, record.ResponseStatus)
            .SetProperty(x => x.ResponseBody, record.ResponseBody)
            .SetProperty(x => x.ResponseContentType, record.ResponseContentType)
            .SetProperty(x => x.ResponseETag, record.ResponseETag)
            .SetProperty(x => x.ResponseLocation, record.ResponseLocation), CancellationToken.None);
    }
}
