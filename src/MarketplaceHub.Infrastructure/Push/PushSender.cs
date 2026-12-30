using System.Data.Common;
using System.Security.Cryptography;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Push;

// Claimed: notices looked at for the first time, told or not. Queued: pushes made of them. Dropped: pushes given up.
public sealed record PushPassResult(int Claimed, int Queued, int Sent, int Dropped);

// Tells the server's new notices (the allow-listed keys of PushKinds) to the phones of the people who see them in the bell. The scheduler
// leader's loop runs a pass every 15 seconds. It only reads ops.panel_notifications.
// - Once: a notice is claimed once in its life (ops.push_claims, one row per notice id), so a refreshed or reopened notice, a second
//   worker or a notice that was only a warning at first never rings again. The claim and its deliveries are one transaction.
// - A push is marked SENDING before it goes out and is never taken again from there: after a crash one push may be lost, none doubles.
// - One key of the installation signs every tenant's pushes (ApnsKey). Without it nothing is claimed and nothing sent; a notice that is
//   older than Lookback when a key is installed is never pushed.
// - Per tenant: every tenant with a phone has its turn, and one whose turn fails does not stop the others.
// - A phone whose session was ended gets nothing and its row goes, at the start of its tenant's turn; an expired session, or none on
//   record, keeps its phone (PushDeviceStore.OfEndedSessions).
// - Per APNs host: a host that refuses the key is left alone for 15 minutes; the phones of the other host go on. While every host a
//   tenant's phones need is paused, nothing is claimed either, so the notices of the pause arrive as one burst.
// - One pass at a time in a worker: a second one returns at once.
public sealed class PushSender(AppDbContext db, ApnsClients clients, TimeProvider timeProvider, ILogger<PushSender> logger)
{
    // Also how long a waiting push stays worth sending: after an outage or a long refusal no old burst reaches the phone.
    internal static readonly TimeSpan Lookback = TimeSpan.FromHours(2);
    internal const int ClaimLimit = 500;
    // Apple allows many streams on a connection once it has seen a valid token; ten at once is far below it.
    internal const int Parallel = 10;
    private const int RoundsPerPass = 20;
    private const int MaximumAttempts = 3;
    private const string ActiveUser = "ACTIVE";

    private static readonly string[] KeyPrefixes = [.. PanelNotificationPolicy.ServerKeyPrefixes.Where(prefix => PushKinds.Of(prefix) is not null).Union(AdminNoticePolicy.KeyPrefixes)];

    private sealed record Waiting(Guid Id, Guid DeviceId, Guid NotificationId, string Kind, string Body, string Href, int AttemptCount, Guid? NoticeUserId);

    private sealed record Outgoing(Waiting Push, PushRecipient Recipient, ApnsMessage Message);

    private readonly record struct Settled(int Sent, int Dropped);

    public async Task<PushPassResult> RunPassAsync(CancellationToken ct)
    {
        using var pass = clients.TryStartPass();
        if (pass is null) return new(0, 0, 0, 0);
        if (!clients.HasKey)
        {
            if (clients.KeyProblemToLog() is { } problem) logger.LogWarning(ApnsKeyCheck.Message, problem);
            else if (clients.FirstPassWithoutAKey()) logger.LogInformation("Push notifications are off: no APNs key is installed on this server (deploy/scripts/install-apns-key.sh)");
            return new(0, 0, 0, 0);
        }
        // A push cannot outlive its phone, so the tenants with phones are also all that have pushes waiting.
        var tenants = await db.PushDevices.AcrossTenants("PushDevice@PushSender.RunPassAsync").AsNoTracking().Select(x => x.TenantId).Distinct().OrderBy(x => x).ToListAsync(ct);
        var (claimed, queued, sent, dropped) = (0, 0, 0, 0);
        foreach (var tenantId in tenants)
        {
            var turn = await TurnAsync(tenantId, ct);
            (claimed, queued, sent, dropped) = (claimed + turn.Claimed, queued + turn.Queued, sent + turn.Sent, dropped + turn.Dropped);
        }
        return new(claimed, queued, sent, dropped);
    }

    // One tenant's part of the pass. What its database reads and writes and its requests throw ends its turn and no other's.
    private async Task<PushPassResult> TurnAsync(Guid tenantId, CancellationToken ct)
    {
        using var part = db.ServeTenant(tenantId);
        try
        {
            var removed = await PushDeviceStore.RemoveOfEndedSessionsAsync(db, tenantId, ct);
            if (removed > 0) logger.LogInformation("Push notifications removed {Count} phone(s) of ended sessions of tenant {TenantId}", removed, tenantId);
            if (!await AnyHostOpenAsync(tenantId, ct)) return new(0, 0, 0, 0);
            var (claimed, queued) = await ClaimAsync(tenantId, ct);
            var settled = await SendDueAsync(tenantId, ct);
            return new(claimed, queued, settled.Sent, settled.Dropped);
        }
        catch (DbException exception)
        {
            return Failed(tenantId, exception);
        }
        catch (DbUpdateException exception)
        {
            return Failed(tenantId, exception);
        }
        catch (InvalidOperationException exception)
        {
            return Failed(tenantId, exception);
        }
        catch (CryptographicException exception)
        {
            return Failed(tenantId, exception);
        }
        // A library's own time limit, not the worker stopping.
        catch (OperationCanceledException exception) when (!ct.IsCancellationRequested)
        {
            return Failed(tenantId, exception);
        }
    }

    // Only the types are logged: a message could carry what the tenant's rows or a request hold.
    private PushPassResult Failed(Guid tenantId, Exception exception)
    {
        db.ChangeTracker.Clear();
        var inner = exception.GetBaseException();
        logger.LogError("Push notifications of tenant {TenantId} failed in this pass ({Error}, {Cause}); the other tenants go on", tenantId, exception.GetType().Name,
            inner is DbException { SqlState: { } state } ? $"{inner.GetType().Name} {state}" : inner.GetType().Name);
        return new(0, 0, 0, 0);
    }

    private string[] OpenHosts() => [.. PushEnvironments.All.Where(environment => clients.PausedUntil(environment) is null)];

    private async Task<bool> AnyHostOpenAsync(Guid tenantId, CancellationToken ct)
    {
        var open = OpenHosts();
        if (open.Length == PushEnvironments.All.Count) return true;
        return await db.PushDevices.AnyAsync(x => x.TenantId == tenantId && open.Contains(x.Environment), ct);
    }

    private async Task<(int Claimed, int Queued)> ClaimAsync(Guid tenantId, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var since = now - Lookback;
        var patterns = KeyPrefixes.Select(prefix => prefix + "%").ToArray();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // No time cursor: a notice's CreatedAt is when its transaction began, so one committed late is still found here.
        var ids = await db.Database.SqlQuery<Guid>($"""
            INSERT INTO ops.push_claims ("NotificationId", "TenantId", "ClaimedAt")
            SELECT n."Id", n."TenantId", {now} FROM ops.panel_notifications n
            WHERE n."TenantId" = {tenantId} AND n."CreatedAt" > {since} AND n."ClientKey" LIKE ANY({patterns})
              AND NOT EXISTS (SELECT 1 FROM ops.push_claims c WHERE c."NotificationId" = n."Id")
            ORDER BY n."CreatedAt", n."Id" LIMIT {ClaimLimit}
            ON CONFLICT ("NotificationId") DO NOTHING
            RETURNING "NotificationId" AS "Value"
            """).ToListAsync(ct);
        if (ids.Count == 0) return (0, 0);
        var rows = await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.Id))
            .Select(x => new { x.Id, x.ClientKey, x.Severity, x.UserId, x.PlatformCode, x.StoreName, x.Href, x.Payload, x.CreatedAt }).ToListAsync(ct);
        var notices = rows.Select(row => (Row: row, Kind: PushKinds.Of(row.ClientKey))).Where(x => x.Kind is not null && PushKinds.Qualifies(x.Kind, x.Row.Severity, x.Row.ClientKey))
            .Select(x => new PushNotice(x.Row.Id, x.Kind!, x.Row.UserId, x.Row.PlatformCode, x.Row.StoreName, AdminNoticePolicy.IsSharedBlock(x.Row.ClientKey) ? null : x.Row.Href, PushText.CountOf(x.Row.Payload), x.Row.CreatedAt,
                InvoiceProblemNoticePolicy.IsResultUnknownKey(x.Row.ClientKey), x.Kind == PushKinds.StockCheckDigest ? ReconcileDigestPolicy.PhoneText(x.Row.Payload)
                    : x.Kind == PushKinds.PlatformAlerts ? AdminNoticePolicy.PhoneWords(x.Row.ClientKey) : null)).ToList();
        var recipients = notices.Count == 0 ? [] : await RecipientsAsync(tenantId, ct);
        var deliveries = recipients.SelectMany(recipient => PushPlan.For(recipient, notices).Select(push => new PushDelivery
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            NotificationId = push.NotificationId,
            DeviceId = recipient.DeviceId,
            Kind = push.Kind,
            Body = push.Body,
            Href = push.Href,
            State = PushDeliveryStates.Pending,
            NextAttemptAt = now,
            CreatedAt = now
        })).ToList();
        db.PushDeliveries.AddRange(deliveries);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return (ids.Count, deliveries.Count);
    }

    // The tenant's phones whose owner may see its notices now: an active member with an active account, in an active tenant.
    // Without the phones of a session ended since the turn began; the next turn removes those.
    private async Task<IReadOnlyList<PushRecipient>> RecipientsAsync(Guid tenantId, CancellationToken ct)
    {
        var ended = PushDeviceStore.OfEndedSessions(db, tenantId).Select(x => x.Id);
        var managers = PanelNotificationService.AdministratorsWithPanel(db);
        var devices = await (from device in db.PushDevices.AsNoTracking().Where(x => x.TenantId == tenantId && !ended.Contains(x.Id))
                             join member in db.TenantMemberships.AsNoTracking().Where(x => x.TenantId == tenantId && x.Status == RecordStatus.Active) on device.UserId equals member.UserId
                             join user in db.Users.AsNoTracking().Where(x => x.Status == ActiveUser) on device.UserId equals user.Id
                             join tenant in db.Tenants.AsNoTracking().Where(x => x.Status == RecordStatus.Active) on device.TenantId equals tenant.Id
                             select new
                             {
                                 Device = device,
                                 member.Role,
                                 Workspace = tenant.DisplayName,
                                 Administers = managers.Contains(device.UserId)
                             }).ToListAsync(ct);
        if (devices.Count == 0) return [];
        var switches = (await db.PushKindPreferences.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync(ct))
            .GroupBy(x => x.UserId).ToDictionary(group => group.Key, group => group.ToDictionary(x => x.Kind, x => x.Enabled, StringComparer.Ordinal));
        return [.. devices.Select(x => new PushRecipient(x.Device.Id, x.Device.UserId, x.Device.DeviceToken, x.Device.Environment, x.Device.CreatedAt, x.Device.LastSeenAt, x.Role, x.Workspace,
            switches.GetValueOrDefault(x.Device.UserId) ?? [], x.Administers))];
    }

    private async Task<Settled> SendDueAsync(Guid tenantId, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var expired = now - Lookback;
        var (sent, dropped) = (0, await db.PushDeliveries.Where(x => x.TenantId == tenantId && x.State == PushDeliveryStates.Pending && x.CreatedAt < expired)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.State, PushDeliveryStates.Dropped).SetProperty(x => x.LastErrorCode, "EXPIRED"), ct));
        var badges = new Dictionary<Guid, int>();
        var warm = new HashSet<string>(StringComparer.Ordinal);
        for (var round = 0; round < RoundsPerPass; round++)
        {
            ct.ThrowIfCancellationRequested();
            // From here the round is finished even while the worker stops: a push that is SENDING is not sent again. It is short, at
            // most two or three request timeouts.
            var ids = await TakeAsync(tenantId, OpenHosts());
            if (ids.Count == 0) break;
            var (outgoing, unwanted) = await ReadAsync(tenantId, ids, badges);
            dropped += unwanted;
            var results = await SendAsync(outgoing, warm);
            var settled = await SettleAsync(tenantId, results);
            (sent, dropped) = (sent + settled.Sent, dropped + settled.Dropped);
            foreach (var host in results.Where(x => x.Result is null or { Outcome: ApnsOutcome.ProviderProblem }).GroupBy(x => x.Outgoing.Message.Environment))
                await PauseAsync(tenantId, host.Key, host.Select(x => x.Result?.Reason).FirstOrDefault(reason => reason is not null), [.. host.Select(x => x.Outgoing.Push.Id)]);
        }
        return new(sent, dropped);
    }

    // Reason null: the host was paused already, its pushes only go back.
    private async Task PauseAsync(Guid tenantId, string environment, string? reason, Guid[] pushes)
    {
        var until = reason is null ? clients.PausedUntil(environment) ?? timeProvider.GetUtcNow() : clients.Pause(environment);
        await PutBackAsync(tenantId, pushes, until);
        if (reason is not null)
            logger.LogError("APNs refused the push key for {Environment} ({Reason}); the pushes of every tenant to it wait until {Until:u}", environment, reason, until);
    }

    // The next waiting pushes to the phones of the open hosts, marked SENDING and committed before any request is made.
    private Task<List<Guid>> TakeAsync(Guid tenantId, string[] open)
    {
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        return db.Database.SqlQuery<Guid>($"""
            WITH due AS MATERIALIZED (
                SELECT waiting."Id" FROM ops.push_deliveries waiting JOIN ops.push_devices phone ON phone."Id" = waiting."DeviceId"
                WHERE waiting."TenantId" = {tenantId} AND waiting."State" = 'PENDING' AND waiting."NextAttemptAt" <= {now} AND phone."Environment" = ANY({open})
                ORDER BY waiting."NextAttemptAt", waiting."Id" LIMIT {Parallel} FOR UPDATE OF waiting SKIP LOCKED)
            UPDATE ops.push_deliveries push SET "State" = 'SENDING', "AttemptCount" = push."AttemptCount" + 1
            FROM due WHERE push."Id" = due."Id"
            RETURNING push."Id" AS "Value"
            """).ToListAsync(CancellationToken.None);
    }

    // Who gets it is read again: a role lost, a membership or session ended or a switch turned off since the push was made stops it.
    private async Task<(List<Outgoing> Outgoing, int Unwanted)> ReadAsync(Guid tenantId, List<Guid> ids, Dictionary<Guid, int> badges)
    {
        var pushes = await (from push in db.PushDeliveries.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.Id))
                            join notice in db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId) on push.NotificationId equals notice.Id
                            orderby push.CreatedAt, push.Id
                            select new Waiting(push.Id, push.DeviceId, push.NotificationId, push.Kind, push.Body, push.Href, push.AttemptCount, notice.UserId)).ToListAsync(CancellationToken.None);
        var recipients = (await RecipientsAsync(tenantId, CancellationToken.None)).ToDictionary(x => x.DeviceId);
        var outgoing = new List<Outgoing>();
        var unwanted = new List<Guid>();
        foreach (var push in pushes)
        {
            if (recipients.GetValueOrDefault(push.DeviceId) is not { } recipient || !recipient.Wants(push.Kind, push.NoticeUserId))
            {
                unwanted.Add(push.Id);
                continue;
            }
            if (!badges.TryGetValue(recipient.UserId, out var badge))
                badges[recipient.UserId] = badge = await PanelNotificationService.UnreadInBellAsync(db, tenantId, recipient.UserId, recipient.Elevated, timeProvider.GetUtcNow(), CancellationToken.None);
            outgoing.Add(new(push, recipient, new(recipient.DeviceToken, recipient.Environment, push.Id, push.Body, push.Href, push.Kind, badge, push.NotificationId)));
        }
        if (unwanted.Count > 0)
            await db.PushDeliveries.Where(x => x.TenantId == tenantId && unwanted.Contains(x.Id) && x.State == PushDeliveryStates.Sending)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.State, PushDeliveryStates.Dropped).SetProperty(x => x.LastErrorCode, "NOT_WANTED"), CancellationToken.None);
        return (outgoing, unwanted.Count);
    }

    // The first request to a host goes alone (APNs allows one stream until it has seen a valid token), the rest together. A null result
    // was not sent: the host is paused, or the first one showed that it refuses the key.
    private async Task<List<(Outgoing Outgoing, ApnsResult? Result)>> SendAsync(List<Outgoing> outgoing, HashSet<string> warm)
    {
        var results = new List<(Outgoing, ApnsResult?)>();
        foreach (var host in outgoing.GroupBy(x => x.Message.Environment))
        {
            var rest = host.ToList();
            if (clients.PausedUntil(host.Key) is not null)
            {
                results.AddRange(rest.Select(x => (x, (ApnsResult?)null)));
                continue;
            }
            var client = clients.For(host.Key);
            var refused = false;
            if (warm.Add(host.Key))
            {
                var first = await client.SendAsync(rest[0].Message, CancellationToken.None);
                results.Add((rest[0], first));
                rest.RemoveAt(0);
                refused = first.Outcome == ApnsOutcome.ProviderProblem;
            }
            if (refused) results.AddRange(rest.Select(x => (x, (ApnsResult?)null)));
            else results.AddRange(await Task.WhenAll(rest.Select(async x => (x, (ApnsResult?)await client.SendAsync(x.Message, CancellationToken.None)))));
        }
        return results;
    }

    // An answer about the key, or none, is not about the phone: SendDueAsync puts those pushes back.
    private async Task<Settled> SettleAsync(Guid tenantId, List<(Outgoing Outgoing, ApnsResult? Result)> results)
    {
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var (sent, dropped) = (0, 0);
        foreach (var (outgoing, result) in results)
        {
            switch (result?.Outcome)
            {
                case ApnsOutcome.Sent:
                    await CloseAsync(tenantId, outgoing.Push.Id, PushDeliveryStates.Sent, null);
                    sent++;
                    break;
                case ApnsOutcome.DeviceGone:
                    await RemoveDeviceAsync(tenantId, outgoing.Recipient, result, now);
                    await CloseAsync(tenantId, outgoing.Push.Id, PushDeliveryStates.Dropped, result.Reason);
                    dropped++;
                    break;
                case ApnsOutcome.Retry when outgoing.Push.AttemptCount < MaximumAttempts:
                    var next = now + RetryAfter(result.Reason, outgoing.Push.AttemptCount);
                    await Sending(tenantId, outgoing.Push.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.State, PushDeliveryStates.Pending)
                        .SetProperty(x => x.NextAttemptAt, next).SetProperty(x => x.LastErrorCode, result.Reason), CancellationToken.None);
                    break;
                case ApnsOutcome.Retry or ApnsOutcome.Rejected:
                    await CloseAsync(tenantId, outgoing.Push.Id, PushDeliveryStates.Dropped, result.Reason);
                    dropped++;
                    break;
            }
        }
        return new(sent, dropped);
    }

    // Apple: a 5xx answer may be tried again after 15 minutes. A network failure on our side is looked at sooner.
    private static TimeSpan RetryAfter(string? reason, int attempts) => reason is ApnsClient.NetworkReason or ApnsClient.TimeoutReason
        ? TimeSpan.FromMinutes(attempts == 1 ? 1 : 5)
        : TimeSpan.FromMinutes(attempts == 1 ? 15 : 30);

    private IQueryable<PushDelivery> Sending(Guid tenantId, Guid id) => db.PushDeliveries.Where(x => x.TenantId == tenantId && x.Id == id && x.State == PushDeliveryStates.Sending);

    private Task<int> CloseAsync(Guid tenantId, Guid id, string state, string? reason) =>
        Sending(tenantId, id).ExecuteUpdateAsync(set => set.SetProperty(x => x.State, state).SetProperty(x => x.LastErrorCode, reason), CancellationToken.None);

    // The phone goes unless it registered again since: after the moment APNs names (410), or since this pass read it.
    private async Task RemoveDeviceAsync(Guid tenantId, PushRecipient recipient, ApnsResult result, DateTimeOffset now)
    {
        var device = db.PushDevices.Where(x => x.TenantId == tenantId && x.Id == recipient.DeviceId);
        var gone = result.InvalidSince is { } since ? device.Where(x => x.LastSeenAt <= since) : device.Where(x => x.LastSeenAt == recipient.LastSeenAt);
        if (await gone.ExecuteDeleteAsync(CancellationToken.None) == 0)
            await device.ExecuteUpdateAsync(set => set.SetProperty(x => x.LastErrorCode, result.Reason).SetProperty(x => x.LastErrorAt, now), CancellationToken.None);
    }

    // A refused key is no attempt at the phone: the push waits with the attempts it had.
    private Task<int> PutBackAsync(Guid tenantId, Guid[] ids, DateTimeOffset until) =>
        db.PushDeliveries.Where(x => x.TenantId == tenantId && ids.Contains(x.Id) && x.State == PushDeliveryStates.Sending)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.State, PushDeliveryStates.Pending).SetProperty(x => x.AttemptCount, x => x.AttemptCount - 1).SetProperty(x => x.NextAttemptAt, until), CancellationToken.None);
}
