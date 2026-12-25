using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// L32-1: Trendyol's question list is read by status and the panel asks for no expired ones (whether the list takes that status is
// unverified), so a question that expired only stops coming and stayed "Cevap Bekliyor". One waiting in the panel that no list has
// brought for a while is read by its own number, the documented detail read, and takes the status that answer carries. Reads only,
// a few per run; an answer without a status, or no answer, leaves the question as it is.
internal static class QuestionWaitingRecheck
{
    internal const string Resource = "QUESTION_WAITING_RECHECK";
    internal const int BatchSize = 5;
    internal static readonly TimeSpan Every = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan NotListedFor = TimeSpan.FromHours(6);

    public static async Task<int> RunAsync(AppDbContext db, IQuestionPort port, ILogger logger, Guid tenantId, Guid connectionId, DateTimeOffset now,
        Func<RemoteMarketplaceQuestion, Task> storeAsync, CancellationToken cancellationToken)
    {
        var notListedSince = now - NotListedFor;
        // An answer still being sent is read by the answer reconcile.
        var waiting = db.MarketplaceQuestions.Where(row => row.TenantId == tenantId && row.ConnectionId == connectionId
            && (row.Status == "WAITING_FOR_ANSWER" || row.Status == "REJECTED") && row.LastSyncedAt <= notListedSince
            && (row.AnswerSubmissionStatus == null || row.AnswerSubmissionStatus != "SUBMITTING" && row.AnswerSubmissionStatus != "UNKNOWN"));
        var cursor = await db.SyncCursors.SingleOrDefaultAsync(row => row.TenantId == tenantId && row.ConnectionId == connectionId && row.ResourceType == Resource, cancellationToken);
        if (cursor?.LastAttemptAt > now - Every) return 0;
        // In turn by id, so questions the marketplace does not answer for never hold the others back.
        var after = Guid.TryParse(cursor?.OpaqueCursor, out var last) ? last : Guid.Empty;
        var batch = await waiting.Where(row => row.Id.CompareTo(after) > 0).OrderBy(row => row.Id).Take(BatchSize).ToListAsync(cancellationToken);
        if (batch.Count < BatchSize && after != Guid.Empty)
            batch.AddRange(await waiting.Where(row => row.Id.CompareTo(after) <= 0).OrderBy(row => row.Id).Take(BatchSize - batch.Count).ToListAsync(cancellationToken));
        if (batch.Count == 0) return 0;
        if (cursor is null) db.SyncCursors.Add(cursor = new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = Resource, Version = 1 });

        var read = 0;
        foreach (var question in batch)
        {
            SyncCursorWrites.SetCursor(cursor, question.Id.ToString("D"));
            cursor.LastAttemptAt = now;
            cursor.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            var context = new AdapterContext(tenantId, connectionId, $"question-recheck-{Guid.NewGuid():N}", $"question-recheck:{connectionId:N}:{question.Id:N}", now.AddMinutes(2), Operation: IntegrationOperation.Automatic);
            var result = await port.GetQuestionAsync(context, question.ExternalQuestionId, question.Kind, cancellationToken);
            if (!result.IsSuccess || !string.Equals(result.Value!.Id, question.ExternalQuestionId, StringComparison.Ordinal))
            {
                logger.LogWarning("Uzun süredir bekleyen sorunun durumu okunamadı. TenantId: {TenantId}, ConnectionId: {ConnectionId}, QuestionId: {QuestionId}, Code: {Code}",
                    tenantId, connectionId, question.Id, result.Error?.Code ?? "QUESTION_DETAIL_ID_MISMATCH");
                // A question the marketplace no longer has says nothing about the next one; any other failure ends the batch.
                if (result.Error is { Class: not AdapterErrorClass.NotFound }) break;
                continue;
            }
            await storeAsync(result.Value);
            question.LastSyncedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            read++;
        }
        return read;
    }
}
