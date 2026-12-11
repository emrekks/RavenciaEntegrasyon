using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// The catalog's failure answers (CatalogService): validation, not found, conflict, code clash and stale version.
internal static class CatalogResults
{
    internal static ServiceResult<T> Invalid<T>(string field, string message) => ServiceResult<T>.Fail("VALIDATION_FAILED", message, 422, new Dictionary<string, string[]> { [field] = [message] });

    internal static ServiceResult<T> NotFound<T>() => ServiceResult<T>.Fail("RESOURCE_NOT_FOUND", "Kayıt bulunamadı.", 404);

    internal static ServiceResult<T> Conflict<T>(string code, string message) => ServiceResult<T>.Fail(code, message, 409);

    // A code clash names each code and the card holding it; the editor marks the rows from the field errors.
    internal static ServiceResult<T> CodeConflict<T>(string code, string lead, IReadOnlyCollection<VariantCodeAvailability.TakenVariantCode> taken)
    {
        var (message, fields) = VariantCodeAvailability.Describe(lead, taken);
        return ServiceResult<T>.Fail(code, message, 409, fields);
    }

    internal static ServiceResult<T> Precondition<T>(long version) => ServiceResult<T>.Fail("CONCURRENCY_CONFLICT", "Kayıt siz düzenlerken başka bir işlemle güncellendi. Sayfayı yenileyip tekrar deneyin.", 412);
}
