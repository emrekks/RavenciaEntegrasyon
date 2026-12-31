using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// A button that reads a whole flow of a marketplace waits between two presses (plan 5.4): pressed again and again it would read faster
// than the pace its administrator gave the workspace. Every workspace but the installation's own (HostWorkspace), where a press runs
// as it always has. A flow read more than once an hour waits its own interval, every other one an hour; a read that failed does not
// count, and reading one order or return by its number is no flow read. The check and the new job are one step under one lock per
// connection, so two people pressing at the same moment open one job.
internal static class ManualReadWait
{
    public const string Code = "READ_TOO_SOON";
    public static readonly TimeSpan Slow = TimeSpan.FromHours(1);

    // jobType: the job the button opens; policyType: the flow whose interval it waits; sameFlow: whether an earlier job of that type
    // (its payload and dedup key) is the same read. answers: whether an open one of them does all the button asks for (a full read is not
    // answered by a smaller one; it is queued behind it); not given, every one does.
    public static async Task<ServiceResult<Guid>> QueueAsync(AppDbContext db, TimeProvider timeProvider, Guid tenantId, Guid connectionId, string jobType, string policyType,
        Func<string, string, bool> sameFlow, Func<Task<ServiceResult<Guid>>> queue, CancellationToken cancellationToken, Func<string, bool>? answers = null)
    {
        if (await HostWorkspace.IsHostAsync(db, tenantId, cancellationToken)) return await queue();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var key = $"manual-read:{connectionId:N}";
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", cancellationToken);
        var connection = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId)
            .Select(x => new { x.PlatformCode, x.DisplayName }).SingleOrDefaultAsync(cancellationToken);
        if (connection is null) return await queue();
        var now = timeProvider.GetUtcNow();
        var wait = await WaitAsync(db, tenantId, connectionId, connection.PlatformCode, policyType, cancellationToken);
        var since = now - wait;
        // The lists and the full reads of Verileri Çek were asked for by hand too.
        var initialSync = InitialSyncPrefix(connectionId);
        var earlier = (await db.IntegrationJobs.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == jobType && (x.TriggerType == "user" || x.JobDedupKey.StartsWith(initialSync))
                    && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled || x.Status == JobStatus.Succeeded && x.CreatedAt > since)
                    && (x.LastErrorCode == null || x.LastErrorCode != MarketplaceSyncExecutionLock.CoalescedCode))
                .Select(x => new { x.Id, x.Status, x.CreatedAt, x.PayloadJson, x.JobDedupKey }).ToListAsync(cancellationToken))
            .Where(x => sameFlow(x.PayloadJson, x.JobDedupKey)).OrderByDescending(x => x.CreatedAt).ToList();
        // Still open, a retry put off to a later hour included: that job is the answer, never a second one beside it.
        if (earlier.FirstOrDefault(x => x.Status != JobStatus.Succeeded && answers?.Invoke(x.PayloadJson) != false) is { } open) return ServiceResult<Guid>.Ok(open.Id);
        if (earlier.FirstOrDefault(x => x.Status == JobStatus.Succeeded) is { } done)
            return ServiceResult<Guid>.Fail(Code, Message(connection.DisplayName, done.CreatedAt + wait - now), 409);
        var queued = await queue();
        // A press answered with a scheduled job it hurried along counts as the press it is.
        if (queued.Succeeded)
            await db.IntegrationJobs.Where(x => x.TenantId == tenantId && x.Id == queued.Value && x.JobType == jobType && x.TriggerType != "user" && x.Status == JobStatus.Pending)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.TriggerType, "user"), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return queued;
    }

    public static string Message(string storeName, TimeSpan left) => $"{storeName} az önce okundu; {Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))} dakika sonra yeniden okunabilir.";

    // The stock and price control: started by hand it reads (or sends) the whole store, an hour between two starts.
    public static string ControlMessage(string storeName, TimeSpan left) =>
        $"{storeName} son bir saat içinde elle kontrol edildi; {Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))} dakika sonra yeniden başlatılabilir.";

    public static string OpeningMessage(string storeName, TimeSpan left) =>
        $"{storeName} son bir saat içinde {ActivationBootstrap.FullReadsAnHour} kez açıldı ve her seferinde baştan okundu; {Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))} dakika sonra yeniden açılabilir.";

    // The jobs of Verileri Çek (MarketplaceConnectionService.EnqueueInitialDataSyncAsync).
    public const string InitialSyncKeys = "manual-initial-sync:";
    public static string InitialSyncPrefix(Guid connectionId) => $"{InitialSyncKeys}{connectionId:N}:";

    // One order or return asked for by its number, or one order's invoice check: not the whole flow.
    public static bool ReadsOne(string payload) => Text(payload, "externalOrderId") is not null || Text(payload, "targetOrderId") is not null;

    // A true flag of a job's payload (a full read).
    public static bool Flag(string payload, string name)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }

    // A text of a job's payload; null when it has none, or an empty one.
    public static string? Text(string payload, string name)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 } text ? text : null;
        }
        catch (JsonException) { return null; }
    }

    private static async Task<TimeSpan> WaitAsync(AppDbContext db, Guid tenantId, Guid connectionId, string platformCode, string policyType, CancellationToken cancellationToken)
    {
        // Yayın Kontrolü and the category and brand lists have no pace of their own.
        if (policyType == ListingVerificationPolicy.ResourceType || policyType == "REFERENCE_DATA") return Slow;
        var seconds = await db.ConnectionSyncPolicies.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == policyType)
            .Select(x => (int?)x.IntervalSeconds).SingleOrDefaultAsync(cancellationToken) ?? SyncCadencePolicy.For(platformCode, policyType)?.MaximumSeconds ?? int.MaxValue;
        return seconds >= Slow.TotalSeconds ? Slow : TimeSpan.FromSeconds(Math.Max(30, seconds));
    }
}
