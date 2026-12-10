using System.Data.Common;
using System.Diagnostics;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace MarketplaceHub.Application.Tests;

// P6: the product list, the order list and the invoice page over a synthetic catalog ten times the live one (Dec 2026:
// 1,013 cards in 224 models, 3,728 variants and stock rows, ~19,000 offers and variant links, ~2,560 orders, ~3,400 order
// lines): wall time and database commands per request, printed for the report. Never run by default: it seeds ~0.5 M
// rows; set MARKETPLACEHUB_SCALE_TEST=1 next to MARKETPLACEHUB_TEST_CONNECTION. Traits Category=PostgreSql and
// PostgreSqlLane=Scale.
[Collection("postgres-integration")]
public sealed class PostgreSqlCatalogScaleTests(PostgreSqlTenantIsolationFixture fixture, ITestOutputHelper output) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const int Cards = 10_130;
    private const int Models = 2_240;
    private const int Orders = 25_600;
    private const int Samples = 5;

    [PostgreSqlScaleFact]
    public async Task TheProductOrderAndInvoiceLists_OverTenTimesTheLiveCatalog_AreMeasured()
    {
        var connectionString = Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!;
        var tenantId = Guid.CreateVersion7();
        var connections = await SeedAsync(tenantId);
        try
        {
            var counter = new CommandCounter();
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).AddInterceptors(counter).Options);
            var codec = new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System);
            CatalogService Catalog() => new(db, codec, new ConfigurationBuilder().Build(), TimeProvider.System, new MemoryCache(new MemoryCacheOptions()));
            output.WriteLine(await CountsAsync(db, tenantId));
            Assert.True(await Catalog().FamilyIdMatchesModelCodeRuleAsync(tenantId, CancellationToken.None));

            // A slow reference is read once (no warm-up): its minutes would only repeat.
            async Task MeasureAsync(string label, Func<Task<string>> request, int samples = Samples)
            {
                if (samples > 1) await request();
                var durations = new long[samples];
                var commands = 0;
                var shape = "";
                for (var sample = 0; sample < samples; sample++)
                {
                    db.ChangeTracker.Clear();
                    var before = counter.Count;
                    var timer = Stopwatch.StartNew();
                    shape = await request();
                    durations[sample] = timer.ElapsedMilliseconds;
                    commands = counter.Count - before;
                }
                Array.Sort(durations);
                output.WriteLine($"{label}: median {durations[samples / 2]} ms, max {durations[^1]} ms, {commands} commands; {shape}");
            }

            async Task<string> Products(string? status, string? search, string? platform, string? stock, string? sort, bool sqlPaging = true, bool secondPage = false)
            {
                var service = Catalog();
                var page = await service.ListProductsAsync(tenantId, 50, null, status, search, platform, stock, sort, sqlPaging, CancellationToken.None);
                if (secondPage && page.NextCursor is { } next)
                    page = await service.ListProductsAsync(tenantId, 50, next, status, search, platform, stock, sort, sqlPaging, CancellationToken.None);
                return $"{page.Items.Count} rows of {page.TotalCount}";
            }

            foreach (var (label, status, search, platform, stock, sort) in new (string, string?, string?, string?, string?, string?)[]
            {
                ("products newest", null, null, null, null, null),
                ("products price-asc", null, null, null, null, "price-asc"),
                ("products stock-desc", null, null, null, null, "stock-desc"),
                ("products ACTIVE search M0012", "ACTIVE", "M0012", null, null, null),
                ("products stock LOW", null, null, null, "LOW", null),
                ("products stock GAP", null, null, null, "GAP", null),
                ("products stock OUT price-desc", null, null, null, "OUT", "price-desc"),
                ("products TRENDYOL:ACTIVE", null, null, "TRENDYOL:ACTIVE", null, null),
                ("products ALL:NOT_FOUND stock-asc", null, null, "ALL:NOT_FOUND", null, "stock-asc"),
            })
                await MeasureAsync(label, () => Products(status, search, platform, stock, sort));
            await MeasureAsync("products price-asc page 2", () => Products(null, null, null, null, "price-asc", secondPage: true));
            await MeasureAsync("products newest, in-memory reference", () => Products(null, null, null, null, null, sqlPaging: false), samples: 1);
            await MeasureAsync("products price-asc, in-memory reference", () => Products(null, null, null, null, "price-asc", sqlPaging: false), samples: 1);

            // One card whose link failed: the list groups by the rule in the database (P6), the in-memory path before it.
            var stray = await db.Products.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.Id).Select(x => x.Id).FirstAsync();
            await ModelLinkTestStates.PutOnOwnModelAsync(db, tenantId, stray);
            Assert.False(await Catalog().FamilyIdMatchesModelCodeRuleAsync(tenantId, CancellationToken.None));
            await MeasureAsync("products newest, links differ from the rule", () => Products(null, null, null, null, null));
            await MeasureAsync("products price-asc, links differ from the rule", () => Products(null, null, null, null, "price-asc"));
            await MeasureAsync("products stock LOW TRENDYOL:ACTIVE, links differ from the rule", () => Products(null, null, "TRENDYOL:ACTIVE", "LOW", null));

            var sales = new MarketplaceSalesService(db, codec, new ConfigurationBuilder().Build(), null!, null!, null!, null!, TimeProvider.System);
            await MeasureAsync("orders page 1", async () =>
            {
                var page = await sales.OrdersAsync(tenantId, 50, 1, null, new OrderListQuery(), CancellationToken.None);
                return $"{page.Items.Count} rows of {page.TotalCount}";
            });
            await MeasureAsync("orders search", async () =>
            {
                var page = await sales.OrdersAsync(tenantId, 50, 1, null, new OrderListQuery(Search: "SCALE-0001"), CancellationToken.None);
                return $"{page.Items.Count} rows of {page.TotalCount}";
            });
            var dataProtection = new EphemeralDataProtectionProvider();
            var invoices = new InvoicingBillingService(db, codec, dataProtection, null!, new ConfigurationBuilder().Build(), TimeProvider.System, null!);
            foreach (var tab in new[] { "UNINVOICED", "ALL" })
                await MeasureAsync($"invoices {tab}", async () =>
                {
                    var page = await invoices.WorkspacePageAsync(tenantId, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 20, Tab: tab), CancellationToken.None);
                    return $"{page.Items.Count} rows of {page.TotalCount}";
                });
            Assert.True(connections.Length == 6);
        }
        finally
        {
            await DeleteAsync(tenantId);
        }
    }

    private async Task<string> CountsAsync(AppDbContext db, Guid tenantId) =>
        $"seed: {await db.Products.CountAsync(x => x.TenantId == tenantId)} cards, {await db.ProductModels.CountAsync(x => x.TenantId == tenantId)} models, "
        + $"{await db.ProductVariants.CountAsync(x => x.TenantId == tenantId)} variants, {await db.InventoryItems.CountAsync(x => x.TenantId == tenantId)} stock rows, "
        + $"{await db.ChannelOffers.CountAsync(x => x.TenantId == tenantId)} offers, {await db.MarketplaceVariantLinks.CountAsync(x => x.TenantId == tenantId)} variant links, "
        + $"{await db.Orders.CountAsync(x => x.TenantId == tenantId)} orders, {await db.OrderLines.CountAsync(x => x.TenantId == tenantId)} order lines, "
        + $"{await db.ShipmentPackages.CountAsync(x => x.TenantId == tenantId)} packages";

    private async Task<Guid[]> SeedAsync(Guid tenantId)
    {
        var now = DateTimeOffset.UtcNow;
        var brands = new[] { Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7() };
        var codes = new[] { "TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY" };
        var connections = codes.Select(code => new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenantId, PublicId = Guid.CreateVersion7(), PlatformCode = code, Environment = "STAGE", DisplayName = code, ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V2", Version = 1 }).ToArray();
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Code = $"scale-{Guid.NewGuid():N}", DisplayName = "scale", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 });
            for (var index = 0; index < brands.Length; index++)
                db.Brands.Add(new Brand { Id = brands[index], TenantId = tenantId, Name = $"Marka {index}", NormalizedName = $"MARKA-{index}", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
            db.PlatformConnections.AddRange(connections);
            await db.SaveChangesAsync();

            // The catalog by SQL (EF's save hooks would relink every card): models of ~4.5 colour cards, 3-4 sizes a card,
            // one MAIN stock row a variant (-1..7), an offer and a link on 5 of the 6 marketplaces (a quarter passive, 1 in 20
            // links NOT_FOUND). Archived and draft cards among them.
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
            var parameters = new object[] { new NpgsqlParameter("t", tenantId), new NpgsqlParameter("brands", brands), new NpgsqlParameter("connections", connections.Select(x => x.Id).ToArray()), new NpgsqlParameter("now", now), new NpgsqlParameter("cards", Cards), new NpgsqlParameter("models", Models) };
            foreach (var sql in new[]
            {
                """
                INSERT INTO catalog.product_models ("Id", "TenantId", "BrandId", "ModelCode", "ModelCodeKey", "Title", "Description", "CreatedAt", "UpdatedAt", "Version")
                SELECT gen_random_uuid(), @t, (@brands)[1 + m % 3], 'M' || lpad(m::text, 5, '0'), 'M' || lpad(m::text, 5, '0'), 'Model ' || m, 'Açıklama', @now, @now, 1
                FROM generate_series(0, @models - 1) m
                """,
                """
                INSERT INTO catalog.products ("Id", "TenantId", "Title", "Description", "BrandId", "Status", "SourcePolicyVersion", "CreatedAt", "UpdatedAt", "Version", "FamilyId", "DefaultSalePrice", "VatRate", "VatInclusion")
                SELECT gen_random_uuid(), @t, 'Kadın Ürün ' || i, 'Açıklama', pm."BrandId",
                    CASE WHEN i % 50 = 7 THEN 'Archived' WHEN i % 97 = 3 THEN 'Draft' ELSE 'Active' END, 1, @now - make_interval(mins => i), @now, 1, pm."Id", 500 + i % 300, 10, 'INCLUDED'
                FROM generate_series(0, @cards - 1) i
                JOIN catalog.product_models pm ON pm."TenantId" = @t AND pm."ModelCode" = 'M' || lpad((i % @models)::text, 5, '0')
                """,
                """
                INSERT INTO catalog.product_variants ("Id", "TenantId", "ProductId", "Sku", "SkuNormalized", "Barcode", "BarcodeNormalized", "ModelCode", "OptionSignature", "Status", "SortOrder", "DefaultListPrice", "DefaultSalePrice", "CreatedAt", "UpdatedAt", "Version")
                SELECT gen_random_uuid(), @t, c."Id", 'SKU-' || c.n || '-' || s, 'SKU-' || c.n || '-' || s, '868' || lpad((c.n * 10 + s)::text, 10, '0'), '868' || lpad((c.n * 10 + s)::text, 10, '0'),
                    c."ModelCode", 'Renk: R' || (c.n % 7) || ' | Beden: ' || (ARRAY['S', 'M', 'L', 'XL'])[s + 1], c."Status", s, 900, 600 + s * 10, c."CreatedAt", @now, 1
                FROM (SELECT p."Id", p."Status", p."CreatedAt", pm."ModelCode", split_part(p."Title", ' ', 3)::int AS n
                      FROM catalog.products p JOIN catalog.product_models pm ON pm."Id" = p."FamilyId" WHERE p."TenantId" = @t) c
                CROSS JOIN LATERAL generate_series(0, CASE WHEN c.n % 5 < 3 THEN 3 ELSE 2 END) s
                """,
                """
                INSERT INTO inventory.inventory_items ("Id", "TenantId", "VariantId", "LocationCode", "OnHand", "Reserved", "Available", "ProjectionVersion", "Version")
                SELECT gen_random_uuid(), @t, v."Id", 'MAIN', q, 0, greatest(0, q), 1, 1
                FROM catalog.product_variants v CROSS JOIN LATERAL (SELECT ((abs(hashtext(v."Sku")) % 9) - 1)::numeric AS q) x
                WHERE v."TenantId" = @t
                """,
                """
                INSERT INTO inventory.channel_offers ("Id", "TenantId", "ConnectionId", "VariantId", "ListPrice", "SalePrice", "Currency", "VatRate", "VatInclusion", "RoundingMode", "SafetyStock", "Status", "PriceVersion", "Version")
                SELECT gen_random_uuid(), @t, c.id, v."Id", 900, 300 + abs(hashtext(v."Sku" || c.n)) % 500, 'TRY', 10, 'INCLUDED', 'HALF_EVEN', 0,
                    CASE WHEN abs(hashtext(v."Sku" || 's' || c.n)) % 4 = 0 THEN 'PASSIVE' ELSE 'ACTIVE' END, 1, 1
                FROM catalog.product_variants v CROSS JOIN unnest(@connections) WITH ORDINALITY AS c(id, n)
                WHERE v."TenantId" = @t AND abs(hashtext(v."Sku")) % 6 <> c.n - 1
                """,
                """
                INSERT INTO catalog.marketplace_variant_links ("Id", "TenantId", "ConnectionId", "VariantId", "ExternalId", "HealthStatus", "Version")
                SELECT gen_random_uuid(), @t, c.id, v."Id", 'EXT-' || v."Sku", CASE WHEN abs(hashtext(v."Sku" || 'h' || c.n)) % 20 = 0 THEN 'NOT_FOUND' END, 1
                FROM catalog.product_variants v CROSS JOIN unnest(@connections) WITH ORDINALITY AS c(id, n)
                WHERE v."TenantId" = @t AND abs(hashtext(v."Sku")) % 6 <> c.n - 1
                """,
            })
                await db.Database.ExecuteSqlRawAsync(sql, parameters.Select(parameter => ((NpgsqlParameter)parameter).Clone()));
        }

        // Orders by EF, in batches: one package each, one or two lines (every third order two).
        var skus = await LoadSkusAsync(tenantId);
        for (var first = 0; first < Orders; first += 1_000)
        {
            await using var db = fixture.CreateContext();
            for (var index = first; index < Math.Min(Orders, first + 1_000); index++)
            {
                var connection = connections[index % connections.Length];
                var orderedAt = now.AddMinutes(-index * 7);
                var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, ExternalOrderId = $"SCALE-{index:D6}", OrderNumber = $"SCALE-{index:D6}", Currency = "TRY", GrossAmount = 750m, NetAmount = 750m, OrderedAt = orderedAt, LastRemoteModifiedAt = orderedAt, CustomerSnapshotJson = "{\"customerFirstName\":\"Test\"}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = index % 4 == 0 ? "SHIPPED" : "DELIVERED", CreatedAt = orderedAt, UpdatedAt = orderedAt, Version = 1 }.Derived();
                db.Orders.Add(order);
                db.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, OrderId = order.Id, ExternalPackageId = $"SCALE-P-{index:D6}", GrossAmount = 750m, NetAmount = 750m, Status = index % 4 == 0 ? ShipmentPackageStatus.Shipped : ShipmentPackageStatus.Delivered, RawStatus = index % 4 == 0 ? "Shipped" : "Delivered", StatusOccurredAt = orderedAt.AddDays(1), MarketplaceInvoiceStatus = index % 3 == 0 ? MarketplaceInvoiceStatus.Invoiced : MarketplaceInvoiceStatus.NotInvoiced, CreatedAt = orderedAt, UpdatedAt = orderedAt, Version = 1 });
                for (var line = 0; line < (index % 3 == 0 ? 2 : 1); line++)
                {
                    var (variantId, sku) = skus[(index * 2 + line) % skus.Count];
                    db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenantId, OrderId = order.Id, VariantId = variantId, ExternalLineId = $"L-{index}-{line}", Sku = sku, TitleSnapshot = "Kadın Ürün", OrderedQuantity = 1, ShippedQuantity = 1, DeliveredQuantity = index % 4 == 0 ? 0 : 1, UnitPrice = 750m, VatRate = 10m, RawStatus = "Delivered", Version = 1 });
                }
            }
            await db.SaveChangesAsync();
        }
        await using (var db = fixture.CreateContext())
            foreach (var table in new[] { "catalog.products", "catalog.product_models", "catalog.product_variants", "inventory.inventory_items", "inventory.channel_offers", "catalog.marketplace_variant_links", "sales.orders", "sales.order_lines", "sales.shipment_packages" })
            {
                var analyze = $"ANALYZE {table}";
                await db.Database.ExecuteSqlRawAsync(analyze);
            }
        return [.. connections.Select(x => x.Id)];
    }

    private async Task<List<(Guid, string)>> LoadSkusAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return [.. (await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.Sku).Select(x => new { x.Id, x.Sku }).ToListAsync()).Select(x => (x.Id, x.Sku))];
    }

    private async Task DeleteAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        foreach (var table in new[] { "sales.order_lines", "sales.shipment_packages", "sales.orders", "catalog.marketplace_variant_links", "inventory.channel_offers", "inventory.inventory_items", "catalog.product_variants", "catalog.products", "catalog.product_models", "catalog.brands", "integration.platform_connections" })
        {
            var delete = $"DELETE FROM {table} WHERE \"TenantId\" = @t";
            await db.Database.ExecuteSqlRawAsync(delete, new NpgsqlParameter("t", tenantId));
        }
        // The tenant row stays (rows the services wrote on the way, such as notices, still point at it); it holds no data.
    }

    // Every command the context sends (reads, scalars, writes).
    private sealed class CommandCounter : DbCommandInterceptor
    {
        private int count;
        public int Count => count;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref count);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref count);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}

// A PostgreSQL measurement that CI never runs: skipped unless MARKETPLACEHUB_SCALE_TEST=1 and MARKETPLACEHUB_TEST_CONNECTION
// are set. Traits Category=PostgreSql and PostgreSqlLane=Scale (so a filter can pick or leave it).
[Xunit.Sdk.TraitDiscoverer(PostgreSqlTraitDiscoverer.TypeName, PostgreSqlTraitDiscoverer.AssemblyName)]
public sealed class PostgreSqlScaleFactAttribute : FactAttribute, Xunit.Sdk.ITraitAttribute
{
    public string? Lane { get; set; } = "Scale";

    public PostgreSqlScaleFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")))
            Skip = "PostgreSQL scale test requires MARKETPLACEHUB_TEST_CONNECTION pointing to a dedicated test database.";
        else if (Environment.GetEnvironmentVariable("MARKETPLACEHUB_SCALE_TEST") != "1")
            Skip = "PostgreSQL scale test runs only with MARKETPLACEHUB_SCALE_TEST=1 (it seeds ten times the live catalog).";
    }
}
