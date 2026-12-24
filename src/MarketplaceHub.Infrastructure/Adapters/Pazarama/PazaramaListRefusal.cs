using System.Text.Json;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Adapters.Pazarama;

// A product list page Pazarama refused. Asked for one code, a list that holds no such product refuses with "Ürün bulunamadı"
// instead of an empty page: the answer is "not on this list" (as LookupPublicationAsync reads it) and the scan goes on to
// `next`. Any other refusal, and one of a whole-list read, is a failed read.
internal static class PazaramaListRefusal
{
    public static AdapterResult<AdapterPageResult<RemoteCatalogProduct>> Of(AdapterResult<JsonDocument> refused, string? code, string? next) =>
        code is not null && PazaramaProductWriteMapper.IsNotFoundAnswer(refused.Error!)
            ? AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new([], next, next is not null, null, []), refused.RateLimit)
            : AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Failure(refused.Error!, refused.RateLimit);
}
