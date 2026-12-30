using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Api.Security;

// Every exception that leaves an endpoint is answered in the panel's error shape (ApiProblems: Turkish title, code,
// correlationId, retryable), never with the framework's English ProblemDetails:
//   - a body or parameters that cannot be read (malformed JSON, a value of the wrong type, a missing body): 400 / 413;
//   - a row another session changed meanwhile (DbUpdateConcurrencyException): 409 CONCURRENCY_CONFLICT;
//   - a save that met another one on the same rows (40001, 40P01, or 55P03 when the model-row lock wait ran out, review
//     18 Nov 2026): 409 SAVE_CONFLICT_RETRY, try again (its transaction was rolled back);
//   - a write in a support session that got past SupportSessionMiddleware (SupportView): 403 SUPPORT_VIEW_ONLY;
//   - a tenant that was closed while its request ran (TenantGate): 403 TENANT_CLOSED;
//   - a screen's query cut by its workspace's limit (PanelRequestShare): 503 SCREEN_QUERY_TOO_LONG;
//   - an ArgumentException, in every endpoint group (RequestArgumentError): 400, and logged unless it is the panel's own check of the request;
//   - anything else: logged here with its stack trace and answered 500 INTERNAL_ERROR, without the exception's text.
// A request the client abandoned and a response already started keep the framework's handling.
public sealed class ApiExceptionHandler(ILogger<ApiExceptionHandler>? logger = null) : IExceptionHandler
{
    private static bool IsLockConflict(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.SerializationFailure or Npgsql.PostgresErrorCodes.DeadlockDetected or Npgsql.PostgresErrorCodes.LockNotAvailable }) return true;
        return false;
    }

    private static bool IsDeadlock(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.DeadlockDetected }) return true;
        return false;
    }

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (httpContext.Response.HasStarted) return false;
        if (exception is OperationCanceledException && httpContext.RequestAborted.IsCancellationRequested) return false;
        switch (exception)
        {
            case BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge }:
                await ApiProblems.WriteAsync(httpContext, "REQUEST_TOO_LARGE", "İstek gövdesi izin verilen boyutu aşıyor.", StatusCodes.Status413PayloadTooLarge);
                return true;
            case BadHttpRequestException:
                await ApiProblems.WriteAsync(httpContext, "INVALID_REQUEST_BODY", "İstek gövdesi veya parametreleri okunamadı; değerleri kontrol edip yeniden deneyin.", StatusCodes.Status400BadRequest);
                return true;
            case DbUpdateConcurrencyException:
                await ApiProblems.WriteAsync(httpContext, "CONCURRENCY_CONFLICT", "Kayıt başka bir oturumda değişti; sayfayı yenileyip yeniden deneyin.", StatusCodes.Status409Conflict);
                return true;
            case not null when IsLockConflict(exception):
                // A deadlock stays an Error line so the error scan sees a repeating one; a lock wait or a serialization retry is a Warning.
                logger?.Log(IsDeadlock(exception) ? LogLevel.Error : LogLevel.Warning, exception, "Save conflict for {Method} {Path}.", httpContext.Request.Method, httpContext.Request.Path.Value);
                await ApiProblems.WriteAsync(httpContext, "SAVE_CONFLICT_RETRY", "Kayıt aynı anda başka bir işlemle çakıştı; tekrar deneyin.", StatusCodes.Status409Conflict);
                return true;
            // A read that writes on its side: refused by the database itself. It is a fault of that endpoint, so it is logged.
            case not null when SupportSessionMiddleware.IsSupport(httpContext) && SupportView.Refused(exception):
                logger?.LogError(exception, "{Method} {Path} tried to write in a support session.", httpContext.Request.Method, httpContext.Request.Path.Value);
                await ApiProblems.WriteAsync(httpContext, SupportSessionMiddleware.RefusedCode, SupportSessionMiddleware.RefusedMessage, StatusCodes.Status403Forbidden);
                return true;
            case TenantClosedException:
                await ApiProblems.WriteAsync(httpContext, TenantGate.ClosedCode, TenantGate.ClosedSummary, StatusCodes.Status403Forbidden);
                return true;
            case not null when httpContext.RequestServices?.GetService<PanelRequestShare>() is { } share && share.Cut(exception):
                logger?.LogWarning(exception, "A query of {Method} {Path} ran longer than the workspace's {Seconds} s.", httpContext.Request.Method, httpContext.Request.Path.Value, share.QuerySeconds);
                await ApiProblems.WriteAsync(httpContext, PanelRequestShare.TooLongCode, share.TooLongMessage, StatusCodes.Status503ServiceUnavailable);
                return true;
            case ArgumentException argument:
                if (!RequestArgumentError.IsRequestCheck(argument))
                    logger?.LogError(argument, "Argument refused by deeper code for {Method} {Path}.", httpContext.Request.Method, httpContext.Request.Path.Value);
                var (code, message) = RequestArgumentError.From(argument);
                await ApiProblems.WriteAsync(httpContext, code, message, StatusCodes.Status400BadRequest);
                return true;
            default:
                // The framework does not log an exception a handler took (.NET 10), so it is logged here.
                logger?.LogError(exception, "Unhandled exception for {Method} {Path}.", httpContext.Request.Method, httpContext.Request.Path.Value);
                await ApiProblems.WriteAsync(httpContext, "INTERNAL_ERROR", $"Beklenmeyen bir hata oluştu; tekrar deneyin. Sürerse bu hata numarasını iletin: {httpContext.TraceIdentifier}", StatusCodes.Status500InternalServerError);
                return true;
        }
    }
}
