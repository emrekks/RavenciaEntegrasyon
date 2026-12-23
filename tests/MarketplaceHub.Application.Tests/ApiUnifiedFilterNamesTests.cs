using System.Net;
using System.Text.RegularExpressions;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// API-GUVENLIK-8 b: the unified filter names (platforms, dateFrom, dateTo) answer what the old spellings answered. A tenant
// of its own (the paging tests count their tenant's rows) holds, for every list, a row each filter keeps and one it leaves
// out: two answers without a row, or with the filter ignored on both sides, would agree and prove nothing.
[Collection("postgres-integration")]
public sealed class ApiUnifiedFilterNamesTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private static readonly DateTimeOffset Today = new(DateTimeOffset.UtcNow.UtcDateTime.Date, TimeSpan.Zero);
    private static readonly DateTimeOffset InPeriod = Today.AddDays(-15);
    private static readonly DateTimeOffset BeforePeriod = Today.AddDays(-45);

    [PostgreSqlFact]
    public async Task TheUnifiedFilterNamesAnswerWhatTheOldNamesAnswer()
    {
        await SeedAsync();
        var (client, _, signIn) = await fixture.SignInAsync(MembershipRole.Owner, ownNetwork: true);
        using (client)
        using (signIn)
        {
            Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
            var (from, to) = ($"{Today.AddDays(-20):yyyy-MM-dd}", $"{Today.AddDays(-10):yyyy-MM-dd}");
            var moment = Uri.EscapeDataString($"{from}T00:00:00+03:00");
            // The notification centre keeps a week (PanelNotificationPolicy.Retention).
            var noticeMoment = Uri.EscapeDataString($"{Today.AddDays(-2):yyyy-MM-dd}T00:00:00+03:00");
            var days = ($"from={from}&to={to}", $"dateFrom={from}&dateTo={to}");
            var since = ($"from={moment}", $"dateFrom={moment}");
            var platforms = ("platformCodes=TRENDYOL", "platforms=TRENDYOL");
            foreach (var (path, filters) in new (string, (string Old, string Unified)[])[]
            {
                ("/api/v1/reports/sales", [days, platforms]),
                ("/api/v1/reports/stock", [days, platforms]),
                ("/api/v1/reports/order-profitability", [days, platforms, ("limit=20", "pageSize=20")]),
                ("/api/v1/reports/payouts", [platforms]),
                ("/api/v1/dashboard/performance", [days]),
                ("/api/v1/notifications", [($"from={noticeMoment}", $"dateFrom={noticeMoment}")]),
                ("/api/v1/product-activity/counts", [since]),
                ("/api/v1/price-stock-send-log/counts", [since]),
                ("/api/v1/jobs/counts", [($"since={moment}", $"dateFrom={moment}")]),
                ("/api/v1/invoice-workspace/page", [platforms, since]),
                // Round 8: the single-platform lists take platforms as one code; several are refused.
                ("/api/v1/products", [("platform=TRENDYOL", "platforms=TRENDYOL")]),
                ("/api/v1/questions", [("platform=TRENDYOL", "platforms=TRENDYOL")]),
            })
            {
                var answer = await ReadAsync(client, path, filters.Select(filter => filter.Old));
                Assert.Equal(answer, await ReadAsync(client, path, filters.Select(filter => filter.Unified)));
                foreach (var left in filters)
                    Assert.True(answer != await ReadAsync(client, path, filters.Where(filter => filter != left).Select(filter => filter.Unified)),
                        $"{path}: {left.Unified} changes nothing in the seeded data, so its two names are not compared");
            }
            foreach (var list in new[] { "/api/v1/products", "/api/v1/questions" })
            {
                using var refused = await client.GetAsync($"{list}?platforms=TRENDYOL,N11");
                Assert.True(refused.StatusCode == HttpStatusCode.BadRequest, $"{list}: {(int)refused.StatusCode}");
            }
            // When both come, the unified name wins.
            Assert.Equal(await ReadAsync(client, "/api/v1/reports/sales", [days.Item2]), await ReadAsync(client, "/api/v1/reports/sales", ["from=2020-01-01&to=2020-01-02", days.Item2]));
        }
    }

    private static async Task<string> ReadAsync(HttpClient client, string path, IEnumerable<string> filters)
    {
        var url = $"{path}?{string.Join('&', filters)}";
        using var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{url}: {(int)response.StatusCode} {body}");
        // A report says when it was made (a moment with fractions of a second); two reads differ only there.
        return Regex.Replace(body, @"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d+\+00:00", "T");
    }

    // Per platform and moment: an order with its package, a card linked to the store, and one row of every log.
    private async Task SeedAsync()
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        foreach (var platform in new[] { "TRENDYOL", "N11" })
        {
            var connectionId = Guid.CreateVersion7();
            db.PlatformConnections.Add(new PlatformConnection
            {
                Id = connectionId,
                TenantId = fixture.TenantId,
                PublicId = Guid.CreateVersion7(),
                PlatformCode = platform,
                Environment = "PRODUCTION",
                DisplayName = $"{platform} {fixture.Run}",
                ExternalStoreId = $"store-{connectionId:N}",
                Status = "ACTIVE",
                ApiVersion = "V1",
                SettingsJson = "{}",
                Version = 1
            });
            foreach (var at in new[] { InPeriod, BeforePeriod })
            {
                var noticeAt = Today.AddDays(at == InPeriod ? -1 : -4);
                var tag = $"{platform}-{at:MMdd}-{fixture.Run}";
                var order = new Order
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = fixture.TenantId,
                    ConnectionId = connectionId,
                    ExternalOrderId = tag,
                    OrderNumber = tag,
                    Currency = "TRY",
                    GrossAmount = 100m,
                    NetAmount = 100m,
                    OrderedAt = at,
                    LastRemoteModifiedAt = at,
                    CustomerSnapshotJson = "{}",
                    ShipmentAddressSnapshotJson = "{}",
                    InvoiceAddressSnapshotJson = "{}",
                    DerivedStatus = "NEW",
                    CreatedAt = at,
                    UpdatedAt = at,
                    Version = 1
                }.Derived();
                db.Orders.Add(order);
                db.ShipmentPackages.Add(new ShipmentPackage
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = fixture.TenantId,
                    ConnectionId = connectionId,
                    OrderId = order.Id,
                    ExternalPackageId = tag,
                    GrossAmount = 100m,
                    NetAmount = 100m,
                    Status = ShipmentPackageStatus.New,
                    RawStatus = "open",
                    StatusOccurredAt = at,
                    MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown,
                    CreatedAt = at,
                    UpdatedAt = at,
                    Version = 1
                });
                var sku = $"FLT-{Guid.NewGuid():N}";
                var product = new Product { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, Title = $"Süzgeç {tag}", Description = "", VatRate = 10m, VatInclusion = "INCLUDED", DefaultListPrice = 0m, DefaultSalePrice = 0m, Status = ProductStatus.Active, CreatedAt = at, UpdatedAt = at, Version = 1 };
                var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ProductId = product.Id, Sku = sku, SkuNormalized = sku.Replace("-", "", StringComparison.Ordinal), OptionSignature = "Beden: M", Status = ProductStatus.Active, CreatedAt = at, UpdatedAt = at, Version = 1 };
                db.Products.Add(product);
                db.ProductVariants.Add(variant);
                db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connectionId, ProductId = product.Id, ExternalId = tag, SyncStatus = "SYNCED", Version = 1 });
                db.ProductChangeEntries.Add(new ProductChangeEntry { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ProductId = product.Id, VariantId = variant.Id, Kind = ProductChangeKinds.Field, Field = ProductChangeFields.Cost, PreviousValue = "70,00", NewValue = "80,00", Source = "EDITOR", CorrelationId = "filter-names", OccurredAt = at });
                db.PriceStockSendLogs.Add(new PriceStockSendLog { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connectionId, PlatformCode = platform, JobId = Guid.CreateVersion7(), VariantId = variant.Id, Barcode = "b", NewQuantity = 1m, NewSalePrice = 500m, NewListPrice = 600m, Currency = "TRY", Trigger = PriceStockSendTriggers.Reconcile, Result = "UNKNOWN", CreatedAt = at });
                db.PanelNotifications.Add(new PanelNotification { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, UserId = null, ClientKey = tag, Severity = "ERROR", Category = "ATTENTION", Title = "İş Başarısız", Message = "Bir iş başarısız oldu.", CreatedAt = noticeAt, UpdatedAt = noticeAt });
                db.MarketplaceQuestions.Add(new MarketplaceQuestion { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connectionId, ExternalQuestionId = tag, Kind = "PRODUCT", Status = "WAITING_FOR_ANSWER", QuestionText = "Soru", CreatedAt = at, LastSyncedAt = at });
                db.IntegrationJobs.Add(new IntegrationJob
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = fixture.TenantId,
                    ConnectionId = connectionId,
                    JobType = MarketplaceJobTypes.ProductUpdate,
                    PayloadJson = "{}",
                    PayloadVersion = 1,
                    PayloadHash = "h",
                    JobDedupKey = tag,
                    EffectIdempotencyKey = tag,
                    Status = JobStatus.Succeeded,
                    AvailableAt = at,
                    CorrelationId = tag,
                    CreatedAt = at,
                    CompletedAt = at,
                    Version = 1
                }.Stamped());
            }
        }
        await db.SaveChangesAsync();
    }
}
