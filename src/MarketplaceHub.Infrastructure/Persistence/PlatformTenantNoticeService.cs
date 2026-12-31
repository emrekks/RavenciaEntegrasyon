using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Firmaya Bildir": a problem the workspace itself has to solve, told in the bell of its owners and administrators with a fixed text
// (PlatformTenantNotices) and a link to the place of the work. The problem must stand at that moment, and it is told once in twelve hours.
public sealed class PlatformTenantNoticeService(IServiceScopeFactory scopes, TimeProvider timeProvider, ISignInBlocks? blocks = null)
{
    public async Task<PlatformNoticeOutcome> SendAsync(Guid tenantId, string kind, Guid? connectionId, Guid actorUserId, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenantId);
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Held until the end: of two presses at once the second one finds the first one's notice.
        if (await TenantReopening.Locked(db, tenantId).SingleOrDefaultAsync(cancellationToken) is not { } tenant) return PlatformNoticeOutcome.NotFound;
        var now = timeProvider.GetUtcNow();
        var problem = (await PlatformTenantProblems.ReadAsync(db, tenant, blocks, now, cancellationToken, countOnly: true)).Problems.FirstOrDefault(line => line.Kind == kind && line.ConnectionId == connectionId && line.Notice is not null);
        if (problem is null || PlatformTenantNotices.Of(kind, connectionId, problem.PlatformCode, problem.Count, problem.Code) is not { } text) return PlatformNoticeOutcome.Over;
        if (problem.Notice!.SentAt is not null) return PlatformNoticeOutcome.ToldAlready;
        var told = await db.TenantMemberships.AsNoTracking().Where(member => member.TenantId == tenantId && member.Status == RecordStatus.Active && (member.Role == MembershipRole.Owner || member.Role == MembershipRole.Administrator))
            .Select(member => member.UserId).ToListAsync(cancellationToken);
        if (told.Count == 0) return PlatformNoticeOutcome.Nobody;
        var message = PlatformContact.After(text.Message, await PlatformContact.TextAsync(db, cancellationToken));
        var bell = services.GetRequiredService<IPanelNotificationService>();
        foreach (var member in told)
        {
            // A row of each person's own: a shared one would be written over by the next sending, and would reach people who cannot act on it.
            var key = $"{PlatformTenantNotices.KeyOf(kind, connectionId)}{now.ToUnixTimeMilliseconds()}:{member:N}";
            await bell.SaveAsync(tenantId, member,
                [new PanelNotificationInput(key, PanelNotificationSeverities.Warning, text.Category, text.Title, message, text.Href, PlatformTenantNotices.ActionLabel, problem.PlatformCode, problem.StoreName)],
                cancellationToken);
        }
        TenantLifecycleService.Audit(db, tenantId, actorUserId, TenantLifecycleService.NotifiedAction, text.Title, correlationId, now);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return PlatformNoticeOutcome.Done;
    }
}

public enum PlatformNoticeOutcome { Done, NotFound, Over, ToldAlready, Nobody }
