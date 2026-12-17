using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// A model's import failure in a sentence the owner reads, where the database's refusal has a known cause; null otherwise
// (the issue then carries the database detail only). Both causes are another writer saving the same mapping at the same
// moment, and the next run finds it saved.
internal static class ImportFailureReasons
{
    public static string? Of(Exception root) => root switch
    {
        // B-5: a category mapping saved by another import of the connection.
        PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, TableName: "category_mappings" } =>
            "Kategori eşlemesi aynı anda başka bir aktarımda kaydedildi; ürün bir sonraki aktarımda alınır.",
        // The marketplace field (or the attribute's mapping of it) saved by another import or by a person
        // (UX_attribute_mappings_field, UX_attribute_mappings_local_remote_scope; 17 Dec 2026).
        PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, TableName: "attribute_mappings" } =>
            "Pazaryeri alanı aynı anda başka bir aktarımda ya da elle bir panel özelliğine eşlendi; ürün bir sonraki aktarımda alınır.",
        _ => null
    };
}
