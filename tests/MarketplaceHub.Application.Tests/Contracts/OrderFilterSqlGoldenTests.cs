using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The SQL the order list's filters (ApplyOrderFilters) compose for every filter family and value, pinned as a golden
// before the method is split into one stage per family (method split plan, 13 Dec 2026): a split that changes a
// predicate, a parameter, its name or the order the filters are applied in changes this file. No database: the query is
// only translated (ToQueryString). Rewrite only on purpose (MARKETPLACEHUB_UPDATE_GOLDENS, GoldenUpdatePolicy).
public sealed partial class OrderFilterSqlGoldenTests
{
    private static readonly Guid TenantId = Guid.Parse("0e7d0000-0000-7000-8000-000000000001");
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 9, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset From = new(2026, 12, 1, 0, 0, 0, TimeSpan.FromHours(3));
    private static readonly DateTimeOffset To = new(2026, 12, 10, 23, 59, 59, TimeSpan.FromHours(3));

    private static IEnumerable<(string Name, OrderListQuery Query)> Combinations()
    {
        yield return ("none", new OrderListQuery());
        yield return ("label-printed", new OrderListQuery(LabelPrinted: true));
        yield return ("label-not-printed", new OrderListQuery(LabelPrinted: false));
        foreach (var invoice in new[] { "ALL", "FATURA_KESILDI", "FATURA_KONTROLDE", "FATURA_PLATFORMA_AKTARILMADI", "FATURA_INCELEME_GEREKLI", "FATURA_REDDEDILDI", "FATURA_BELIRSIZ", "FATURA_IPTAL", "FATURA_PLATFORMA_BEKLIYOR", "FATURA_BEKLIYOR", "FATURA_ISLENIYOR", " fatura_kesildi ", "NO_SUCH" })
            yield return ($"invoice {invoice}", new OrderListQuery(Invoice: invoice));
        foreach (var type in new[] { "KURUMSAL", "KURUMSAL_VERGI_NO_YOK", "KURUMSAL_VERGI_NO_BELIRSIZ", "BIREYSEL", "OTHER" })
            yield return ($"invoice-type {type}", new OrderListQuery(InvoiceType: type));
        foreach (var region in new[] { "MICRO_EXPORT", "TR", "UNKNOWN", "OTHER" })
            yield return ($"region {region}", new OrderListQuery(InvoiceRegion: region));
        foreach (var status in new[] { "ALL", "LATE", "CANCELLED", "PARTIALLY_CANCELLED", "PENDING", "NEW", "PROCESSING", "SHIPPED", "DELIVERED", "ON_HOLD", "RETURNED", "RETURN_IN_TRANSIT", "MANUAL_REVIEW", "PAYMENT_PENDING", "UNDELIVERED", "RESENT", "UNVERIFIED", " new " })
            yield return ($"status {status}", new OrderListQuery(Status: status));
        yield return ("status RESENT not shipped", new OrderListQuery(Status: "RESENT", ResentNotShipped: true));
        yield return ("search text", new OrderListQuery(Search: "Işıklı elbise"));
        yield return ("search number", new OrderListQuery(Search: "10293847"));
        yield return ("search text readonly", new OrderListQuery(Search: "Işıklı elbise", SearchPersonalData: false));
        yield return ("search blank", new OrderListQuery(Search: "   "));
        yield return ("platforms", new OrderListQuery(Platforms: ["trendyol", " HEPSIBURADA ", "", "TRENDYOL"], Platform: "N11"));
        yield return ("platform", new OrderListQuery(Platform: " n11 "));
        yield return ("platform ALL", new OrderListQuery(Platform: "ALL"));
        yield return ("listing OPEN", new OrderListQuery(Listing: "open"));
        yield return ("listing CLOSED", new OrderListQuery(Listing: "CLOSED"));
        yield return ("micro-export", new OrderListQuery(MicroExport: true));
        yield return ("partial-cancel", new OrderListQuery(PartialCancel: true));
        yield return ("cargo", new OrderListQuery(Cargo: " ARAS "));
        yield return ("cargo ALL", new OrderListQuery(Cargo: "ALL"));
        yield return ("cargo company", new OrderListQuery(Cargo: "PTT Kargo", CargoNames: ["PTT Kargo", "PTT Kargo Marketplace", "ptt"]));
        yield return ("dates", new OrderListQuery(DateFrom: From, DateTo: To));
        yield return ("cancel range", new OrderListQuery(CancelFrom: From, CancelTo: To));
        yield return ("cancel from", new OrderListQuery(CancelFrom: From));
        yield return ("everything", new OrderListQuery(Status: "RESENT", Search: "Işıklı 123", Platform: "TRENDYOL", Listing: "OPEN", Cargo: "ARAS", Invoice: "FATURA_BEKLIYOR", InvoiceType: "KURUMSAL", InvoiceRegion: "TR", DateFrom: From, DateTo: To, LabelPrinted: false, CancelFrom: From, CancelTo: To, PartialCancel: true, MicroExport: true, ResentNotShipped: true));
        yield return ("everything late", new OrderListQuery(Status: "LATE", Search: "elbise", Platforms: ["PTTAVM"], Listing: "CLOSED", Invoice: "FATURA_KONTROLDE", InvoiceType: "BIREYSEL", InvoiceRegion: "MICRO_EXPORT", DateTo: To, LabelPrinted: true, CancelTo: To));
    }

    [Fact]
    public void EveryFilterCombination_ComposesThePinnedSql()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=127.0.0.1;Port=1;Database=model-only;Timeout=2").Options;
        var rows = new List<object>();
        foreach (var (name, filter) in Combinations())
        {
            using var db = new AppDbContext(options);
            var service = new MarketplaceSalesService(db, null!, null!, null!, null!, null!, null!, new FixedClock(Now));
            IQueryable<Order> query = db.Orders.AsNoTracking().Where(order => order.TenantId == TenantId);
            service.ApplyOrderFilters(ref query, filter, TenantId);
            rows.Add(new { Name = name, Sql = PositionalParameters(query.ToQueryString()).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n') });
        }
        ContractFixture.MatchesGolden("Orders/order-filter-sql.golden.json", rows);
    }

    // EF names a parameter after the captured variable's closure field (e.g. "_8__locals1_tenantId"), which follows where
    // the C# compiler put the variable, not what the query does: each name becomes @p<n> in order of first appearance, so
    // the golden pins every parameter's place and value (the "-- @p0='…'" lines), not the compiler's naming.
    private static string PositionalParameters(string sql)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        return ParameterPattern().Replace(sql, match =>
        {
            if (!names.TryGetValue(match.Value, out var token)) names[match.Value] = token = $"@p{names.Count}";
            return token;
        });
    }

    [GeneratedRegex("@[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex ParameterPattern();

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
