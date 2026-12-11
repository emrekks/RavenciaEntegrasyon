using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 11 Dec 2026: the comparison's link lookup (LinksByCode) was one WHERE with three OR-ed code keys that PostgreSQL answered by
// reading the whole connection. It is now three one-key queries joined by UNION. It must hand back exactly the links the OR
// form did, whatever the codes look like, and never a link of another store or tenant.
public sealed partial class MarketplaceComparisonPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task The_link_lookup_by_three_keys_returns_the_links_the_or_form_returned()
    {
        var tenant = NewTenant("link-lookup");
        var otherTenant = NewTenant("link-lookup-other");
        PlatformConnection Store(Tenant owner, string name) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = owner.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "TRENDYOL",
            Environment = "PRODUCTION",
            DisplayName = name,
            ExternalStoreId = $"store-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            ApiVersion = "V1",
            SettingsJson = "{}"
        };
        var store = Store(tenant, "A");
        var otherStore = Store(tenant, "B");
        var strangerStore = Store(otherTenant, "C");
        await using var db = fixture.CreateContext();
        db.Tenants.AddRange(tenant, otherTenant);
        db.PlatformConnections.AddRange(store, otherStore, strangerStore);
        var counter = 0;
        MarketplaceVariantLink Link(Tenant owner, PlatformConnection connection, string externalId, string? sku, string? barcode)
        {
            counter++;
            var (product, variant) = NewVariant(owner, $"LK-{counter}", $"8691{counter:D8}");
            db.Products.Add(product);
            db.ProductVariants.Add(variant);
            var link = new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = owner.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = externalId, ExternalSku = sku, ExternalBarcode = barcode, Version = 1 };
            db.MarketplaceVariantLinks.Add(link);
            return link;
        }
        var byId = Link(tenant, store, "abc-1", null, null);
        var byPaddedSku = Link(tenant, store, "x-2", " sku-2\t", null);
        var byBarcode = Link(tenant, store, "x-3", "other-3", "869000000003");
        var byTwoKeys = Link(tenant, store, "same-4", "SAME-4", "same-4 ");
        var turkish = Link(tenant, store, "ışık-5", null, null);
        var emptySku = Link(tenant, store, "x-6", "", null);
        var noCodes = Link(tenant, store, "x-7", null, null);
        var wrongCase = Link(tenant, store, "MiXeD-8", "MIXED-8", null);
        Link(tenant, otherStore, "abc-1", "sku-2", "869000000003");
        Link(otherTenant, strangerStore, "abc-1", "sku-2", "869000000003");
        await db.SaveChangesAsync();

        // The form LinksByCode had before: one WHERE, three keys OR-ed.
        async Task<List<Guid>> OrForm(string[] codes) => await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenant.Id && x.ConnectionId == store.Id
                && (codes.Contains(x.ExternalId.Trim().ToUpper()) || x.ExternalSku != null && codes.Contains(x.ExternalSku.Trim().ToUpper()) || x.ExternalBarcode != null && codes.Contains(x.ExternalBarcode.Trim().ToUpper())))
            .Select(x => x.Id).OrderBy(x => x).ToListAsync();
        async Task<List<Guid>> Union(string[] codes) => await MarketplaceComparisonJob.LinksByCode(db, tenant.Id, store.Id, codes).Select(x => x.Id).OrderBy(x => x).ToListAsync();

        var cases = new (string[] Codes, Guid[] Expected)[]
        {
            (["ABC-1"], [byId.Id]),
            (["SKU-2"], [byPaddedSku.Id]),
            (["869000000003"], [byBarcode.Id]),
            (["SAME-4"], [byTwoKeys.Id]),
            (["MIXED-8"], [wrongCase.Id]),
            ([""], [emptySku.Id]),
            (["ABC-1", "SKU-2", "869000000003", "SAME-4", "MIXED-8", "NOT-THERE"], [byId.Id, byPaddedSku.Id, byBarcode.Id, byTwoKeys.Id, wrongCase.Id]),
            (["NOT-THERE"], []),
            ([], []),
        };
        foreach (var (codes, expected) in cases)
        {
            var reference = await OrForm(codes);
            var actual = await Union(codes);
            Assert.Equal(reference, actual);
            // Only this tenant's store: the same codes in the other store and the other tenant are never handed back.
            Assert.True(expected.OrderBy(x => x).SequenceEqual(actual), $"codes [{string.Join("|", codes)}]: expected {expected.Length}, got {actual.Count}");
        }
        // What upper() makes of Turkish letters depends on the database's locale (the C locale of the test cluster leaves them
        // be, en_US.utf8 on live changes them): the lookup must give whatever the OR form gave, so only the two are compared.
        string[] turkishCodes = ["IŞIK-5", "ışık-5", "İSTANBUL-5"];
        Assert.Equal(await OrForm(turkishCodes), await Union(turkishCodes));
        Assert.DoesNotContain(noCodes.Id, await Union(["ABC-1", "SKU-2", "869000000003", "SAME-4", "IŞIK-5", "MIXED-8", ""]));
    }
}
