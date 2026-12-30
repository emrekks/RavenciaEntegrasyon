using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Paneline Gir": the platform administrator opens a firm's panel and looks at it (SupportView: nothing is changed there). It is a session of
// its own (UserSession.SupportOfSessionId): his account, the firm's workspace, an hour at most. It makes him no member of the firm, asks for no
// password of its owner, and is recorded in the firm's history and told in its bell. The browser's one cookie carries it in place of his own
// session, which waits (ScreenAccount keeps his other tabs out of the firm's panel) and is given back at the end.
public sealed class SupportSessionService(IServiceScopeFactory scopes, TimeProvider timeProvider, IConfiguration configuration, TokenHasher hasher)
{
    public const string EnabledKey = "Platform:SupportSessionEnabled";
    public static readonly TimeSpan Length = TimeSpan.FromHours(1);
    // How far back an entry looks for an earlier look whose end nobody recorded.
    private static readonly TimeSpan RecordedWithin = TimeSpan.FromDays(30);
    public const string NoticeTitle = "Yazılımın Yöneticisi Panelinize Girdi";
    private static readonly TimeZoneInfo Istanbul = TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul");

    public static bool IsOn(IConfiguration configuration) => configuration.GetValue(EnabledKey, false);

    // idle: how long it may go unused (SessionLifetime.SupportIdle). ownSession: the session he asks from; the new one ends with it.
    public async Task<(PlatformSupportEntry Outcome, string? Token)> EnterAsync(Guid tenantId, Guid userId, Guid ownSession, long sessionVersion, TimeSpan idle, string reason, string correlationId, CancellationToken cancellationToken)
    {
        if (!IsOn(configuration)) return (PlatformSupportEntry.IsOff, null);
        await using var scope = scopes.CreateTenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // His entries wait for each other, from whichever browser: he looks at one firm at a time.
        var one = $"support-session:{userId:N}";
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({one}, 0))", cancellationToken);
        // Held until the end: a firm that is being closed ends its sessions, this one among them.
        if (await TenantReopening.Locked(db, tenantId).AsNoTracking().SingleOrDefaultAsync(cancellationToken) is not { } tenant) return (PlatformSupportEntry.NotFound, null);
        if (tenant.Status != RecordStatus.Active) return (PlatformSupportEntry.Closed, null);
        if (await PlatformTenantService.IsOwnAsync(db, tenantId, cancellationToken)) return (PlatformSupportEntry.Own, null);
        var now = timeProvider.GetUtcNow();
        // The look before this one ends, and every earlier one that ended without going back (a browser only closed, a password change) is
        // recorded now. Its cookie still gives his own session back.
        var since = now - RecordedWithin;
        foreach (var look in await db.UserSessions.AcrossTenants("UserSession@SupportSessionService.EnterAsync").AsNoTracking()
                     .Where(session => session.UserId == userId && session.SupportOfSessionId != null && (session.State != SessionState.Revoked || session.IssuedAt > since)).ToListAsync(cancellationToken))
            await ReplaceAsync(look, now, cancellationToken);
        var token = TokenHasher.NewToken();
        db.UserSessions.Add(new UserSession
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            TenantId = tenantId,
            State = SessionState.Active,
            TokenHash = hasher.Hash(token),
            SessionVersion = sessionVersion,
            IssuedAt = now,
            LastSeenAt = now,
            ExpiresAt = now + idle,
            AbsoluteExpiresAt = now + Length,
            SupportOfSessionId = ownSession
        });
        TenantLifecycleService.Audit(db, tenantId, userId, TenantLifecycleService.SupportEnteredAction, reason, correlationId, now);
        await db.SaveChangesAsync(cancellationToken);
        await TellAsync(scope.ServiceProvider, db, tenantId, userId, reason, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (PlatformSupportEntry.Done, token);
    }

    // Gives the administrator's own session back, with a new token, for the support session the browser's cookie names; that one is over and its
    // token gives nothing a second time. It works after the hour too, as long as his own session is still good. Null: it is not. Once begun it
    // is finished, also for a browser that has gone: half of it would leave his own session open with nobody holding its token.
    public Task<(UserSession Own, string Token)?> EndAsync(string supportToken, Func<UserSession, DateTimeOffset, DateTimeOffset> idleExpiry) =>
        SpendAsync(supportToken, async (db, support, now) =>
        {
            var ownSessions = db.UserSessions.AcrossTenants("UserSession@SupportSessionService.EndAsync");
            if (await OpenOwn(db, ownSessions, support.SupportOfSessionId!.Value, support.UserId, now).SingleOrDefaultAsync() is not { } own) return null;
            var token = TokenHasher.NewToken();
            (own.TokenHash, own.LastSeenAt, own.ExpiresAt) = (hasher.Hash(token), now, idleExpiry(own, now));
            // Ended meanwhile, by a sign-out on another device: it stays ended.
            var given = await ownSessions.Where(session => session.Id == own.Id && session.State == SessionState.Active)
                .ExecuteUpdateAsync(set => set.SetProperty(session => session.TokenHash, own.TokenHash).SetProperty(session => session.LastSeenAt, now).SetProperty(session => session.ExpiresAt, own.ExpiresAt));
            return given == 1 ? ((UserSession Own, string Token)?)(own, token) : null;
        });

    // "Çıkış Yap" inside the firm's panel, or once the look at it is over, signs him out altogether. Nothing happens when the cookie names no
    // support session. The record of his own session is written in his own workspace's scope.
    public async Task SignOutAsync(string supportToken, Action<AppDbContext, UserSession, DateTimeOffset> record)
    {
        var over = await SpendAsync(supportToken, async (db, support, now) =>
        {
            var ownSessions = db.UserSessions.AcrossTenants("UserSession@SupportSessionService.SignOutAsync");
            var own = await ownSessions.AsNoTracking().SingleOrDefaultAsync(session => session.Id == support.SupportOfSessionId && session.UserId == support.UserId && session.State != SessionState.Revoked);
            if (own is not null) await ownSessions.Where(session => session.Id == own.Id).ExecuteUpdateAsync(set => set.SetProperty(session => session.State, SessionState.Revoked).SetProperty(session => session.RevokedAt, now));
            return own;
        });
        if (over is null) return;
        await using var scope = over.TenantId is { } workspace ? scopes.CreateTenantScope(workspace) : scopes.CreateAsyncScope();
        var ownDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        record(ownDb, over, timeProvider.GetUtcNow());
        await ownDb.SaveChangesAsync();
    }

    private async Task<T?> SpendAsync<T>(string supportToken, Func<AppDbContext, UserSession, DateTimeOffset, Task<T?>> then)
    {
        var hash = hasher.Hash(supportToken);
        UserSession? support;
        await using (var scope = scopes.CreateAsyncScope())
            support = await scope.ServiceProvider.GetRequiredService<AppDbContext>().UserSessions.AcrossTenants("UserSession@SupportSessionService.SpendAsync").AsNoTracking()
                .SingleOrDefaultAsync(session => session.TokenHash == hash && session.SupportOfSessionId != null);
        if (support is not { TenantId: { } firm }) return default;
        var now = timeProvider.GetUtcNow();
        await using var firmScope = scopes.CreateTenantScope(firm);
        var db = firmScope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var spent = hasher.Hash(TokenHasher.NewToken());
        if (await db.UserSessions.Where(session => session.Id == support.Id && session.TokenHash == hash)
            .ExecuteUpdateAsync(set => set.SetProperty(session => session.State, SessionState.Revoked).SetProperty(session => session.RevokedAt, support.RevokedAt ?? now).SetProperty(session => session.TokenHash, spent)) == 0) return default;
        await LeftAsync(db, support, now, CancellationToken.None);
        await db.SaveChangesAsync();
        var answer = await then(db, support, now);
        await transaction.CommitAsync();
        return answer;
    }

    // In a scope of its own: it is in its own firm's workspace, and so is the record.
    private async Task ReplaceAsync(UserSession look, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(look.TenantId!.Value);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.UserSessions.Where(session => session.TenantId == look.TenantId && session.Id == look.Id && session.State != SessionState.Revoked)
            .ExecuteUpdateAsync(set => set.SetProperty(session => session.State, SessionState.Revoked).SetProperty(session => session.RevokedAt, now), cancellationToken);
        // A moment before the entry, which may stand in the same firm's history.
        await LeftAsync(db, look, now.AddMilliseconds(-1), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    // Once for each look, in its firm's history: when it ended, its time running out at the latest, and how long it was.
    private static async Task LeftAsync(AppDbContext db, UserSession look, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (firm, id) = (look.TenantId!.Value, look.Id.ToString("N"));
        if (await db.AuditLogs.AnyAsync(row => row.TenantId == firm && row.Action == TenantLifecycleService.SupportLeftAction && row.CorrelationId == id, cancellationToken)) return;
        var over = new[] { look.RevokedAt ?? now, look.ExpiresAt, look.AbsoluteExpiresAt, now }.Min();
        if (over <= look.IssuedAt) over = look.IssuedAt.AddMilliseconds(1);
        var minutes = Math.Max(1, (int)Math.Round((over - look.IssuedAt).TotalMinutes));
        TenantLifecycleService.Audit(db, firm, look.UserId, TenantLifecycleService.SupportLeftAction, $"Yalnız baktı, {minutes} dakika kaldı.", id, over);
    }

    // Whether the session it was opened from is still good and its firm still open, asked with every request of a support session.
    public static Task<bool> IsGoodAsync(AppDbContext db, UserSession support, DateTimeOffset now, CancellationToken cancellationToken) =>
        OpenOwn(db, db.UserSessions.AcrossTenants("UserSession@SupportSessionService.IsGoodAsync"), support.SupportOfSessionId!.Value, support.UserId, now)
            .AnyAsync(own => db.Tenants.Any(tenant => tenant.Id == support.TenantId && tenant.Status == RecordStatus.Active), cancellationToken);

    // Looking at the firm is using the panel: his own session does not run out of its idle time meanwhile.
    public static async Task KeepOwnAsync(AppDbContext db, UserSession support, Func<UserSession, DateTimeOffset, DateTimeOffset> idleExpiry, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await OpenOwn(db, db.UserSessions.AcrossTenants("UserSession@SupportSessionService.KeepOwnAsync"), support.SupportOfSessionId!.Value, support.UserId, now).SingleOrDefaultAsync(cancellationToken) is not { } own) return;
        var expires = idleExpiry(own, now);
        await db.UserSessions.AcrossTenants("UserSession@SupportSessionService.KeepOwnAsync").Where(session => session.Id == own.Id && session.State == SessionState.Active)
            .ExecuteUpdateAsync(set => set.SetProperty(session => session.LastSeenAt, now).SetProperty(session => session.ExpiresAt, expires), cancellationToken);
    }

    private static IQueryable<UserSession> OpenOwn(AppDbContext db, IQueryable<UserSession> sessions, Guid id, Guid userId, DateTimeOffset now) =>
        from session in sessions.AsNoTracking()
        join user in db.Users.AsNoTracking() on session.UserId equals user.Id
        where session.Id == id && session.UserId == userId && session.State == SessionState.Active && session.SupportOfSessionId == null && session.ExpiresAt > now && session.AbsoluteExpiresAt > now
            && session.SessionVersion == user.SessionVersion && user.Status == "ACTIVE"
        select session;

    // Every owner and administrator of the firm finds it in the bell, with who, when and why.
    private static async Task TellAsync(IServiceProvider services, AppDbContext db, Guid tenantId, Guid userId, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var who = await db.Users.AsNoTracking().Where(user => user.Id == userId).Select(user => user.DisplayName).SingleAsync(cancellationToken);
        var at = TimeZoneInfo.ConvertTime(now, Istanbul).ToString("d MMMM yyyy HH:mm", CultureInfo.GetCultureInfo("tr-TR"));
        var notice = CatalogText.Truncate($"{(string.IsNullOrWhiteSpace(who) ? "Yazılımın yöneticisi" : who)}, {at} (TSİ). En çok 1 saat bakar, hiçbir şeyi değiştiremez. Neden: {reason}", 1000);
        var told = await db.TenantMemberships.AsNoTracking().Where(member => member.TenantId == tenantId && member.Status == RecordStatus.Active && (member.Role == MembershipRole.Owner || member.Role == MembershipRole.Administrator))
            .Select(member => member.UserId).ToListAsync(cancellationToken);
        var bell = services.GetRequiredService<IPanelNotificationService>();
        foreach (var member in told)
            await bell.SaveAsync(tenantId, member, [new PanelNotificationInput($"{PanelNotificationPolicy.SecurityKeyPrefix}support-entry:{now.ToUnixTimeSeconds()}:{member:N}", PanelNotificationSeverities.Warning, "ACCOUNT", NoticeTitle, notice)],
                cancellationToken);
    }
}

public enum PlatformSupportEntry { Done, NotFound, Own, Closed, IsOff }
