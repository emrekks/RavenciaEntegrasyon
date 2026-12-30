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
        // Held until the end: a firm that is being closed ends its sessions, this one among them.
        if (await TenantReopening.Locked(db, tenantId).AsNoTracking().SingleOrDefaultAsync(cancellationToken) is not { } tenant) return (PlatformSupportEntry.NotFound, null);
        if (tenant.Status != RecordStatus.Active) return (PlatformSupportEntry.Closed, null);
        if (await PlatformTenantService.IsOwnAsync(db, tenantId, cancellationToken)) return (PlatformSupportEntry.Own, null);
        var now = timeProvider.GetUtcNow();
        // One firm at a time.
        await db.UserSessions.AcrossTenants("UserSession@SupportSessionService.EnterAsync").Where(session => session.UserId == userId && session.SupportOfSessionId != null && session.State != SessionState.Revoked)
            .ExecuteUpdateAsync(set => set.SetProperty(session => session.State, SessionState.Revoked).SetProperty(session => session.RevokedAt, now), cancellationToken);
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
    // token gives nothing a second time. It works after the hour too, as long as his own session is still good. Null: it is not.
    public async Task<(UserSession Own, string Token)?> EndAsync(string supportToken, Func<UserSession, DateTimeOffset, DateTimeOffset> idleExpiry, string correlationId, CancellationToken cancellationToken)
    {
        var hash = hasher.Hash(supportToken);
        UserSession? support;
        await using (var scope = scopes.CreateAsyncScope())
            support = await scope.ServiceProvider.GetRequiredService<AppDbContext>().UserSessions.AcrossTenants("UserSession@SupportSessionService.EndAsync").AsNoTracking()
                .SingleOrDefaultAsync(session => session.TokenHash == hash && session.SupportOfSessionId != null, cancellationToken);
        if (support is not { TenantId: { } firm, SupportOfSessionId: { } ownId }) return null;
        var now = timeProvider.GetUtcNow();
        await using (var scope = scopes.CreateTenantScope(firm))
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var spent = hasher.Hash(TokenHasher.NewToken());
            var over = support.RevokedAt ?? (support.ExpiresAt < now ? support.ExpiresAt : now);
            if (await db.UserSessions.Where(session => session.Id == support.Id && session.TokenHash == hash)
                .ExecuteUpdateAsync(set => set.SetProperty(session => session.State, SessionState.Revoked).SetProperty(session => session.RevokedAt, over).SetProperty(session => session.TokenHash, spent), cancellationToken) == 0) return null;
            var minutes = Math.Max(1, (int)Math.Round((over - support.IssuedAt).TotalMinutes));
            TenantLifecycleService.Audit(db, firm, support.UserId, TenantLifecycleService.SupportLeftAction, $"Yalnız baktı, {minutes} dakika kaldı.", correlationId, now);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var own = await OpenOwn(db, db.UserSessions.AcrossTenants("UserSession@SupportSessionService.EndAsync"), ownId, support.UserId, now).SingleOrDefaultAsync(cancellationToken);
            if (own is null) return null;
            var token = TokenHasher.NewToken();
            (own.TokenHash, own.LastSeenAt, own.ExpiresAt) = (hasher.Hash(token), now, idleExpiry(own, now));
            // Ended meanwhile, by a sign-out on another device: it stays ended.
            var given = await db.UserSessions.AcrossTenants("UserSession@SupportSessionService.EndAsync").Where(session => session.Id == ownId && session.State == SessionState.Active)
                .ExecuteUpdateAsync(set => set.SetProperty(session => session.TokenHash, own.TokenHash).SetProperty(session => session.LastSeenAt, now).SetProperty(session => session.ExpiresAt, own.ExpiresAt), cancellationToken);
            return given == 1 ? (own, token) : null;
        }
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

    // "Çıkış Yap" inside the firm's panel signs him out altogether.
    public static Task EndOwnAsync(AppDbContext db, UserSession support, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.UserSessions.AcrossTenants("UserSession@SupportSessionService.EndOwnAsync").Where(session => session.Id == support.SupportOfSessionId && session.UserId == support.UserId && session.State != SessionState.Revoked)
            .ExecuteUpdateAsync(set => set.SetProperty(session => session.State, SessionState.Revoked).SetProperty(session => session.RevokedAt, now), cancellationToken);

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
