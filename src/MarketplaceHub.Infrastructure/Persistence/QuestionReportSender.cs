using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.Extensions.Logging;
using static MarketplaceHub.Infrastructure.Persistence.MarketplaceQuestionService;

namespace MarketplaceHub.Infrastructure.Persistence;

// The send step of MarketplaceQuestionService.ReportAsync, moved out verbatim: the report goes to the marketplace once the Started
// audit row is saved, and every outcome but success is written to the audit log here. Null means the marketplace took the report;
// otherwise the result is the one ReportAsync returns.
internal static class QuestionReportSender
{
    internal static async Task<ServiceResult<MarketplaceQuestionView>?> SendAsync(AppDbContext db, IQuestionPort port, TimeProvider timeProvider, ILogger logger,
        Guid tenantId, Guid userId, MarketplaceQuestion question, AdapterContext context, QuestionReportReason reason, string? note, string target,
        string auditReason, string correlationId, CancellationToken cancellationToken)
    {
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
            return ServiceResult<MarketplaceQuestionView>.Fail(sent.Error.Code, sent.Error.InlineMessage(uncertain), sent.Error.HttpStatus ?? 502);
        }
        return null;

        static string Truncate(string value) => value.Length <= 512 ? value : value[..512];
    }
}
