using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

internal static class InvoicingResults
{
    internal static ServiceResult<T> Invalid<T>(string field, string message) => ServiceResult<T>.Fail("VALIDATION_FAILED", message, 422, new Dictionary<string, string[]> { [field] = [message] });

    internal static ServiceResult<T> Refuse<T>(InvoiceIssueRefusal refusal) => ServiceResult<T>.Fail(refusal.Code, refusal.Message, 422);

    internal static ServiceResult<T> NotFound<T>() => ServiceResult<T>.Fail("RESOURCE_NOT_FOUND", "Kayıt bulunamadı.", 404);

    internal static ServiceResult<T> BuyerRejected<T>() => ServiceResult<T>.Fail(InvoiceProblemNoticePolicy.BuyerRejectedRefusalCode, InvoiceProblemNoticePolicy.BuyerRejectedRefusalMessage, 409);

    internal static ServiceResult<T> Precondition<T>(long version) => ServiceResult<T>.Fail("CONCURRENCY_CONFLICT", "Kayıt siz düzenlerken başka bir işlemle güncellendi. Sayfayı yenileyip tekrar deneyin.", 412);

    internal static ServiceResult<T> CapabilityUnknown<T>(string capability) => ServiceResult<T>.Fail("EXTERNAL_WRITE_NOT_ENABLED", "Bu bağlantıda dış yazma işlemi etkin değil.", 422);
}
