using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What ending a user's sessions from outside took with it; ToString is the audit wording (counts only, never a token).
public readonly record struct SessionEnd(int Sessions, int Phones)
{
    public override string ToString() => $"sessions-revoked={Sessions}; phones-removed={Phones}";

    // An administrator (Ayarlar › Kullanıcılar) or the host's break-glass command ends these sessions of one user: the sessions first and
    // then the phones they registered, in the caller's transaction, so a registration under way is either refused or removed
    // (PushSettingsService.RegisterDeviceAsync). The ids name the phones: a session opened meanwhile keeps its own.
    public static async Task<SessionEnd> ApplyAsync(AppDbContext db, Guid userId, IQueryable<UserSession> sessions, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Sessions and their phones end inside the caller's transaction.");
        var ids = await sessions.Where(x => x.UserId == userId && x.State != SessionState.Revoked).Select(x => x.Id).ToListAsync(cancellationToken);
        var ended = await sessions.Where(x => ids.Contains(x.Id) && x.State != SessionState.Revoked)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.State, SessionState.Revoked).SetProperty(x => x.RevokedAt, now), cancellationToken);
        return new(ended, await PushDeviceStore.RemoveForSessionsAsync(db, userId, ids, cancellationToken));
    }
}
