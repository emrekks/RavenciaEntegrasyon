using System.Globalization;
using System.Net;
using System.Text.Json;
using MarketplaceHub.Application;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Adapters.Hepsiburada;

// One page of the walk over every listing of a merchant (`GET listings/merchantid/{m}` without a filter): the comparison
// reads, LISTING_VERIFY and the full product import. Lookups by a code, reads by update time, orders and packages do not
// come here and keep their own limits.
//   Size: a fresh walk asks for the page size proven on the connection (HepsiburadaListingPageSizes, 10 until then), at
//   most Hepsiburada:ListingPageSize. A walk above 10 names its size in the next cursor ("200:100"), so it keeps
//   the size over slices and retries, and its rules after a refusal ("200:10"); a walk at 10 has the plain offset.
//   End: only the answer's own total ends the walk. Without a total, or with an empty page before it, the page is an error
//   the job retries, never the end of the list (a silent cut). The offset moves by the listings received, so a page
//   Hepsiburada caps below the size asked skips nothing.
//   Refusal: a 400 or 422 to a size above 10 is asked again at 10 from the same offset; answered, 10 is remembered.
internal static class HepsiburadaListingWalk
{
    internal readonly record struct Position(int Offset, int? Size)
    {
        internal static Position Parse(string? cursor)
        {
            var parts = (cursor ?? "").Split(':');
            if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var offset)) return new(0, null);
            return parts.Length == 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                ? new(offset, Math.Clamp(size, 1, HepsiburadaListingPageSizes.Largest))
                : new(offset, null);
        }

        internal static string Next(int offset, int limit, bool sized) =>
            sized ? string.Create(CultureInfo.InvariantCulture, $"{offset}:{limit}") : offset.ToString(CultureInfo.InvariantCulture);
    }

    // The code a filter asks for and the queries tried in turn for it: a stock code alone (Sku) is one query.
    internal static (string? Code, string?[] Queries) Lookup(ProductReadFilter filter)
    {
        if (filter.Sku?.Trim() is { Length: > 0 } stockCode) return (stockCode, [$"merchantSkuList={Uri.EscapeDataString(stockCode)}"]);
        var code = !string.IsNullOrWhiteSpace(filter.ProductMainId) ? filter.ProductMainId : filter.Barcode;
        return (code, HepsiburadaHttpClient.ListingLookupQueries(code) is { Count: > 0 } queries ? [.. queries] : [null]);
    }

    internal static bool Covers(ProductReadFilter filter) =>
        filter is { CatalogStructure: false, ModifiedAfter: null, ArchivedOnly: false, Barcodes: null }
        && string.IsNullOrWhiteSpace(filter.ProductMainId) && string.IsNullOrWhiteSpace(filter.Barcode) && string.IsNullOrWhiteSpace(filter.Sku)
        && string.IsNullOrWhiteSpace(filter.ContentId) && string.IsNullOrWhiteSpace(filter.ProductUrl);

    internal static string Query(int offset, int limit) => string.Create(CultureInfo.InvariantCulture, $"offset={offset}&limit={limit}");

    internal static bool SizeRefused(AdapterError? error) => error?.HttpStatus is (int)HttpStatusCode.BadRequest or (int)HttpStatusCode.UnprocessableEntity;

    internal static async Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ReadAsync(HepsiburadaHttpClient client, HepsiburadaListingPageSizes? sizes, int ceiling, ILogger logger,
        HepsiburadaRequestContext account, AdapterPageRequest page, CancellationToken cancellationToken)
    {
        var connection = account.Connection;
        var position = Position.Parse(page.Cursor);
        var size = position.Size
            ?? (page.Cursor is null && sizes is not null
                ? Math.Clamp(Math.Min(await sizes.SizeAsync(connection.TenantId, connection.Id, cancellationToken), ceiling), 1, HepsiburadaListingPageSizes.Largest)
                : HepsiburadaListingPageSizes.Safe);
        var offset = position.Offset;
        var limit = Math.Clamp(page.Limit, 1, size);
        // A walk begun above 10 stays one after a refusal: its listings must still add up to the total.
        var sized = position.Size is not null || limit > HepsiburadaListingPageSizes.Safe;
        var response = await GetAsync(client, account, offset, limit, cancellationToken);
        if (limit > HepsiburadaListingPageSizes.Safe && SizeRefused(response.Error))
        {
            var refused = limit;
            limit = HepsiburadaListingPageSizes.Safe;
            var status = response.Error!.HttpStatus;
            response = await GetAsync(client, account, offset, limit, cancellationToken);
            if (response.IsSuccess && sizes is not null)
            {
                logger.LogWarning("Hepsiburada {Limit} ilanlık sayfayı reddetti (HTTP {Status}, offset {Offset}); okuma 10'a döndü. ConnectionId: {ConnectionId}", refused, status, offset, connection.Id);
                await sizes.SaveAsync(connection.TenantId, connection.Id, limit, HepsiburadaListingPageSizes.RefusedSource, $"limit={refused} offset={offset}: HTTP {status}", cancellationToken);
            }
        }
        using var document = response.Value;
        if (!response.IsSuccess) return AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Failure(response.Error!, response.RateLimit);
        try { return Page(document!.RootElement, offset, limit, sized, response.RateLimit); }
        catch (JsonException)
        {
            return AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Failure(new(AdapterErrorClass.ContractViolation, "HEPSIBURADA_LISTING_CONTRACT_INVALID",
                "Hepsiburada listing yanıtı beklenen sayfa sözleşmesiyle eşleşmiyor.", (int)HttpStatusCode.BadGateway, null, null));
        }
    }

    internal static Task<AdapterResult<JsonDocument>> GetAsync(HepsiburadaHttpClient client, HepsiburadaRequestContext account, int offset, int limit, CancellationToken cancellationToken) =>
        client.SendAsync(account, account.ListingBaseAddress, HttpMethod.Get, HepsiburadaHttpClient.Listings(account, Query(offset, limit)), content: null, cancellationToken);

    // The page size and offset a listing answer names back (getListings: both non-nullable).
    internal static (int? Limit, int? Offset) ListingEcho(JsonElement root)
    {
        var data = HepsiburadaJsonMapper.Unwrap(root);
        return data.ValueKind == JsonValueKind.Object ? (HepsiburadaJsonMapper.Integer(data, "limit", "Limit"), HepsiburadaJsonMapper.Integer(data, "offset", "Offset")) : (null, null);
    }

    private static AdapterResult<AdapterPageResult<RemoteCatalogProduct>> Page(JsonElement root, int offset, int limit, bool sized, RateLimitMetadata? rateLimit)
    {
        var (elements, answeredTotal) = HepsiburadaJsonMapper.ListingPage(root);
        if (answeredTotal is not { } total)
            return Unusable("HEPSIBURADA_LISTING_TOTAL_MISSING", "Hepsiburada ilan sayfası toplam ilan sayısını vermedi; listenin bittiği varsayılmadı, sayfa yeniden okunacak.", rateLimit);
        if (elements.Count == 0 && offset < total)
            return Unusable("HEPSIBURADA_LISTING_PAGE_EMPTY", $"Hepsiburada {TurkishNumber.Count(total)} ilanlık listenin {TurkishNumber.Count(offset)}. sırasında boş sayfa verdi; listenin bittiği varsayılmadı, sayfa yeniden okunacak.", rateLimit);
        // Only above 10: what Hepsiburada echoes at 10 was never recorded, and today's reads must not start to depend on it.
        if (sized && ListingEcho(root).Offset is { } echoed && echoed != offset)
            return Unusable("HEPSIBURADA_LISTING_OFFSET_IGNORED", $"Hepsiburada {TurkishNumber.Count(offset)}. sıradan istenen ilan sayfasına {TurkishNumber.Count(echoed)}. sıradan yanıt verdi; sayfa yeniden okunacak.", rateLimit);
        var next = offset + elements.Count;
        var hasMore = next < total;
        return AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(
            new(elements.Select(HepsiburadaJsonMapper.CatalogProduct).ToArray(), hasMore ? Position.Next(next, limit, sized) : null, hasMore, total) { TotalMustMatch = sized }, rateLimit);
    }

    // The same page may answer whole next time: retried by the job, and failed when it never does.
    private static AdapterResult<AdapterPageResult<RemoteCatalogProduct>> Unusable(string code, string message, RateLimitMetadata? rateLimit) =>
        AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Failure(new(AdapterErrorClass.TransientNetwork, code, message, null, TimeSpan.FromSeconds(15), null), rateLimit);
}
