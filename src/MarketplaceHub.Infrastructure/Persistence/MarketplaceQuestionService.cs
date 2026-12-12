using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed class MarketplaceQuestionService(AppDbContext db, IQuestionPort port, TimeProvider timeProvider, ILogger<MarketplaceQuestionService> logger) : IMarketplaceQuestionService
{
    // WAITING_FOR_APPROVE: an answer Trendyol has not approved yet. New statuses go last so a history
    // import under way keeps its saved status position.
    // UNANSWERED is not a documented Trendyol filter value (C27); stored UNANSWERED rows still list as expired.
    internal static readonly string[] TrendyolStatuses = ["WAITING_FOR_ANSWER", "ANSWERED", "REPORTED", "REJECTED", "WAITING_FOR_APPROVE"];
    private static readonly string[] HepsiburadaStatuses = ["WAITING_FOR_ANSWER", "ANSWERED", "REJECTED", "EXPIRED"];
    private static readonly string[] N11Statuses = ["WAITING_FOR_ANSWER", "ANSWERED"];
    // Pazarama answers wait for its approval (shown as answered) and may be rejected.
    private static readonly string[] PazaramaStatuses = ["WAITING_FOR_ANSWER", "ANSWERED", "REJECTED"];
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private const string LikeEscape = "\\";

    // The inbox filters. A sent answer waiting for the marketplace's confirmation or approval is no longer the
    // seller's to do: it counts as answered. A rejected answer is the seller's to rewrite, so it waits again.
    internal static string[] StatusesOf(string filter) => filter.Trim().ToUpperInvariant() switch
    {
        "WAITING" => ["WAITING_FOR_ANSWER", "REJECTED"],
        "ANSWERED" => ["ANSWERED", "ANSWER_SUBMITTED", "WAITING_FOR_APPROVE"],
        "EXPIRED" => ["EXPIRED", "UNANSWERED", "AUTOCLOSED"],
        "OTHER" => ["REPORTED", UnknownStatus],
        var status => [status]
    };

    // D1-D7 (15 Nov 2026): a question the marketplace sent without a status. It is never counted as waiting for an
    // answer (CLAUDE.md: a missing field is not a state); the panel shows it as "Bilinmiyor".
    internal const string UnknownStatus = "UNKNOWN";

    // A read without a status keeps the status the panel already knows; only a new question starts out unknown.
    internal static string StatusAfterRead(string? stored, string remote) =>
        remote == UnknownStatus && stored is not null ? stored : remote;

    // A rejection the seller can still answer: Trendyol and Pazarama reject the seller's answer, which may be rewritten
    // until the question expires. Hepsiburada's "rejected" (status 3) is the question itself closed after the seller
    // reported it ("Sorunuz satıcı tarafından yanıtlanmamıştır … Ret nedeni: Reklam"): nothing is waiting there.
    internal static bool IsOpenRejection(string status, string platformCode, DateTimeOffset? expiresAt, DateTimeOffset now) =>
        status == "REJECTED" && platformCode != PlatformCodes.Hepsiburada && (expiresAt is null || expiresAt > now);

    public async Task<MarketplaceQuestionListPage> ListAsync(Guid tenantId, QuestionListQuery query, CancellationToken cancellationToken)
    {
        var rows = from question in db.MarketplaceQuestions.AsNoTracking()
                   join connection in db.PlatformConnections.AsNoTracking() on new { question.TenantId, Id = question.ConnectionId } equals new { connection.TenantId, connection.Id }
                   // Like orders and returns: a hidden, disabled or deleted store's questions are not listed.
                   where question.TenantId == tenantId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
                   select new { Question = question, Connection = connection };
        var kind = query.Kind.Trim().ToUpperInvariant();
        if (kind is "PRODUCT" or "ORDER") rows = rows.Where(row => row.Question.Kind == kind);
        if (!string.IsNullOrWhiteSpace(query.Status) && !query.Status.Equals("ALL", StringComparison.OrdinalIgnoreCase))
        {
            var statuses = StatusesOf(query.Status);
            var filter = query.Status.Trim().ToUpperInvariant();
            var now = timeProvider.GetUtcNow();
            // A closed rejection (see IsOpenRejection) leaves "Cevap Bekleyenler" for "Diğer Durumlar".
            if (filter == "WAITING")
                rows = rows.Where(row => row.Question.Status == "WAITING_FOR_ANSWER"
                    || (row.Question.Status == "REJECTED" && row.Connection.PlatformCode != PlatformCodes.Hepsiburada && (row.Question.ExpiresAt == null || row.Question.ExpiresAt > now)));
            else if (filter == "OTHER")
                rows = rows.Where(row => statuses.Contains(row.Question.Status)
                    || (row.Question.Status == "REJECTED" && (row.Connection.PlatformCode == PlatformCodes.Hepsiburada || (row.Question.ExpiresAt != null && row.Question.ExpiresAt <= now))));
            else
                rows = rows.Where(row => statuses.Contains(row.Question.Status));
        }
        if (!string.IsNullOrWhiteSpace(query.PlatformCode)) rows = rows.Where(row => row.Connection.PlatformCode == query.PlatformCode.Trim().ToUpperInvariant());
        if (query.ConnectionId is { } connectionId) rows = rows.Where(row => row.Connection.Id == connectionId);
        if (query.DateFrom?.ToUniversalTime() is { } from) rows = rows.Where(row => row.Question.CreatedAt >= from);
        if (query.DateTo?.ToUniversalTime() is { } to) rows = rows.Where(row => row.Question.CreatedAt <= to);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            // Like the order search: case-insensitive, the Turkish way for the texts ("kargo" finds "Kargo", "ışık"
            // finds "Işıklı"), and a "%" or "_" in the term is the character itself (SIPARIS-STOK-7).
            var (asTyped, folded) = MarketplaceSalesService.SearchPatterns(query.Search.Trim());
            rows = rows.Where(row => EF.Functions.ILike(TurkishSearchText.Folded(row.Question.QuestionText)!, folded, LikeEscape)
                || (row.Question.ProductName != null && EF.Functions.ILike(TurkishSearchText.Folded(row.Question.ProductName)!, folded, LikeEscape))
                || (row.Question.ProductSku != null && EF.Functions.ILike(row.Question.ProductSku, asTyped, LikeEscape))
                || (row.Question.ExternalOrderNumber != null && EF.Functions.ILike(row.Question.ExternalOrderNumber, asTyped, LikeEscape))
                || EF.Functions.ILike(row.Question.ExternalQuestionId, asTyped, LikeEscape));
        }
        var totalCount = await rows.CountAsync(cancellationToken);
        var page = Math.Max(1, query.Page); var limit = Math.Clamp(query.Limit, 1, 100);
        var orderedRows = query.Sort.Trim().ToUpperInvariant() switch
        {
            "OLDEST" => rows.OrderBy(row => row.Question.CreatedAt == null).ThenBy(row => row.Question.CreatedAt).ThenBy(row => row.Question.Id),
            "UPDATED" => rows.OrderBy(row => row.Question.LastRemoteModifiedAt == null).ThenByDescending(row => row.Question.LastRemoteModifiedAt).ThenByDescending(row => row.Question.CreatedAt),
            _ => rows.OrderBy(row => row.Question.CreatedAt == null).ThenByDescending(row => row.Question.CreatedAt).ThenByDescending(row => row.Question.Id)
        };
        var items = await orderedRows
            .Skip((page - 1) * limit).Take(limit).Select(row => Map(row.Question, row.Connection.PlatformCode, row.Connection.DisplayName)).ToListAsync(cancellationToken);
        return new((await QuestionProductImages.FillAsync(db, tenantId, items, cancellationToken)).ToList(), page, limit, totalCount);
    }

    public async Task<MarketplaceQuestionView?> GetAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var view = await (from question in db.MarketplaceQuestions.AsNoTracking()
                          join connection in db.PlatformConnections.AsNoTracking() on new { question.TenantId, Id = question.ConnectionId } equals new { connection.TenantId, connection.Id }
                          // As in the list: a hidden, disabled or deleted store's question is not opened (SIPARIS-STOK-7).
                          where question.TenantId == tenantId && question.Id == id && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
                          select Map(question, connection.PlatformCode, connection.DisplayName)).SingleOrDefaultAsync(cancellationToken);
        return view is null ? null : await WithProductImageAsync(tenantId, view, cancellationToken);
    }

    // The questions the same customer asked the same marketplace before this one, newest first, with the answers they
    // got: the seller sees what was already asked and said. Empty when the marketplace sends no customer number;
    // null when the question is not found.
    internal const int CustomerHistoryLimit = 20;
    public async Task<IReadOnlyList<MarketplaceQuestionView>?> CustomerHistoryAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var current = await (from question in db.MarketplaceQuestions.AsNoTracking()
                             join connection in db.PlatformConnections.AsNoTracking() on new { question.TenantId, Id = question.ConnectionId } equals new { connection.TenantId, connection.Id }
                             where question.TenantId == tenantId && question.Id == id && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
                             select new { question.CustomerKey, question.CreatedAt, connection.PlatformCode }).SingleOrDefaultAsync(cancellationToken);
        if (current is null) return null;
        if (current.CustomerKey is null) return [];
        var history = await (from question in db.MarketplaceQuestions.AsNoTracking()
                             join connection in db.PlatformConnections.AsNoTracking() on new { question.TenantId, Id = question.ConnectionId } equals new { connection.TenantId, connection.Id }
                             where question.TenantId == tenantId && question.CustomerKey == current.CustomerKey && connection.PlatformCode == current.PlatformCode
                                 && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
                                 && question.Id != id && question.CreatedAt < current.CreatedAt
                             orderby question.CreatedAt descending
                             select Map(question, connection.PlatformCode, connection.DisplayName)).Take(CustomerHistoryLimit).ToListAsync(cancellationToken);
        return await QuestionProductImages.FillAsync(db, tenantId, history, cancellationToken);
    }

    public async Task<QuestionSyncView> SyncConnectionAsync(Guid tenantId, Guid connectionId, string? kind, CancellationToken cancellationToken, JobReadRecorder? reads = null)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == tenantId && row.Id == connectionId
            && (row.PlatformCode == PlatformCodes.Trendyol || row.PlatformCode == PlatformCodes.Hepsiburada || row.PlatformCode == PlatformCodes.N11 || row.PlatformCode == PlatformCodes.Pazarama), cancellationToken);
        if (connection is null) return new(0, 0, timeProvider.GetUtcNow(), "Pazaryeri bağlantısı bulunamadı.");
        var state = await db.MarketplaceQuestionSyncStates.SingleOrDefaultAsync(row => row.TenantId == tenantId && row.ConnectionId == connectionId, cancellationToken);
        var initialHistoryStart = PlatformHistoryLimits.InitialStart(connection.PlatformCode, PlatformHistoryKind.Questions, timeProvider.GetUtcNow());
        if (state is null) { state = new() { TenantId = tenantId, ConnectionId = connectionId, HistoryStartedAt = initialHistoryStart }; db.MarketplaceQuestionSyncStates.Add(state); await db.SaveChangesAsync(cancellationToken); }
        state.HistoryStartedAt ??= initialHistoryStart;
        var initial = !state.HistoryImported;
        var now = timeProvider.GetUtcNow(); var added = 0; var updated = 0;
        string? failedRequestContext = null;
        state.ProgressStatus = initial ? "INITIAL" : "UPDATING"; state.LastRunStartedAt = now; state.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        try
        {
            var kinds = connection.PlatformCode is PlatformCodes.Trendyol or PlatformCodes.N11 or PlatformCodes.Pazarama ? new[] { "PRODUCT" } : new[] { "PRODUCT", "ORDER" };
            var statuses = connection.PlatformCode switch { PlatformCodes.Trendyol => TrendyolStatuses, PlatformCodes.N11 => N11Statuses, PlatformCodes.Pazarama => PazaramaStatuses, _ => HepsiburadaStatuses };
            var liveStart = connection.PlatformCode is PlatformCodes.Trendyol or PlatformCodes.N11 or PlatformCodes.Pazarama ? now.AddDays(-14) : now.AddDays(-7);
            var pageBase = connection.PlatformCode is PlatformCodes.Trendyol or PlatformCodes.N11 ? 0 : 1;
            // n11 allows one question list call per minute, so each run reads a single page.
            var liveBatches = connection.PlatformCode == PlatformCodes.N11 ? 1 : connection.PlatformCode == PlatformCodes.Pazarama ? 3 : 6;
            var historyBatches = connection.PlatformCode == PlatformCodes.N11 ? 1 : connection.PlatformCode == PlatformCodes.Pazarama ? 2 : 3;
            var pageSize = connection.PlatformCode is PlatformCodes.Trendyol or PlatformCodes.N11 or PlatformCodes.Pazarama ? 50 : 25;
            updated += await ReconcilePendingAnswerSubmissionsAsync(tenantId, connectionId, now, cancellationToken);
            if (initial)
            {
                foreach (var questionKind in kinds)
                    foreach (var status in statuses)
                    {
                        var liveRequest = new QuestionPollRequest(questionKind, status, liveStart, now, pageBase, pageSize);
                        await FetchAndSavePageAsync(liveRequest, "live:initial", countForHistory: false);
                    }
            }
            else
            {
                // Reuse the durable sync-state cursor after the one-time history
                // import. Live polling is bounded per lease and resumes at the
                // next page/status/kind on the next scheduled job.
                if (state.HistoryStatusIndex >= statuses.Length)
                {
                    state.HistoryStatusIndex = 0;
                    state.HistoryKindIndex = 0;
                    state.HistoryPageIndex = pageBase;
                }
                // After a gap longer than the live window (a passive connection, a long outage) the live pass reads from
                // the last success instead, in windows the marketplace accepts, until every window was read once.
                var catchUp = await CatchUpAsync(tenantId, connectionId, connection.PlatformCode, state, now, liveStart, pageBase, cancellationToken);
                var catchUpCursor = catchUp?.Cursor;
                MarketplaceQuestionLiveCursor? cursor = new(
                    Math.Clamp(state.HistoryStatusIndex, 0, statuses.Length - 1),
                    Math.Clamp(state.HistoryKindIndex, 0, kinds.Length - 1),
                    Math.Max(pageBase, state.HistoryPageIndex));
                for (var batch = 0; batch < liveBatches && cursor is not null; batch++)
                {
                    var (from, to) = catchUp is null ? (liveStart, now) : catchUp.Windows[catchUp.Index];
                    var request = new QuestionPollRequest(kinds[cursor.KindIndex], statuses[cursor.StatusIndex], from, to, cursor.PageIndex, pageSize);
                    var pageKey = catchUp is null ? $"live:{cursor.StatusIndex}:{cursor.KindIndex}:{cursor.PageIndex}" : $"live-catchup:{catchUp.Index}:{cursor.StatusIndex}:{cursor.KindIndex}:{cursor.PageIndex}";
                    var result = await FetchAndSavePageAsync(request, pageKey, countForHistory: false);
                    cursor = MarketplaceQuestionLiveCursorPolicy.Advance(cursor, result, pageSize, pageBase, statuses.Length, kinds.Length);
                    if (cursor is null && catchUp is not null)
                    {
                        // A window read through: the next window starts its own pass; after the last one the catch-up ends.
                        catchUp.Index++;
                        if (catchUp.Index < catchUp.Windows.Count) cursor = MarketplaceQuestionLiveCursorPolicy.FirstPage(pageBase);
                        else
                        {
                            SyncCursorWrites.SetWatermark(catchUp.Cursor, null);
                            SyncCursorWrites.MarkSuccess(catchUp.Cursor, now);
                            catchUp = null;
                        }
                        if (catchUp is not null) SyncCursorWrites.SetCursor(catchUp.Cursor, catchUp.Index.ToString(CultureInfo.InvariantCulture));
                        catchUpCursor!.BumpVersion();
                    }
                    state.HistoryStatusIndex = cursor?.StatusIndex ?? statuses.Length;
                    state.HistoryKindIndex = cursor?.KindIndex ?? 0;
                    state.HistoryPageIndex = cursor?.PageIndex ?? pageBase;
                    state.BumpVersion();
                    await db.SaveChangesAsync(cancellationToken);
                }
            }

            // Long history imports run in bounded pages so a large merchant history never monopolizes one worker lease.
            // Waiting questions are imported first; subsequent passes continue from the persisted status/kind/window/page cursor.
            for (var batch = 0; initial && batch < historyBatches && !state.HistoryImported; batch++)
            {
                var statusIndex = Math.Clamp(state.HistoryStatusIndex, 0, statuses.Length);
                if (statusIndex >= statuses.Length) { state.HistoryImported = true; break; }
                var kindIndex = Math.Clamp(state.HistoryKindIndex, 0, kinds.Length - 1);
                var questionKind = kinds[kindIndex];
                var historyStart = state.HistoryStartedAt!.Value;
                var historyWindows = connection.PlatformCode == PlatformCodes.Trendyol
                    ? WindowsOldestFirst(historyStart, now, TimeSpan.FromDays(14)).Select(historyWindow => ((DateTimeOffset?)historyWindow.Start, (DateTimeOffset?)historyWindow.End)).ToArray()
                    : new[] { ((DateTimeOffset?)historyStart, (DateTimeOffset?)now) };
                if (historyWindows.Length == 0) { state.HistoryImported = true; break; }
                var windowIndex = Math.Clamp(state.HistoryWindowIndex, 0, historyWindows.Length - 1);
                var window = historyWindows[windowIndex];
                var page = Math.Max(pageBase, state.HistoryPageIndex);
                var request = new QuestionPollRequest(questionKind, statuses[statusIndex], window.Item1, window.Item2, page, pageSize);
                var result = await FetchAndSavePageAsync(request, $"history:{statusIndex}:{kindIndex}:{windowIndex}:{page}", countForHistory: true);
                var lastPage = result.Items.Count == 0 || result.Items.Count < request.Size || page >= result.TotalPages;
                if (lastPage)
                {
                    state.HistoryPageIndex = pageBase;
                    state.HistoryWindowIndex++;
                    if (state.HistoryWindowIndex >= historyWindows.Length)
                    {
                        state.HistoryWindowIndex = 0;
                        state.HistoryKindIndex++;
                        if (state.HistoryKindIndex >= kinds.Length) { state.HistoryKindIndex = 0; state.HistoryStatusIndex++; }
                    }
                }
                else state.HistoryPageIndex = page + 1;
                if (state.HistoryStatusIndex >= statuses.Length) state.HistoryImported = true;
                state.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
            }

            state.ProgressStatus = state.HistoryImported ? "IDLE" : "INITIAL"; state.LastSuccessAt = now; state.LastError = null; state.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            return new(added, updated, now);

            async Task<MarketplaceQuestionPage> FetchAndSavePageAsync(QuestionPollRequest request, string pageKey, bool countForHistory)
            {
                var requestRange = request.StartDate is { } start && request.EndDate is { } end
                    ? $"; aralık {start.ToUnixTimeMilliseconds()}–{end.ToUnixTimeMilliseconds()}"
                    : string.Empty;
                var requestPhase = pageKey == "live" ? "canlı" : $"geçmiş {pageKey}";
                failedRequestContext = $"{requestPhase}; {request.Kind}/{request.Status}; sayfa {request.Page}{requestRange}";
                var context = new AdapterContext(tenantId, connectionId, $"question-sync-{Guid.NewGuid():N}", $"question-sync:{connectionId:N}:{pageKey}", now.AddMinutes(2), Operation: IntegrationOperation.Automatic);
                var response = await port.ListQuestionsAsync(context, request, cancellationToken);
                if (!response.IsSuccess) throw new QuestionSyncException(response.Error!);
                foreach (var remote in response.Value!.Items)
                {
                    var outcome = await UpsertAsync(tenantId, connectionId, remote, now, cancellationToken);
                    if (outcome) added++; else updated++;
                    // The job detail's "Çekilen Kayıtlar": the question's id, its product code and status, never the customer.
                    reads?.Add("QUESTION", new JobReadRecord(remote.Id, remote.ProductBarcode ?? remote.ProductModelCode ?? remote.ProductSku, remote.Status,
                        outcome ? JobReadOutcomes.New : lastQuestionStale ? JobReadOutcomes.Skipped : lastQuestionChanged ? JobReadOutcomes.Updated : JobReadOutcomes.Unchanged,
                        !outcome && lastQuestionStale ? "Panelde daha yeni bir bilgi vardı; eski kayıt uygulanmadı." : null));
                }
                if (countForHistory) state.ImportedCount += response.Value.Items.Count;
                state.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                return response.Value;
            }
        }
        catch (QuestionSyncException exception)
        {
            var httpStatus = exception.Error.HttpStatus is { } status ? $"HTTP {status}; " : string.Empty;
            state.LastError = $"{exception.Error.Code} ({httpStatus}{failedRequestContext ?? "istek ayrıntısı yok"})";
            state.ProgressStatus = "FAILED"; state.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            logger.LogWarning("Soru eşitleme başarısız. TenantId: {TenantId}, ConnectionId: {ConnectionId}, Code: {Code}, HttpStatus: {HttpStatus}, Request: {Request}, RemoteRequestId: {RemoteRequestId}",
                tenantId, connectionId, exception.Error.Code, exception.Error.HttpStatus, failedRequestContext, exception.Error.RemoteRequestId);
            return new(added, updated, now, exception.Error.SafeMessage, exception.Error);
        }
    }

    public async Task<ServiceResult<MarketplaceQuestionView>> AnswerAsync(Guid tenantId, Guid userId, Guid id, long expectedVersion, string answer, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        // Nothing is sent for a hidden, disabled or deleted store's question (SIPARIS-STOK-7).
        var question = await db.MarketplaceQuestions.SingleOrDefaultAsync(row => row.TenantId == tenantId && row.Id == id
            && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == row.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")), cancellationToken);
        if (question is null) return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_NOT_FOUND", "Soru bulunamadı.", 404);
        if (question.Version != expectedVersion) return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_STALE", "Soru yenilendi. Güncel kaydı açıp tekrar deneyin.", 412);
        var reconcilingPriorSubmission = question.AnswerSubmissionStatus is "SUBMITTING" or "UNKNOWN" or "SUBMITTED";
        // A rejected answer may be written again.
        if (!reconcilingPriorSubmission && question.Status is not ("WAITING_FOR_ANSWER" or "ANSWER_SUBMITTED" or "REJECTED")) return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_CLOSED", "Bu soru artık cevap beklemiyor.", 409);
        var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(row => row.TenantId == tenantId && row.Id == question.ConnectionId, cancellationToken);
        if (!reconcilingPriorSubmission && question.Status == "REJECTED" && !IsOpenRejection(question.Status, connection.PlatformCode, question.ExpiresAt, timeProvider.GetUtcNow()))
            return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_CLOSED", "Bu soru pazaryerince kapatıldı (şikayet edildi veya süresi doldu); cevap gönderilemez.", 409);
        if (!reconcilingPriorSubmission && QuestionAnswerPolicy.Validate(connection.PlatformCode, answer) is { } invalid)
            return ServiceResult<MarketplaceQuestionView>.Fail(invalid.Code, invalid.Message, 422);
        var context = new AdapterContext(tenantId, question.ConnectionId, correlationId, idempotencyKey, timeProvider.GetUtcNow().AddMinutes(2), Operation: IntegrationOperation.Manual);
        var current = await port.GetQuestionAsync(context, question.ExternalQuestionId, question.Kind, cancellationToken);
        if (!current.IsSuccess) return ServiceResult<MarketplaceQuestionView>.Fail(current.Error!.Code, current.Error.SafeMessage, current.Error.HttpStatus ?? 502);
        if (reconcilingPriorSubmission)
        {
            await UpsertAsync(tenantId, question.ConnectionId, current.Value!, timeProvider.GetUtcNow(), cancellationToken);
            ReconcileAnswerSubmission(question, current.Value!, timeProvider.GetUtcNow());
            if (question.Version == expectedVersion) question.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);

            if (question.AnswerSubmissionStatus == "REJECTED")
                return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_ANSWER_REJECTED", "Önceki cevap pazaryerince reddedildi; cevabı düzenleyip yeniden gönderebilirsiniz.", 409);
            if (question.AnswerSubmissionStatus == "NOT_DELIVERED")
                return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_ANSWER_NOT_DELIVERED", "Önceki cevap pazaryerine ulaşmadı; taslağınız korundu, yeniden gönderebilirsiniz.", 409);
            var reconciled = question.AnswerSubmissionStatus is "SUBMITTED" or "CONFIRMED";
            return ServiceResult<MarketplaceQuestionView>.Fail(
                reconciled ? "QUESTION_ANSWER_RECONCILED" : "QUESTION_ANSWER_RESULT_UNKNOWN",
                reconciled
                    ? "Önceki cevap pazaryerinde bulundu; yeni cevap gönderilmedi."
                    : "Önceki cevap isteğinin sonucu hâlâ belirsiz. Yinelenen cevap oluşmaması için yeni gönderim yapılmadı.",
                409);
        }
        // An answer counted as not delivered may have reached the marketplace late: when the question there shows it,
        // it is settled as delivered and nothing is sent again (O18).
        if (question.AnswerSubmissionStatus == "NOT_DELIVERED")
        {
            var previousVersion = question.Version;
            await UpsertAsync(tenantId, question.ConnectionId, current.Value!, timeProvider.GetUtcNow(), cancellationToken);
            if (question.AnswerSubmissionStatus is "SUBMITTED" or "CONFIRMED")
            {
                if (question.Version == previousVersion) question.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_ANSWER_RECONCILED", "Önceki cevap pazaryerinde bulundu; yeni cevap gönderilmedi.", 409);
            }
        }
        if (!current.Value!.Status.Equals("WAITING_FOR_ANSWER", StringComparison.OrdinalIgnoreCase)
            && !current.Value.Status.Equals("REJECTED", StringComparison.OrdinalIgnoreCase))
        {
            await UpsertAsync(tenantId, question.ConnectionId, current.Value, timeProvider.GetUtcNow(), cancellationToken); await db.SaveChangesAsync(cancellationToken);
            return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_ALREADY_CLOSED", "Soru pazaryerinde artık cevap beklemiyor. Güncel durum alındı.", 409);
        }
        var before = (question.AnswerSubmissionKey, question.PendingAnswerText, question.AnswerSubmissionStatus, question.Status);
        question.AnswerSubmissionKey = QuestionAnswerSubmission.Stamp(idempotencyKey, timeProvider.GetUtcNow()); question.PendingAnswerText = answer.Trim(); question.AnswerSubmissionStatus = "SUBMITTING"; question.BumpVersion();
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException) { return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_STALE", "Bu soru başka bir işlem tarafından güncellendi.", 409); }
        AdapterResult<RemoteQuestionAnswerResult> sent;
        var handedToPort = false;
        try
        {
            // Cancelled before anything left: nothing can have reached the marketplace, so nothing is left uncertain.
            cancellationToken.ThrowIfCancellationRequested();
            handedToPort = true;
            sent = await port.AnswerQuestionAsync(context, question.ExternalQuestionId, question.Kind, answer, cancellationToken);
        }
        catch (Exception exception) when (!handedToPort || NeverReachedMarketplace(exception))
        {
            (question.AnswerSubmissionKey, question.PendingAnswerText, question.AnswerSubmissionStatus, question.Status) = before;
            question.BumpVersion();
            await db.SaveChangesAsync(CancellationToken.None);
            return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_ANSWER_NOT_SENT", "Cevap pazaryerine gönderilemedi; yeniden gönderebilirsiniz.", 503);
        }
        catch (Exception exception) when (exception is OperationCanceledException or HttpRequestException or TimeoutException)
        {
            question.AnswerSubmissionStatus = "UNKNOWN";
            question.Status = "ANSWER_SUBMITTED";
            question.BumpVersion();
            await db.SaveChangesAsync(CancellationToken.None);
            logger.LogWarning(exception, "Soru cevabının uzak sonucu kesinleşmedi. TenantId: {TenantId}, ConnectionId: {ConnectionId}, QuestionId: {QuestionId}", tenantId, question.ConnectionId, question.Id);
            return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_ANSWER_RESULT_UNKNOWN", "Cevap isteği kesildi; yinelenen cevap oluşmaması için durum doğrulanana kadar yeniden gönderim kapatıldı.", 409);
        }
        if (!sent.IsSuccess)
        {
            var uncertain = sent.Error!.Class is AdapterErrorClass.TransientNetwork or AdapterErrorClass.Remote5xx;
            question.AnswerSubmissionStatus = uncertain ? "UNKNOWN" : "FAILED";
            if (uncertain) question.Status = "ANSWER_SUBMITTED";
            question.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            return ServiceResult<MarketplaceQuestionView>.Fail(sent.Error.Code, sent.Error.SafeMessage, sent.Error.HttpStatus ?? 502);
        }
        question.AnswerSubmissionStatus = "SUBMITTED"; question.Status = "ANSWER_SUBMITTED";
        var history = ReadHistory(question.HistoryJson).ToList();
        history.RemoveAll(item => item.Author == "Local draft");
        history.Add(new("Merchant", answer.Trim(), timeProvider.GetUtcNow())); question.HistoryJson = JsonSerializer.Serialize(history);
        question.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<MarketplaceQuestionView>.Ok(await WithProductImageAsync(tenantId, Map(question, connection.PlatformCode, connection.DisplayName), cancellationToken));
    }

    public QuestionReportCapability ReportCapability(string platformCode) => port.ReportCapability(platformCode);

    // Reports a question to the marketplace instead of answering it (advertising, insults). Each marketplace's own
    // rules come from its adapter: whether it takes a report at all, the reasons, the states that allow it and the
    // state the question ends in. The same Idempotency-Key repeated after a success returns the reported question
    // without a second report; the audit log keeps who reported what and why.
    public async Task<ServiceResult<MarketplaceQuestionView>> ReportAsync(Guid tenantId, Guid userId, Guid id, ReportQuestionCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var question = await db.MarketplaceQuestions.SingleOrDefaultAsync(row => row.TenantId == tenantId && row.Id == id
            && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == row.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")), cancellationToken);
        if (question is null) return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_NOT_FOUND", "Soru bulunamadı.", 404);
        var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(row => row.TenantId == tenantId && row.Id == question.ConnectionId, cancellationToken);
        var keyHash = QuestionReportAudit.KeyHash(idempotencyKey);
        var target = question.Id.ToString("D");
        var keyMarker = ";key:" + keyHash;
        var attempts = await db.AuditLogs.AsNoTracking().Where(row => row.TenantId == tenantId && row.TargetType == QuestionReportAudit.TargetType
            && row.TargetId == target && row.Reason.Contains(keyMarker)).Select(row => row.Action).ToListAsync(cancellationToken);
        if (attempts.Contains(QuestionReportAudit.Reported)) return ServiceResult<MarketplaceQuestionView>.Ok(await WithProductImageAsync(tenantId, Map(question, connection.PlatformCode, connection.DisplayName), cancellationToken));

        var capability = port.ReportCapability(connection.PlatformCode);
        if (!capability.Supported)
            return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_REPORT_UNSUPPORTED", capability.UnsupportedReason ?? "Bu pazaryeri soru bildirmeyi desteklemiyor.", 422);
        // A retry of an attempt whose result stayed open carries the version it started from; the marketplace is
        // read again below, so it is not refused as stale.
        if (attempts.Count == 0 && question.Version != command.Version) return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_STALE", "Soru yenilendi. Güncel kaydı açıp tekrar deneyin.", 412);
        var now = timeProvider.GetUtcNow();
        // A retry of this key after an open result, when a sync has meanwhile shown the question as reported.
        if (attempts.Contains(QuestionReportAudit.Started) && question.Status == capability.ResultStatus)
        {
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = userId,
                Action = QuestionReportAudit.Reported,
                TargetType = QuestionReportAudit.TargetType,
                TargetId = target,
                Reason = QuestionReportAudit.Reason(connection.PlatformCode, command.ReasonCode ?? "", keyHash),
                CorrelationId = correlationId,
                CreatedAt = now
            });
            await db.SaveChangesAsync(cancellationToken);
            return ServiceResult<MarketplaceQuestionView>.Ok(await WithProductImageAsync(tenantId, Map(question, connection.PlatformCode, connection.DisplayName), cancellationToken));
        }
        if (question.AnswerSubmissionStatus is "SUBMITTING" or "UNKNOWN" or "SUBMITTED")
            return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_REPORT_NOT_ALLOWED", "Bu soruya gönderilen cevap pazaryerinde işleniyor; soru bildirilemez.", 409);
        if (!capability.AllowedStatuses.Contains(question.Status) || question.ExpiresAt is { } expiresAt && expiresAt <= now)
            return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_REPORT_NOT_ALLOWED", "Yalnızca cevap süresi dolmamış, cevap bekleyen sorular bildirilebilir.", 409);
        var reason = capability.Reasons.FirstOrDefault(item => string.Equals(item.Code, command.ReasonCode?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (reason is null) return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_REPORT_REASON_INVALID", "Listeden bir bildirim nedeni seçin.", 422);
        var note = string.IsNullOrWhiteSpace(command.Note) ? null : command.Note.Trim();
        if (reason.NoteRequired && (note?.Length ?? 0) < capability.NoteMinLength)
            return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_REPORT_NOTE_REQUIRED", $"Bu neden için en az {capability.NoteMinLength} karakterlik açıklama yazın.", 422);
        if (note is not null && note.Length > capability.NoteMaxLength)
            return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_REPORT_NOTE_LENGTH", $"Açıklama en fazla {capability.NoteMaxLength} karakter olabilir.", 422);

        // The marketplace is read first: a question answered, closed or reported elsewhere in the meantime is not
        // reported again, and the panel takes its current state.
        var context = new AdapterContext(tenantId, question.ConnectionId, correlationId, $"question-report:{keyHash}", now.AddMinutes(2), Operation: IntegrationOperation.Manual);
        var current = await port.GetQuestionAsync(context, question.ExternalQuestionId, question.Kind, cancellationToken);
        if (!current.IsSuccess) return ServiceResult<MarketplaceQuestionView>.Fail(current.Error!.Code, current.Error.SafeMessage, current.Error.HttpStatus ?? 502);
        if (!capability.AllowedStatuses.Contains(current.Value!.Status.ToUpperInvariant()))
        {
            var previousVersion = question.Version;
            await UpsertAsync(tenantId, question.ConnectionId, current.Value, now, cancellationToken);
            if (question.Version == previousVersion) question.BumpVersion();
            var reportedRemotely = current.Value.Status.Equals(capability.ResultStatus, StringComparison.OrdinalIgnoreCase);
            // This key's earlier attempt, whose result was unknown, did reach the marketplace: it is settled as reported.
            if (reportedRemotely && attempts.Contains(QuestionReportAudit.Started))
            {
                db.AuditLogs.Add(new AuditLog
                {
                    TenantId = tenantId,
                    ActorUserId = userId,
                    Action = QuestionReportAudit.Reported,
                    TargetType = QuestionReportAudit.TargetType,
                    TargetId = target,
                    Reason = QuestionReportAudit.Reason(connection.PlatformCode, reason.Code, keyHash),
                    CorrelationId = correlationId,
                    CreatedAt = now
                });
                await db.SaveChangesAsync(cancellationToken);
                return ServiceResult<MarketplaceQuestionView>.Ok(await WithProductImageAsync(tenantId, Map(question, connection.PlatformCode, connection.DisplayName), cancellationToken));
            }
            await db.SaveChangesAsync(cancellationToken);
            return reportedRemotely
                ? ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_ALREADY_REPORTED", "Soru pazaryerinde zaten bildirilmiş. Güncel durum alındı.", 409)
                : ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_ALREADY_CLOSED", "Soru pazaryerinde artık cevap beklemiyor. Güncel durum alındı.", 409);
        }

        var auditReason = QuestionReportAudit.Reason(connection.PlatformCode, reason.Code, keyHash);
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = userId,
            Action = QuestionReportAudit.Started,
            TargetType = QuestionReportAudit.TargetType,
            TargetId = target,
            Reason = auditReason,
            CorrelationId = correlationId,
            CreatedAt = now
        });
        question.BumpVersion();
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException) { return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_STALE", "Bu soru başka bir işlem tarafından güncellendi.", 409); }

        AdapterResult<RemoteQuestionReportResult> sent;
        var handedToPort = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            handedToPort = true;
            sent = await port.ReportQuestionAsync(context, question.ExternalQuestionId, question.Kind, new(reason.Code, reason.Label, note), cancellationToken);
        }
        catch (Exception exception) when (!handedToPort || NeverReachedMarketplace(exception))
        {
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = userId,
                Action = QuestionReportAudit.Failed,
                TargetType = QuestionReportAudit.TargetType,
                TargetId = target,
                Reason = auditReason,
                CorrelationId = correlationId,
                CreatedAt = timeProvider.GetUtcNow()
            });
            await db.SaveChangesAsync(CancellationToken.None);
            return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_REPORT_NOT_SENT", "Bildirim pazaryerine gönderilemedi; yeniden deneyebilirsiniz.", 503);
        }
        catch (Exception exception) when (exception is OperationCanceledException or HttpRequestException or TimeoutException)
        {
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = userId,
                Action = QuestionReportAudit.Unknown,
                TargetType = QuestionReportAudit.TargetType,
                TargetId = target,
                Reason = auditReason,
                CorrelationId = correlationId,
                CreatedAt = timeProvider.GetUtcNow()
            });
            await db.SaveChangesAsync(CancellationToken.None);
            logger.LogWarning(exception, "Soru bildiriminin uzak sonucu kesinleşmedi. TenantId: {TenantId}, ConnectionId: {ConnectionId}, QuestionId: {QuestionId}", tenantId, question.ConnectionId, question.Id);
            return ServiceResult<MarketplaceQuestionView>.Fail("QUESTION_REPORT_RESULT_UNKNOWN", "Bildirim isteği kesildi; sonuç bir sonraki soru çekiminde görünecek.", 409);
        }
        if (!sent.IsSuccess)
        {
            var uncertain = sent.Error!.Class is AdapterErrorClass.TransientNetwork or AdapterErrorClass.Remote5xx;
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = userId,
                Action = uncertain ? QuestionReportAudit.Unknown
                : QuestionReportAudit.Failed,
                TargetType = QuestionReportAudit.TargetType,
                TargetId = target,
                Reason = Truncate($"{auditReason};{sent.Error.Code}"),
                CorrelationId = correlationId,
                CreatedAt = timeProvider.GetUtcNow()
            });
            await db.SaveChangesAsync(CancellationToken.None);
            return ServiceResult<MarketplaceQuestionView>.Fail(sent.Error.Code, sent.Error.SafeMessage, sent.Error.HttpStatus ?? 502);
        }

        question.Status = capability.ResultStatus ?? question.Status;
        question.BumpVersion();
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = userId,
            Action = QuestionReportAudit.Reported,
            TargetType = QuestionReportAudit.TargetType,
            TargetId = target,
            Reason = auditReason,
            CorrelationId = correlationId,
            CreatedAt = timeProvider.GetUtcNow()
        });
        await db.SaveChangesAsync(CancellationToken.None);
        logger.LogInformation("Soru pazaryerine bildirildi. TenantId: {TenantId}, ConnectionId: {ConnectionId}, QuestionId: {QuestionId}, Reason: {Reason}", tenantId, question.ConnectionId, question.Id, reason.Code);
        return ServiceResult<MarketplaceQuestionView>.Ok(await WithProductImageAsync(tenantId, Map(question, connection.PlatformCode, connection.DisplayName), cancellationToken));

        static string Truncate(string value) => value.Length <= 512 ? value : value[..512];
    }

    // True when the answer certainly did not leave: the connection to the marketplace could not even be opened
    // (refused, name not resolved). A timeout or a dropped connection may have delivered it and stays uncertain.
    internal static bool NeverReachedMarketplace(Exception exception) =>
        exception is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError };

    private async Task<int> ReconcilePendingAnswerSubmissionsAsync(Guid tenantId, Guid connectionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        const int batchSize = 10;
        const string resourceType = "QUESTION_ANSWER_RECONCILIATION";
        var cursor = await db.SyncCursors.SingleOrDefaultAsync(row => row.TenantId == tenantId && row.ConnectionId == connectionId && row.ResourceType == resourceType, cancellationToken);
        if (cursor is null)
        {
            cursor = new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = resourceType, Version = 1 };
            db.SyncCursors.Add(cursor);
        }
        if (cursor.LastErrorAt is { } lastErrorAt && lastErrorAt > now.AddMinutes(-5)) return 0;
        cursor.LastRequestCount = 0;
        cursor.LastReceivedCount = 0;
        cursor.LastUpdatedCount = 0;
        cursor.LastFailedCount = 0;
        cursor.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);

        var candidatesQuery = db.MarketplaceQuestions
            .Where(row => row.TenantId == tenantId && row.ConnectionId == connectionId
                && row.LastSyncedAt <= now.AddMinutes(-5)
                && (row.AnswerSubmissionStatus == "SUBMITTING" || row.AnswerSubmissionStatus == "UNKNOWN"));
        var hasCursor = Guid.TryParse(cursor.OpaqueCursor, out var cursorId);
        var afterCursor = candidatesQuery;
        if (hasCursor) afterCursor = afterCursor.Where(row => row.Id.CompareTo(cursorId) > 0);
        var candidates = await afterCursor.OrderBy(row => row.Id).Take(batchSize).ToListAsync(cancellationToken);
        if (hasCursor && candidates.Count < batchSize)
        {
            var wrapped = await candidatesQuery.Where(row => row.Id.CompareTo(cursorId) <= 0)
                .OrderBy(row => row.Id)
                .Take(batchSize - candidates.Count)
                .ToListAsync(cancellationToken);
            candidates.AddRange(wrapped);
        }

        var updated = 0;
        foreach (var question in candidates)
        {
            SyncCursorWrites.SetCursor(cursor, question.Id.ToString("D"));
            cursor.LastAttemptAt = now;
            cursor.LastRequestCount++;
            cursor.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);

            var context = new AdapterContext(tenantId, connectionId, $"question-answer-reconcile-{Guid.NewGuid():N}",
                $"question-answer-reconcile:{connectionId:N}:{question.Id:N}", now.AddMinutes(2), Operation: IntegrationOperation.Automatic);
            var result = await port.GetQuestionAsync(context, question.ExternalQuestionId, question.Kind, cancellationToken);
            if (!result.IsSuccess)
            {
                cursor.LastError = result.Error!.Code;
                cursor.LastErrorAt = now;
                cursor.ConsecutiveFailureCount++;
                cursor.LastFailedCount++;
                cursor.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                logger.LogWarning("Belirsiz soru cevabının uzak durumu okunamadı. TenantId: {TenantId}, ConnectionId: {ConnectionId}, QuestionId: {QuestionId}, Code: {Code}", tenantId, connectionId, question.Id, result.Error.Code);
                break;
            }

            if (!string.Equals(result.Value!.Id, question.ExternalQuestionId, StringComparison.Ordinal))
            {
                cursor.LastError = "QUESTION_DETAIL_ID_MISMATCH";
                cursor.LastErrorAt = now;
                cursor.ConsecutiveFailureCount++;
                cursor.LastFailedCount++;
                cursor.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                logger.LogWarning("Soru detay yanıtındaki kimlik yerel kayıtla eşleşmedi. TenantId: {TenantId}, ConnectionId: {ConnectionId}, QuestionId: {QuestionId}", tenantId, connectionId, question.Id);
                break;
            }

            var previousVersion = question.Version;
            await UpsertAsync(tenantId, connectionId, result.Value, now, cancellationToken);
            if (question.AnswerSubmissionStatus == "SUBMITTING") question.AnswerSubmissionStatus = "UNKNOWN";
            question.LastSyncedAt = now;
            if (question.Version == previousVersion) question.BumpVersion();
            SyncCursorWrites.MarkSuccess(cursor, now);
            cursor.LastReceivedCount++;
            cursor.LastUpdatedCount++;
            cursor.LastError = null;
            cursor.LastErrorAt = null;
            cursor.ConsecutiveFailureCount = 0;
            cursor.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            updated++;
        }

        return updated;
    }

    public async Task<IReadOnlyList<MarketplaceQuestionTemplateView>> TemplatesAsync(Guid tenantId, CancellationToken cancellationToken) =>
        await db.MarketplaceQuestionTemplates.AsNoTracking().Where(row => row.TenantId == tenantId).OrderBy(row => row.Title)
            .Select(row => new MarketplaceQuestionTemplateView(row.Id, row.Title, row.Text, row.CreatedAt, row.UpdatedAt, row.Version))
            .ToListAsync(cancellationToken);

    public async Task<ServiceResult<MarketplaceQuestionTemplateView>> SaveTemplateAsync(Guid tenantId, Guid? id, long? expectedVersion, SaveQuestionTemplateCommand command, CancellationToken cancellationToken)
    {
        var title = command.Title.Trim(); var text = command.Text.Trim();
        if (title.Length is < 1 or > 120 || text.Length is < 1 or > 2000) return ServiceResult<MarketplaceQuestionTemplateView>.Fail("QUESTION_TEMPLATE_INVALID", "Başlık 1–120, cevap metni 1–2000 karakter olmalıdır.", 422);
        var now = timeProvider.GetUtcNow(); MarketplaceQuestionTemplate row;
        if (id is null)
        {
            if (await db.MarketplaceQuestionTemplates.AnyAsync(candidate => candidate.TenantId == tenantId && candidate.Title == title,
                cancellationToken)) return ServiceResult<MarketplaceQuestionTemplateView>
                .Fail("QUESTION_TEMPLATE_TITLE_EXISTS", "Bu başlıkta hazır cevap zaten bulunuyor.", 409);
            row = new() { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = title, Text = text, CreatedAt = now, UpdatedAt = now }; db.MarketplaceQuestionTemplates.Add(row);
        }
        else
        {
            row = await db.MarketplaceQuestionTemplates.SingleOrDefaultAsync(candidate => candidate.TenantId == tenantId && candidate.Id == id, cancellationToken) ?? null!;
            if (row is null) return ServiceResult<MarketplaceQuestionTemplateView>.Fail("QUESTION_TEMPLATE_NOT_FOUND", "Hazır cevap bulunamadı.", 404);
            if (expectedVersion != row.Version) return ServiceResult<MarketplaceQuestionTemplateView>.Fail("QUESTION_TEMPLATE_STALE", "Hazır cevap başka bir işlemde değiştirildi.", 412);
            row.Title = title; row.Text = text; row.UpdatedAt = now; row.BumpVersion();
        }
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException) { return ServiceResult<MarketplaceQuestionTemplateView>.Fail("QUESTION_TEMPLATE_TITLE_EXISTS", "Bu başlıkta hazır cevap zaten bulunuyor.", 409); }
        return ServiceResult<MarketplaceQuestionTemplateView>.Ok(new(row.Id, row.Title, row.Text, row.CreatedAt, row.UpdatedAt, row.Version));
    }

    public async Task<ServiceResult<bool>> DeleteTemplateAsync(Guid tenantId, Guid id, long expectedVersion, CancellationToken cancellationToken)
    {
        var row = await db.MarketplaceQuestionTemplates.SingleOrDefaultAsync(candidate => candidate.TenantId == tenantId && candidate.Id == id, cancellationToken);
        if (row is null) return ServiceResult<bool>.Fail("QUESTION_TEMPLATE_NOT_FOUND", "Hazır cevap bulunamadı.", 404);
        if (row.Version != expectedVersion) return ServiceResult<bool>.Fail("QUESTION_TEMPLATE_STALE", "Hazır cevap başka bir işlemde değiştirildi.", 412);
        db.MarketplaceQuestionTemplates.Remove(row); await db.SaveChangesAsync(cancellationToken); return ServiceResult<bool>.Ok(true);
    }

    public async Task<IReadOnlyList<MarketplaceQuestionSyncStateView>> SyncStatesAsync(Guid tenantId, CancellationToken cancellationToken) =>
        await (from connection in db.PlatformConnections.AsNoTracking()
               join state in db.MarketplaceQuestionSyncStates.AsNoTracking() on new { connection.TenantId, ConnectionId = connection.Id } equals new { state.TenantId, ConnectionId = state.ConnectionId } into states
               from state in states.DefaultIfEmpty()
               where connection.TenantId == tenantId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
                   && (connection.PlatformCode == PlatformCodes.Trendyol || connection.PlatformCode == PlatformCodes.Hepsiburada || connection.PlatformCode == PlatformCodes.N11
                       || connection.PlatformCode == PlatformCodes.Pazarama)
               select new MarketplaceQuestionSyncStateView(connection.Id, connection.PlatformCode, connection.DisplayName, state != null && state.HistoryImported, state == null ? null : state.HistoryStartedAt,
                   state == null ? "QUEUED" : state.ProgressStatus, state == null ? 0 : state.ImportedCount, state == null ? null : state.LastRunStartedAt,
                   state == null ? null : state.LastSuccessAt, state == null ? null : state.LastError,
                   db.MarketplaceQuestions.Count(question => question.TenantId == tenantId && question.ConnectionId == connection.Id && question.Kind == "PRODUCT"),
                   db.MarketplaceQuestions.Count(question => question.TenantId == tenantId && question.ConnectionId == connection.Id && question.Kind == "ORDER"))).ToListAsync(cancellationToken);

    private bool lastQuestionChanged;
    private bool lastQuestionStale;

    private async Task<bool> UpsertAsync(Guid tenantId, Guid connectionId, RemoteMarketplaceQuestion remote, DateTimeOffset now, CancellationToken cancellationToken)
    {
        lastQuestionChanged = false;
        lastQuestionStale = true;
        var row = await db.MarketplaceQuestions.SingleOrDefaultAsync(candidate => candidate.TenantId == tenantId && candidate.ConnectionId == connectionId && candidate.ExternalQuestionId == remote.Id, cancellationToken);
        var isNew = row is null;
        row ??= new MarketplaceQuestion
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            ExternalQuestionId = remote.Id,
            Kind = remote.Kind,
            QuestionText = remote.Text,
            QuestionSubject = remote.Subject,
            Status = remote.Status,
            CreatedAt = remote.CreatedAt,
            LastRemoteModifiedAt = remote.LastModifiedAt
        };
        // A read without a change time cannot be called stale: unknown stays unknown, so it is taken as fresh.
        if (remote.LastModifiedAt is not { } remoteModifiedAt || row.LastRemoteModifiedAt is not { } storedModifiedAt || remoteModifiedAt >= storedModifiedAt)
        {
            row.Kind = remote.Kind; row.Status = StatusAfterRead(isNew ? null : row.Status, remote.Status);
            if (remote.Text.Length > 0) { row.QuestionText = remote.Text; row.QuestionSubject = remote.Subject; }
            row.ProductName = remote.ProductName; row.ProductImageUrl = remote.ProductImageUrl; row.ProductSku = remote.ProductSku;
            row.ProductBarcode = remote.ProductBarcode; row.ProductModelCode = remote.ProductModelCode;
            row.ProductExternalId = remote.ProductExternalId ?? row.ProductExternalId; row.ProductUrl = remote.ProductUrl ?? row.ProductUrl;
            row.CustomerName = remote.CustomerName; row.ExternalOrderNumber = remote.OrderNumber;
            // A read without the customer's number (another call of the marketplace) keeps the one already known.
            row.CustomerKey = remote.CustomerKey ?? row.CustomerKey;
            // HistoryJson is jsonb, so it comes back with PostgreSQL's key order and spacing; compare it in our own
            // serialized form, or every re-read would look like a change.
            var history = MergeHistory(row.HistoryJson, remote.Conversations);
            if (history != MergeHistory(row.HistoryJson, [])) row.HistoryJson = history;
            row.ExpiresAt = remote.ExpiresAt; row.LastRemoteModifiedAt = remote.LastModifiedAt ?? row.LastRemoteModifiedAt; row.CreatedAt ??= remote.CreatedAt;
            ReconcileAnswerSubmission(row, remote, now);
            row.LastSyncedAt = now;
            // The version moves only when the question really changed. Re-reading an unchanged question every
            // few minutes used to move it too, so an answer typed in the meantime was refused as stale.
            lastQuestionChanged = isNew || QuestionChanged(row);
            lastQuestionStale = false;
            if (lastQuestionChanged) row.BumpVersion();
        }
        if (isNew) db.MarketplaceQuestions.Add(row);
        return isNew;
    }

    private bool QuestionChanged(MarketplaceQuestion row)
    {
        var entry = db.Entry(row);
        entry.DetectChanges();
        return entry.Properties.Any(property => property.IsModified
            && property.Metadata.Name is not (nameof(MarketplaceQuestion.LastSyncedAt) or nameof(MarketplaceQuestion.Version)));
    }

    internal static void ReconcileAnswerSubmission(MarketplaceQuestion row, RemoteMarketplaceQuestion remote, DateTimeOffset now)
    {
        var submittedAt = QuestionAnswerSubmission.SubmittedAt(row.AnswerSubmissionKey);
        var resolution = MarketplaceQuestionAnswerReconciliationPolicy.Evaluate(remote, row.PendingAnswerText, submittedAt);
        if (resolution == QuestionAnswerSubmissionReconciliation.Confirmed)
        {
            row.AnswerSubmissionStatus = "CONFIRMED";
            row.PendingAnswerText = null;
            row.Status = "ANSWERED";
            return;
        }

        // An answer counted as not delivered can still turn up on the marketplace later (O18): it is settled like any
        // other submission, so the panel stops offering it for a resend that would give the customer two answers.
        if (resolution == QuestionAnswerSubmissionReconciliation.Rejected
            && row.AnswerSubmissionStatus is "SUBMITTING" or "UNKNOWN" or "SUBMITTED" or "NOT_DELIVERED")
        {
            // The answer was refused: the submission ends and the seller can
            // write a new one; the question keeps the marketplace's status.
            row.AnswerSubmissionStatus = "REJECTED";
            row.PendingAnswerText = null;
            return;
        }

        if (resolution == QuestionAnswerSubmissionReconciliation.Submitted
            && row.AnswerSubmissionStatus is "SUBMITTING" or "UNKNOWN" or "SUBMITTED" or "NOT_DELIVERED")
        {
            row.AnswerSubmissionStatus = "SUBMITTED";
            row.PendingAnswerText = null;
            // An answer held for the marketplace's approval says so; otherwise it is sent and being confirmed.
            row.Status = remote.Status.Equals("WAITING_FOR_APPROVE", StringComparison.OrdinalIgnoreCase) ? "WAITING_FOR_APPROVE" : "ANSWER_SUBMITTED";
            return;
        }

        var stillOpenRemotely = remote.Status.Equals("WAITING_FOR_ANSWER", StringComparison.OrdinalIgnoreCase)
            || remote.Status.Equals("REJECTED", StringComparison.OrdinalIgnoreCase);
        // An answer whose request broke off and that the marketplace still does not show after a while did not
        // arrive: the question is the seller's again (with the marketplace's status) and the draft is kept, instead
        // of staying locked as "sent" and being re-read every five minutes forever.
        if (stillOpenRemotely && row.AnswerSubmissionStatus is "SUBMITTING" or "UNKNOWN"
            && QuestionAnswerSubmission.NotDelivered(submittedAt, now))
        {
            row.AnswerSubmissionStatus = "NOT_DELIVERED";
            row.Status = remote.Status.ToUpperInvariant();
            return;
        }

        if (stillOpenRemotely && row.AnswerSubmissionStatus is "SUBMITTING" or "UNKNOWN" or "SUBMITTED")
            row.Status = "ANSWER_SUBMITTED";
    }

    private static string? MergeHistory(string? existingJson, IReadOnlyList<RemoteQuestionConversation> incoming)
    {
        var history = ReadHistory(existingJson).ToList();
        foreach (var message in incoming)
        {
            history = MarketplaceQuestionHistory.Deduplicate(history.Append(message)).ToList();
        }
        return history.Count == 0 ? null : JsonSerializer.Serialize(history.OrderBy(message => message.CreatedAt is null).ThenBy(message => message.CreatedAt));
    }
    private static IReadOnlyList<RemoteQuestionConversation> ReadHistory(string? json)
    {
        try
        {
            return MarketplaceQuestionHistory.Deduplicate(json is null
        ? [] : JsonSerializer.Deserialize<RemoteQuestionConversation[]>(json, JsonOptions) ?? []);
        }
        catch (JsonException) { return []; }
    }
    private async Task<MarketplaceQuestionView> WithProductImageAsync(Guid tenantId, MarketplaceQuestionView view, CancellationToken cancellationToken) =>
        (await QuestionProductImages.FillAsync(db, tenantId, [view], cancellationToken))[0];

    private static MarketplaceQuestionView Map(MarketplaceQuestion row, string platformCode, string storeName)
    {
        var (subject, text) = SubjectAndText(platformCode, row.QuestionSubject, row.QuestionText);
        return new(row.Id, row.ConnectionId, platformCode, storeName, row.ExternalQuestionId, row.Kind, row.Status, text, row.ProductName,
            row.ProductImageUrl, row.ProductSku, row.ProductBarcode, row.ProductModelCode, row.CustomerName, row.ExternalOrderNumber,
            ReadHistory(row.HistoryJson), row.CreatedAt, row.ExpiresAt, row.LastRemoteModifiedAt, row.LastSyncedAt, row.Version, row.ProductUrl,
            row.AnswerSubmissionStatus, row.AnswerSubmissionStatus == "NOT_DELIVERED" ? row.PendingAnswerText : null, subject);
    }

    // n11 questions read before the subject was kept apart were stored as "{questionSubject}: {question}" by the
    // mapper; they are shown split the same way (the stored text is left as it is). Other marketplaces send no subject.
    private static readonly System.Text.RegularExpressions.Regex StoredN11Subject = new(@"^(?<subject>[^:\r\n]{1,60}):\s+(?<text>\S[\s\S]*)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static (string? Subject, string Text) SubjectAndText(string platformCode, string? subject, string text)
    {
        // An empty subject is n11's "no subject" for a question read after the split: its text is never cut.
        if (subject is not null) return (string.IsNullOrWhiteSpace(subject) ? null : subject.Trim(), text);
        if (!string.Equals(platformCode, PlatformCodes.N11, StringComparison.OrdinalIgnoreCase)) return (null, text);
        var match = StoredN11Subject.Match(text);
        return match.Success ? (match.Groups["subject"].Value.Trim(), match.Groups["text"].Value) : (null, text);
    }
    // The catch-up of the live read (owner, 29 Nov 2026): a question read whose last success is older than its live window
    // (14 days, Hepsiburada 7) reads from a day before that success up to now, never before PlatformHistoryLimits (three
    // months, Hepsiburada one: the panel's question history; none of the four question services documents an oldest
    // date). Trendyol takes at most two weeks per request and silently cuts a longer range at start + 2 weeks
    // (trendyol-api-son.md "Müşteri Sorularını Çekme"), so its range is read in 14-day windows, oldest first; the other
    // three take the range in one request, as their history import already does. The start and the window reached are
    // kept on a cursor of their own (QUESTIONS_CATCH_UP: LastModifiedWatermark = start, OpaqueCursor = window), because the
    // state's LastSuccessAt moves after every run while the catch-up spans several. Only reads.
    internal const string CatchUpResource = "QUESTIONS_CATCH_UP";

    internal sealed class QuestionCatchUp(SyncCursor cursor, IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> windows, int index)
    {
        public SyncCursor Cursor { get; } = cursor;
        public IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> Windows { get; } = windows;
        public int Index { get; set; } = index;
    }

    // Where a catch-up starts, or null when the live window covers everything since the last success.
    internal static DateTimeOffset? CatchUpStart(string platformCode, DateTimeOffset? lastSuccessAt, DateTimeOffset liveStart, DateTimeOffset now)
    {
        if (lastSuccessAt is not { } last || last >= liveStart) return null;
        var start = last.ToUniversalTime().AddDays(-1);
        var floor = PlatformHistoryLimits.InitialStart(platformCode, PlatformHistoryKind.Questions, now);
        return start < floor ? floor : start;
    }

    internal static IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> CatchUpWindows(string platformCode, DateTimeOffset start, DateTimeOffset now) =>
        platformCode == PlatformCodes.Trendyol ? WindowsOldestFirst(start, now, TimeSpan.FromDays(14)).ToList() : [(start, now)];

    private async Task<QuestionCatchUp?> CatchUpAsync(Guid tenantId, Guid connectionId, string platformCode, MarketplaceQuestionSyncState state, DateTimeOffset now, DateTimeOffset liveStart, int pageBase, CancellationToken cancellationToken)
    {
        var cursor = await db.SyncCursors.SingleOrDefaultAsync(row => row.TenantId == tenantId && row.ConnectionId == connectionId && row.ResourceType == CatchUpResource, cancellationToken);
        if (cursor?.LastModifiedWatermark is { } running)
        {
            var windows = CatchUpWindows(platformCode, running, now);
            var index = int.TryParse(cursor.OpaqueCursor, NumberStyles.None, CultureInfo.InvariantCulture, out var stored) ? stored : 0;
            return windows.Count == 0 ? null : new QuestionCatchUp(cursor, windows, Math.Clamp(index, 0, windows.Count - 1));
        }
        if (CatchUpStart(platformCode, state.LastSuccessAt, liveStart, now) is not { } start) return null;
        if (cursor is null)
        {
            cursor = new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = CatchUpResource, Version = 1 };
            db.SyncCursors.Add(cursor);
        }
        SyncCursorWrites.SetWatermark(cursor, start);
        SyncCursorWrites.SetCursor(cursor, "0");
        cursor.LastAttemptAt = now;
        cursor.BumpVersion();
        // The catch-up reads every status and kind of each window from the first page.
        state.HistoryStatusIndex = 0;
        state.HistoryKindIndex = 0;
        state.HistoryPageIndex = pageBase;
        state.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        var catchUpWindows = CatchUpWindows(platformCode, start, now);
        return catchUpWindows.Count == 0 ? null : new QuestionCatchUp(cursor, catchUpWindows, 0);
    }

    private static IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> WindowsOldestFirst(DateTimeOffset start, DateTimeOffset end, TimeSpan maximum)
    {
        for (var cursor = start; cursor < end; cursor = cursor.Add(maximum)) yield return (cursor, cursor.Add(maximum) < end ? cursor.Add(maximum) : end);
    }
    private sealed class QuestionSyncException(AdapterError error) : Exception(error.SafeMessage) { public AdapterError Error { get; } = error; }
}

// Audit entries of question reports. The idempotency key is kept only as a short hash next to the reason code.
internal static class QuestionReportAudit
{
    public const string TargetType = "MarketplaceQuestion";
    public const string Started = "QUESTION_REPORT_STARTED";
    public const string Reported = "QUESTION_REPORTED";
    public const string Failed = "QUESTION_REPORT_FAILED";
    public const string Unknown = "QUESTION_REPORT_RESULT_UNKNOWN";

    public static string KeyHash(string idempotencyKey) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(idempotencyKey)))[..16].ToLowerInvariant();

    public static string Reason(string platformCode, string reasonCode, string keyHash)
    {
        var code = reasonCode.Trim().ToUpperInvariant();
        if (code.Length > 64) code = code[..64];
        return $"{platformCode}:{code};key:{keyHash}";
    }
}

// What a marketplace accepts as an answer. Trendyol refuses answers shorter
// than 10 characters; every marketplace refuses contact details (links,
// e-mail addresses, phone numbers) in answers, so they are stopped here
// instead of coming back as a rejected answer.
internal static class QuestionAnswerPolicy
{
    private static readonly System.Text.RegularExpressions.Regex Url = new(@"(https?://|www\.)\S+", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex Email = new(@"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    // Turkish mobile numbers (5xx with a 0/+90 prefix; without one only real operator codes 501-507, 530-559
    // and 561, so Hepsiburada package numbers such as 5000031618 are not taken for phones), landlines
    // (2xx-4xx, only with the prefix) and 444 numbers, with any separators.
    private static readonly System.Text.RegularExpressions.Regex Phone = new(
        @"(?<!\d)(?:(?:\+?90|0)[\s.\-]*\(?[2-5]\d{2}\)?|\(?5(?:0[1-7]|[3-5]\d|61)\)?)[\s.\-]*\d{3}[\s.\-]*\d{2}[\s.\-]*\d{2}(?!\d)|(?<!\d)444[\s.\-]*\d[\s.\-]*\d{3}(?!\d)",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static (int Minimum, int Maximum) LengthLimits(string? platformCode) =>
        string.Equals(platformCode, PlatformCodes.Trendyol, StringComparison.OrdinalIgnoreCase) ? (10, 2000) : (1, 2000);

    public static (string Code, string Message)? Validate(string? platformCode, string answer)
    {
        var text = answer.Trim();
        var (minimum, maximum) = LengthLimits(platformCode);
        if (text.Length < minimum || text.Length > maximum)
            return ("QUESTION_ANSWER_LENGTH", $"Cevap {minimum}–{maximum} karakter arasında olmalıdır.");
        if (Url.IsMatch(text)) return ("QUESTION_ANSWER_CONTENT", "Cevapta bağlantı (web adresi) paylaşılamaz.");
        if (Email.IsMatch(text)) return ("QUESTION_ANSWER_CONTENT", "Cevapta e-posta adresi paylaşılamaz.");
        if (Phone.IsMatch(text)) return ("QUESTION_ANSWER_CONTENT", "Cevapta telefon numarası paylaşılamaz.");
        return null;
    }
}
