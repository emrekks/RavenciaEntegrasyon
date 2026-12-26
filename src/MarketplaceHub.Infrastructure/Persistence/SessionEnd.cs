namespace MarketplaceHub.Infrastructure.Persistence;

// What ending a user's sessions took with it; ToString is the audit wording (counts only, never a token).
public readonly record struct SessionEnd(int Sessions, int Phones)
{
    public override string ToString() => $"sessions-revoked={Sessions}; phones-removed={Phones}";

    // The person (UserSessionStore), an administrator (Ayarlar › Kullanıcılar) or the host's break-glass command has just ended these sessions of one user, in the same
    // transaction: the phones they registered go after them, so a registration under way is either refused or removed
    // (PushSettingsService.RegisterDeviceAsync). The caller finds and ends the sessions itself, so whether that is one workspace or all of
    // them stands in its own queries (TenantFilterShadowKnownPaths), and names them by id: a session opened meanwhile keeps its phone.
    public static async Task<SessionEnd> WithPhonesAsync(AppDbContext db, Guid userId, IReadOnlyCollection<Guid> sessionIds, int ended, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Sessions and their phones end inside the caller's transaction.");
        return new(ended, await PushDeviceStore.RemoveForSessionsAsync(db, userId, sessionIds, cancellationToken));
    }
}
