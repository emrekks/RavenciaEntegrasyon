using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// L32-1: Trendyol's question list is read by status and the panel asks for no expired ones (Trendyol's own docs disagree on
// that status filter, trendyol.md), so a question that expired only stops coming and stayed "Cevap Bekliyor". One waiting in the panel that no list has
// brought for a while is read by its own number, the documented detail read, and takes the status that answer carries. Reads only,
// a few per run; an answer without a status, or no answer, leaves the question as it is.
internal static class QuestionWaitingRecheck
{
    internal const string Resource = "QUESTION_WAITING_RECHECK";
    internal const int BatchSize = 5;
    internal static readonly TimeSpan Every = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan NotListedFor = TimeSpan.FromHours(6);
    // A question the marketplace answers 404 for is asked again after this long. Kept in the cursor text beside the position, never in
    // the question's LastSyncedAt (it was not read); the text column holds this many.
    internal static readonly TimeSpan NotFoundEvery = TimeSpan.FromDays(1);
    private const int MaximumNotFound = 80;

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
        var (after, notFound) = Position(cursor?.OpaqueCursor, now);
        var resting = notFound.Keys.ToArray();
        waiting = waiting.Where(row => !resting.Contains(row.Id));
        var batch = await waiting.Where(row => row.Id.CompareTo(after) > 0).OrderBy(row => row.Id).Take(BatchSize).ToListAsync(cancellationToken);
        if (batch.Count < BatchSize && after != Guid.Empty)
            batch.AddRange(await waiting.Where(row => row.Id.CompareTo(after) <= 0).OrderBy(row => row.Id).Take(BatchSize - batch.Count).ToListAsync(cancellationToken));
        if (batch.Count == 0) return 0;
        if (cursor is null) db.SyncCursors.Add(cursor = new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = Resource, Version = 1 });

        var read = 0;
        foreach (var question in batch)
        {
            SyncCursorWrites.SetCursor(cursor, Text(question.Id, notFound));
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
                if (result.Error is null) continue;
                notFound[question.Id] = now;
                SyncCursorWrites.SetCursor(cursor, Text(question.Id, notFound));
                cursor.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                continue;
            }
            await storeAsync(result.Value);
            question.LastSyncedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            read++;
        }
        return read;
    }

    // "{last question read};{question}={unix seconds of its 404};…"
    private static (Guid After, Dictionary<Guid, DateTimeOffset> NotFound) Position(string? text, DateTimeOffset now)
    {
        var parts = (text ?? "").Split(';');
        var notFound = new Dictionary<Guid, DateTimeOffset>();
        foreach (var part in parts.Skip(1).Select(part => part.Split('=')))
            if (part.Length == 2 && Guid.TryParse(part[0], out var id) && long.TryParse(part[1], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                && DateTimeOffset.FromUnixTimeSeconds(seconds) is var at && at > now - NotFoundEvery)
                notFound[id] = at;
        return (Guid.TryParse(parts[0], out var after) ? after : Guid.Empty, notFound);
    }

    private static string Text(Guid after, Dictionary<Guid, DateTimeOffset> notFound) =>
        string.Join(';', notFound.OrderByDescending(entry => entry.Value).Take(MaximumNotFound)
            .Select(entry => $"{entry.Key:N}={entry.Value.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}").Prepend(after.ToString("D")));
}
