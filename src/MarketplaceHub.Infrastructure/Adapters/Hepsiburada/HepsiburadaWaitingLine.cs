using System.Text.Json;

namespace MarketplaceHub.Infrastructure.Adapters.Hepsiburada;

// L03-1: a product import line that waits because Hepsiburada opened a task or matched the product to one of its own says so: the
// state as Hepsiburada wrote it, then what it asks for (the same reasons a refused line carries). Null for every other state.
internal static class HepsiburadaWaitingLine
{
    public static IReadOnlyList<string>? Reasons(JsonElement item, string productStatus, string normalizedStatus) =>
        normalizedStatus is "GOREV_ACILMIS" or "ESLESEN" or "PRE_MATCHED" or "MATCHED_WITH_STAGED" or "ON_KATALOG_ESLESEN"
            ? [$"Hepsiburada'daki durumu: {productStatus.Trim()}", .. HepsiburadaJsonMapper.ProductImportReasons(item)]
            : null;
}
