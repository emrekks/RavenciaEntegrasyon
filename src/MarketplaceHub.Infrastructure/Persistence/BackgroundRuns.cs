using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The shared steps of a background run's items (BackgroundRun, ReturnBulkActionJobHandler, BackgroundRunSweep): what the
// owner reviewed (the snapshot), what became of an item (its decision rows), closing it, and ending the run with its one
// notice. The run ends exactly once: the run row is locked, and the notice key is unique.
internal static class BackgroundRuns
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record SnapshotLine(Guid Id, decimal Quantity, string? RawStatus);
    private sealed record Snapshot(string Status, string? RawStatus, string? CustomerRequest, IReadOnlyList<SnapshotLine> Lines);

    // Z3 (review of 17 Dec 2026): the claim as the owner approved it, its status, the marketplace's status, what the customer
    // asked for and every line with its units and status. Its version is left out: a read that changed nothing moves it too.
    // Null when the claim is gone.
    public static async Task<string?> ReturnSnapshotAsync(AppDbContext db, Guid tenantId, Guid claimId, CancellationToken cancellationToken)
    {
        var claim = await db.ReturnClaims.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == claimId)
            .Select(x => new { x.Status, x.RawStatus, x.CustomerRequest }).SingleOrDefaultAsync(cancellationToken);
        if (claim is null) return null;
        var lines = (await db.ReturnLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.ClaimId == claimId)
                .Select(x => new SnapshotLine(x.Id, x.Quantity, x.RawStatus)).ToListAsync(cancellationToken))
            .OrderBy(x => x.Id).ToList();
        return JsonSerializer.Serialize(new Snapshot(claim.Status.ToString(), claim.RawStatus, claim.CustomerRequest, lines), Json);
    }

    // Z1: what became of an item, read from the decision rows of all its attempt keys.
    public static async Task<ReturnBulkVerdict> VerdictAsync(AppDbContext db, BackgroundRunItem item, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var prefix = ReturnBulkActionPolicy.ItemKeyPrefix(item.Id);
        var rows = await db.ReturnDecisions.AsNoTracking()
            .Where(x => x.TenantId == item.TenantId && x.ClaimId == item.SubjectId && x.IdempotencyKey.StartsWith(prefix))
            .Select(x => new { x.IdempotencyKey, x.Status, x.ErrorCode, x.CreatedAt })
            .ToListAsync(cancellationToken);
        var decisions = rows.Select(x => new ReturnBulkAttemptDecision(AttemptOf(x.IdempotencyKey, prefix), x.Status, x.ErrorCode, x.CreatedAt)).ToList();
        var status = await db.ReturnClaims.AsNoTracking().Where(x => x.TenantId == item.TenantId && x.Id == item.SubjectId)
            .Select(x => (ReturnClaimStatus?)x.Status).SingleOrDefaultAsync(cancellationToken);
        // M4: the claim and every decision row gone (a reset or a deleted connection took them): what was sent is not known
        // any more, so it is never told as "not sent".
        if (status is null && decisions.Count == 0) return ClaimGone;
        return ReturnBulkActionPolicy.Decide(decisions, item.Attempt, status is null or ReturnClaimStatus.Cancelled, now);
    }

    public static readonly ReturnBulkVerdict ClaimGone = new(ReturnBulkStep.Unknown, "RETURN_CLAIM_DELETED", "İade kaydı silindi; kararın sonucu bilinmiyor.");
    private const int PayloadReasonLength = 200;

    private static int AttemptOf(string key, string prefix) =>
        key.Length > prefix.Length + 1 && key[prefix.Length] == 'a' && int.TryParse(key.AsSpan(prefix.Length + 1), out var attempt) ? attempt : -1;

    // The units its decisions put back in stock (ReturnPendingStock: every restock carries "{decision key}:stock:{line}").
    public static async Task<decimal?> StockAddedAsync(AppDbContext db, BackgroundRunItem item, CancellationToken cancellationToken)
    {
        var prefix = ReturnBulkActionPolicy.ItemKeyPrefix(item.Id);
        return await db.ReturnStockDispositions.AsNoTracking()
            .Where(x => x.TenantId == item.TenantId && x.ClaimId == item.SubjectId && x.IdempotencyKey.StartsWith(prefix))
            .SumAsync(x => (decimal?)x.Quantity, cancellationToken);
    }

    // Closes an item by a terminal verdict (Succeeded, Failed, Unknown); message: the answer of the send that refused it, when
    // this run made one.
    public static async Task CloseAsync(AppDbContext db, BackgroundRunItem item, ReturnBulkVerdict verdict, string? message, DateTimeOffset now, CancellationToken cancellationToken)
    {
        item.Status = verdict.Step switch
        {
            ReturnBulkStep.Succeeded => BackgroundRunItemStatuses.Succeeded,
            ReturnBulkStep.Unknown => BackgroundRunItemStatuses.Unknown,
            _ => BackgroundRunItemStatuses.Failed
        };
        item.ErrorCode = verdict.Step == ReturnBulkStep.Succeeded ? null : Clip(verdict.Code, 100);
        item.Message = verdict.Step == ReturnBulkStep.Succeeded ? null : Clip(message ?? verdict.Message ?? ReturnBulkActionPolicy.FailedMessage(verdict.Code), 500);
        item.StockAdded = verdict.Step == ReturnBulkStep.Succeeded ? await StockAddedAsync(db, item, cancellationToken) : null;
        item.CompletedAt = now;
        item.BumpVersion();
    }

    private static string? Clip(string? text, int length) => text is null ? null : text.Length <= length ? text : text[..length];

    // Ends the run when none of its items is open: the run row is locked first, so of two jobs that close the last two items
    // at once only one writes the notice. False when the run is still going or already ended.
    public static async Task<bool> TryCompleteAsync(AppDbContext db, Guid tenantId, Guid runId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var run = (await db.Set<BackgroundRun>().FromSqlInterpolated($"""SELECT * FROM ops.background_runs WHERE "TenantId" = {tenantId} AND "Id" = {runId} FOR UPDATE""")
            .ToListAsync(cancellationToken)).SingleOrDefault();
        if (run is null || run.Status != BackgroundRunStatuses.Running) return false;
        var items = await db.Set<BackgroundRunItem>().AsNoTracking().Where(x => x.TenantId == tenantId && x.RunId == runId).ToListAsync(cancellationToken);
        if (items.Any(x => BackgroundRunItemStatuses.IsOpen(x.Status))) return false;
        run.Status = BackgroundRunStatuses.Completed;
        run.CompletedAt = now;
        WriteNotice(db, run, items, now, existing: null);
        run.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    // Writes the end notice (or, existing given, tells the new outcome in the same row: an item whose outcome was unknown
    // settled later). The run's ResultJson keeps what the notice said.
    public static void WriteNotice(AppDbContext db, BackgroundRun run, IReadOnlyList<BackgroundRunItem> items, DateTimeOffset now, PanelNotification? existing)
    {
        var approve = run.Kind == BackgroundRunKinds.ReturnBulkApprove;
        var ordered = items.OrderBy(x => x.CreatedAt).ThenBy(x => x.Label, StringComparer.Ordinal).ToList();
        var notice = BackgroundRunNoticeText.ForReturns(approve, ordered.Select(x => new BackgroundRunNoticeText.ItemOutcome(x.SubjectId, x.Label, x.Status, x.Message, x.StockAdded)).ToList());
        // Z-2: the bell keeps at most PanelNotificationPolicy.MaximumPayloadLength characters of a payload. The returns not done
        // come first, each reason cut to PayloadReasonLength; returns are left out from the end until it fits (the message
        // still counts them all).
        var subjects = ordered.OrderBy(x => x.Status == BackgroundRunItemStatuses.Failed ? 0 : x.Status == BackgroundRunItemStatuses.Unknown ? 1 : 2)
            .Take(BackgroundRunPolicy.NoticeNamedItems).Select(x => new
            {
                kind = "return",
                id = x.SubjectId,
                label = x.Label,
                href = $"/returns/{x.SubjectId}",
                result = x.Status == BackgroundRunItemStatuses.Succeeded ? "success" : x.Status == BackgroundRunItemStatuses.Failed ? "error" : "skipped",
                reason = x.Status == BackgroundRunItemStatuses.Succeeded ? null : Clip(x.Message, PayloadReasonLength)
            }).ToList();
        var platforms = items.Select(x => x.PlatformCode).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList();
        var operation = approve ? "Toplu iade kabulü" : "Toplu iade reddi";
        var payload = JsonSerializer.Serialize(new { operation, runId = run.Id, items = subjects }, Json);
        while (payload.Length > PanelNotificationPolicy.MaximumPayloadLength && subjects.Count > 0)
        {
            subjects.RemoveAt(subjects.Count - 1);
            payload = JsonSerializer.Serialize(new { operation, runId = run.Id, items = subjects }, Json);
        }
        run.ResultJson = JsonSerializer.Serialize(new { notice.Succeeded, notice.Failed, notice.Unknown, notice.StockAdded }, Json);
        var row = existing ?? new PanelNotification
        {
            Id = Guid.CreateVersion7(),
            TenantId = run.TenantId,
            UserId = null,
            ClientKey = BackgroundRunPolicy.NoticeKey(run.Id),
            Severity = notice.Severity,
            Category = "RETURN",
            Title = notice.Title,
            Message = notice.Message,
            CreatedAt = now
        };
        row.Severity = notice.Severity;
        row.Title = notice.Title;
        row.Message = notice.Message;
        row.Href = notice.Href;
        row.ActionLabel = notice.ActionLabel;
        row.PlatformCode = platforms.Count == 1 ? platforms[0] : null;
        row.Count = items.Count;
        row.Payload = payload;
        row.UpdatedAt = now;
        // An updated row is new again in every browser whose bell read the earlier message (notifications.ts newOrderNotification).
        if (existing is null) db.PanelNotifications.Add(row);
    }
}
