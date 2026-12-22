using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MarketplaceHub.Application.Tests;

// Hepsiburada's listing list as `GET listings/merchantid/{m}?offset=&limit=` answers it, on made-up listings: no marketplace
// is called. A test caps the page, refuses a size or changes an answer.
internal sealed class HepsiburadaListingServer(IReadOnlyList<(string HbSku, string MerchantSku, int Stock)> listings) : HttpMessageHandler
{
    public List<string> Requests { get; } = [];
    public List<string> Methods { get; } = [];
    // The most listings a page holds whatever was asked (the answer names it as its limit).
    public int? Cap { get; init; }
    // A limit above this is refused with this status.
    public int? RefuseAbove { get; set; }
    public HttpStatusCode Refusal { get; init; } = HttpStatusCode.BadRequest;
    // The answer to (offset, limit) in place of the list's own; null keeps the list's own.
    public Func<int, int, HttpResponseMessage?>? Answer { get; set; }

    public static List<(string HbSku, string MerchantSku, int Stock)> Listings(int count) =>
        [.. Enumerable.Range(0, count).Select(index => ($"HBCV9{index:000000}", $"MADE-UP-{index:000}", index % 7))];

    public string Page(int offset, int limit, int? total = null, bool withTotal = true, bool empty = false)
    {
        var items = empty ? [] : listings.Skip(offset).Take(limit).Select(x => new
        {
            listingId = $"id-{x.HbSku}",
            hepsiburadaSku = x.HbSku,
            merchantSku = x.MerchantSku,
            price = 600m,
            salePrice = 500m,
            availableStock = x.Stock,
            isSalable = x.Stock > 0,
            deactivationReasons = x.Stock > 0 ? Array.Empty<string>() : ["StockIsLessThanOrEqualToZero"]
        }).ToArray();
        return withTotal
            ? JsonSerializer.Serialize(new { listings = items, totalCount = total ?? listings.Count, limit, offset })
            : JsonSerializer.Serialize(new { listings = items, limit, offset });
    }

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Methods.Add(request.Method.Method);
        Requests.Add(request.RequestUri!.PathAndQuery);
        var query = request.RequestUri.Query.TrimStart('?').Split('&').Select(part => part.Split('=')).ToDictionary(part => part[0], part => part[1]);
        var (offset, limit) = (int.Parse(query["offset"], CultureInfo.InvariantCulture), int.Parse(query["limit"], CultureInfo.InvariantCulture));
        if (Answer?.Invoke(offset, limit) is { } answer) return Task.FromResult(answer);
        if (RefuseAbove is { } most && limit > most) return Task.FromResult(Json("""{"message":"limit"}""", Refusal));
        return Task.FromResult(Json(Page(offset, Math.Min(limit, Cap ?? limit))));
    }

    public IHttpClientFactory Factory() => new ClientFactory(this);

    public static IOptions<HepsiburadaOptions> Settings { get; } = Options.Create(new HepsiburadaOptions { AuthenticationMode = "BASIC" });

    // The client as main had it (no page size kept): every walk at 10.
    public HepsiburadaHttpClient ClientAtTen(HepsiburadaAuthenticationHandler authentication) =>
        new(Factory(), authentication, Settings, TimeProvider.System, new ConfigurationBuilder().Build(), NullLogger<HepsiburadaHttpClient>.Instance);

    public static HepsiburadaAuthenticationHandler Authentication(AppDbContext db, IDataProtectionProvider protection) =>
        new(db, protection, Settings, NullLogger<HepsiburadaAuthenticationHandler>.Instance);

    public static PlatformCredential Credential(PlatformConnection connection, IDataProtectionProvider protection, DateTimeOffset at) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = connection.TenantId,
        ConnectionId = connection.Id,
        CredentialType = "BASIC",
        MaskedHint = "***",
        CreatedAt = at,
        Version = 1,
        ProtectedPayload = BoundSecret.ProtectForConnection(protection.CreateProtector(BoundSecret.CredentialPurpose), connection.TenantId, connection.Id, """{"ApiKey":"made-up","ApiSecret":"made-up"}""")
    };

    private sealed class ClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
