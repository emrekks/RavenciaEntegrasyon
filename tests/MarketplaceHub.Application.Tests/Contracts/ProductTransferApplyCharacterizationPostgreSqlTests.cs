using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The safety net for splitting ProductTransferService.ApplyAsync (9 Dec 2026): the products file's apply is run step by step
// on a small invented catalogue (two colours of one model, a model of another brand, a draft, a single-variant card and the
// same model code under another brand; two stores, one with writes open), with the changes a preview proposes built from the
// rows as they stand before each step. Every step pins what the apply answered (the result counts or the refusal's code,
// status and text), how often the context saved, the transaction's begin, commit and rollback, and a fingerprint of every row
// of the tenant after the step; the end pins every row (JobGolden.TablesAsync). A step may stand a row in the way (a tweak),
// or make the save meet a deadlock, a taken barcode or a row that moved on (a fault), to reach the branches a plain run does
// not. The goldens were written by the code before the split and must not change.
[Collection("postgres-integration")]
public sealed partial class ProductTransferApplyCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = JobGolden.Start;
    private static readonly Guid UserId = Guid.Parse("00000000-0000-7000-8000-0000000000aa");

    public static TheoryData<string> Scenarios => new(ScenarioNames);

    private static readonly string[] ScenarioNames =
    [
        "variant-fields", "stock", "store-prices", "panel-price", "product-fields", "draft-and-required", "model-rules",
        "refusals", "stale-and-missing", "save-failures", "mixed-file", "first-price"
    ];

    [PostgreSqlTheory]
    [MemberData(nameof(Scenarios))]
    public async Task AScenarioWritesTheSameRows(string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var clock = new FrozenClock(Now);
        var seed = await SeedAsync(clock);
        var steps = Scenario(scenario);
        var previous = new List<ApplyProductTransferCommand>();
        var runs = new List<object>();
        foreach (var (step, index) in steps.Select((step, index) => (step, index)))
        {
            if (step.Tweak is not null)
            {
                await using var tweakDb = Context(clock, []);
                await step.Tweak(tweakDb, seed);
                continue;
            }
            var ctx = await LoadAsync(seed, clock, previous);
            var command = step.Build!(ctx);
            previous.Add(command);
            var saves = new SaveCounter();
            var transactions = new TransactionCounter();
            List<IInterceptor> interceptors = [saves, transactions];
            switch (step.Fault)
            {
                case "deadlock": interceptors.Add(new FaultOnCommand("UPDATE catalog.products", () => new PostgresException("deadlock detected", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected))); break;
                case "unique": interceptors.Add(new FaultOnCommand("UPDATE catalog.product_variants", () => new PostgresException("duplicate key", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation))); break;
                case "race-product": saves.BeforeSave = () => ExecuteAsync($"""UPDATE catalog.products SET "Version" = "Version" + 10 WHERE "Id" = '{seed.Cards["A"]}'"""); break;
                case "race-variant": saves.BeforeSave = () => ExecuteAsync($"""UPDATE catalog.product_variants SET "Version" = "Version" + 10 WHERE "Id" = '{seed.Variants["A-M"]}'"""); break;
            }
            await using var db = Context(clock, interceptors);
            var service = new ProductTransferService(db, clock);
            string? answered = null;
            ProductTransferApplyResult? value = null;
            try
            {
                var result = await service.ApplyAsync(seed.TenantId, UserId, command, "golden-correlation", CancellationToken.None);
                if (result.Succeeded) value = result.Value;
                else answered = $"{result.Error!.Status} {result.Error.Code}: {result.Error.Message}";
            }
            catch (Exception exception)
            {
                answered = $"threw {exception.GetType().Name}: {exception.Message}";
            }
            await using var check = Context(clock, []);
            runs.Add(new
            {
                Step = index + 1,
                Value = value,
                Refusal = answered,
                Saves = saves.Count,
                Transactions = $"begun {transactions.Begun}, committed {transactions.Committed}, rolled back {transactions.RolledBack}",
                State = Fingerprint(await JobGolden.TablesAsync(check, seed.TenantId, await NamesAsync(check, seed)), seed.Known)
            });
        }
        await using var last = Context(clock, []);
        var known = await NamesAsync(last, seed);
        JobGolden.Matches($"ProductTransfers/{scenario}.golden.json", new { Runs = runs, Tables = await JobGolden.TablesAsync(last, seed.TenantId, known) }, known);
    }

    // The tenant's rows reduced to a hash with the known ids named and the others masked, so a step that changes (or does
    // not change) a row shows in the golden without its rows being listed after every step.
    private static string Fingerprint(object tables, IReadOnlyDictionary<Guid, string> known)
    {
        var text = JobGolden.Json(tables);
        var masked = GuidPattern().Replace(text, match => known.TryGetValue(Guid.Parse(match.Value), out var name) ? name : "#");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(masked)))[..16];
    }

    [GeneratedRegex("(?:(?<![0-9a-fA-F])|(?<=u0022))[0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{12}(?![0-9a-fA-F])")]
    private static partial Regex GuidPattern();

    private static string ConnectionString => Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!;

    private static AppDbContext Context(TimeProvider clock, IEnumerable<IInterceptor> interceptors) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ConnectionString).AddInterceptors(interceptors).Options, clock);

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class SaveCounter : SaveChangesInterceptor
    {
        public int Count { get; private set; }
        public Func<Task>? BeforeSave { get; set; }

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            Count++;
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count++;
            if (BeforeSave is { } before)
            {
                BeforeSave = null;
                await before();
            }
            return result;
        }
    }

    private sealed class TransactionCounter : DbTransactionInterceptor
    {
        public int Begun { get; private set; }
        public int Committed { get; private set; }
        public int RolledBack { get; private set; }

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            Begun++;
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<DbTransaction> TransactionStarting(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result)
        {
            Begun++;
            return result;
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Committed++;
            return Task.CompletedTask;
        }

        public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => Committed++;

        public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            RolledBack++;
            return Task.CompletedTask;
        }

        public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => RolledBack++;
    }

    private sealed class FaultOnCommand(string fragment, Func<Exception> fault) : DbCommandInterceptor
    {
        private void Check(DbCommand command)
        {
            if (command.CommandText.Contains(fragment, StringComparison.Ordinal)) throw fault();
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }
    }

    // ---- the invented catalogue -------------------------------------------------------------------------------------

    private sealed class Seed
    {
        public Guid TenantId { get; init; }
        public Dictionary<Guid, string> Known { get; } = [];
        public Dictionary<string, Guid> Cards { get; } = [];
        public Dictionary<string, Guid> Variants { get; } = [];
        public Dictionary<string, Guid> Offers { get; } = [];
    }

    // A (Siyah) and B (Mavi): two colours of brand Ravencia's model MZ300, two sizes each; C: Lavian's model TL200; D: a draft
    // (DR1, no panel price); E: one variant with a product price (SG1); F: the code MZ300 under Lavian. Every variant holds
    // 10 in the main location (B-M with 3 reserved). Trendyol's writes are open, n11's are not.
    private async Task<Seed> SeedAsync(TimeProvider clock)
    {
        var prefix = Guid.NewGuid().ToString("N")[..8];
        var counter = 0;
        var seed = new Seed { TenantId = Guid.Parse($"{prefix}-0000-7000-8000-{++counter:D12}") };
        seed.Known[seed.TenantId] = "tenant";
        seed.Known[UserId] = "user";
        Guid Named(string name)
        {
            var id = Guid.Parse($"{prefix}-0000-7000-8000-{++counter:D12}");
            seed.Known[id] = name;
            return id;
        }
        var tenant = new Tenant { Id = seed.TenantId, Code = $"transfer-golden-{Guid.NewGuid():N}"[..30], DisplayName = "transfer-golden", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
        var categoryId = Named("category");
        var brands = new Dictionary<string, Guid> { ["Ravencia"] = Named("brand:Ravencia"), ["Lavian"] = Named("brand:Lavian"), ["Kapali"] = Named("brand:Kapali") };
        await using var db = fixture.CreateContext(clock);
        db.Tenants.Add(tenant);
        db.Categories.Add(new Category { Id = categoryId, TenantId = tenant.Id, Name = "Etek", NormalizedName = "ETEK", Path = "Etek", IsLeaf = true, IsActive = true, CreatedAt = Now, UpdatedAt = Now, Version = 1 });
        foreach (var (name, id) in brands)
            db.Brands.Add(new Brand { Id = id, TenantId = tenant.Id, Name = name, NormalizedName = name.ToUpperInvariant(), IsActive = name != "Kapali", CreatedAt = Now, UpdatedAt = Now, Version = 1 });
        var connections = new Dictionary<string, PlatformConnection>();
        foreach (var (code, open) in new[] { ("TRENDYOL", true), ("N11", false) })
        {
            var connection = new PlatformConnection { Id = Named($"connection:{code}"), TenantId = tenant.Id, PublicId = Named($"connection-public:{code}"), PlatformCode = code, Environment = "PRODUCTION", DisplayName = $"{code} mağaza", ExternalStoreId = $"store-{code}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}", Version = 1 };
            connections[code] = connection;
            db.PlatformConnections.Add(connection);
            db.ConnectionSyncPolicies.AddRange(
                new ConnectionSyncPolicy { Id = Named($"policy:{code}:price"), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = MarketplaceExternalWritePolicies.Price, IntervalSeconds = 0, Enabled = open, Version = 1 },
                new ConnectionSyncPolicy { Id = Named($"policy:{code}:stock"), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = MarketplaceExternalWritePolicies.Stock, IntervalSeconds = 0, Enabled = open, Version = 1 });
        }
        // card, title, brand, model code, status, colour, product price (list, sale), variants (name, desi, cost, variant price (list, sale))
        var cards = new (string Card, string Title, string Brand, string Code, ProductStatus Status, string Colour, (decimal List, decimal Sale)? Price, (string Name, string Size, decimal? Desi, decimal? Cost, (decimal List, decimal Sale)? Own)[] Variants)[]
        {
            ("A", "Kadın Siyah Etek", "Ravencia", "MZ300", ProductStatus.Active, "Siyah", (900m, 630m), [("A-M", "M", 1m, 100m, (900m, 630m)), ("A-L", "L", 1m, 100m, (900m, 630m))]),
            ("B", "Kadın Mavi Etek", "Ravencia", "MZ300", ProductStatus.Active, "Mavi", (900m, 630m), [("B-M", "M", 1m, 100m, (900m, 630m)), ("B-L", "L", 1m, null, (900m, 630m))]),
            ("C", "Kadın Gri Tulum", "Lavian", "TL200", ProductStatus.Active, "Gri", (1200m, 800m), [("C-M", "M", 2m, 200m, (1200m, 800m)), ("C-L", "L", 2m, 200m, (1200m, 800m))]),
            ("D", "Taslak Elbise", "Ravencia", "DR1", ProductStatus.Draft, "Kırmızı", null, [("D-1", "S", 1.5m, 90m, null)]),
            ("E", "Tek Varyant Gömlek", "Ravencia", "SG1", ProductStatus.Active, "Beyaz", (500m, 350m), [("E-1", "S", 1m, 150m, (500m, 350m))]),
            ("F", "Kadın Siyah Etek", "Lavian", "MZ300", ProductStatus.Active, "Siyah", (900m, 630m), [("F-1", "M", 1m, 100m, (900m, 630m))])
        };
        var barcode = 0;
        foreach (var (card, title, brand, code, status, colour, price, variants) in cards)
        {
            var product = new Product { Id = Named($"card:{card}"), TenantId = tenant.Id, Title = title, Description = $"{title} açıklaması", CategoryId = categoryId, BrandId = brands[brand], VatRate = 10m, VatInclusion = "INCLUDED", DeliveryDays = 2, DefaultListPrice = price?.List, DefaultSalePrice = price?.Sale, Status = status, CreatedAt = Now.AddMinutes(counter), UpdatedAt = Now, Version = 1 };
            seed.Cards[card] = product.Id;
            db.Products.Add(product);
            foreach (var (name, size, desi, cost, own) in variants)
            {
                var variant = new ProductVariant { Id = Named($"variant:{name}"), TenantId = tenant.Id, ProductId = product.Id, SortOrder = size == "L" ? 1 : 0, Sku = $"SKU-{name}", SkuNormalized = CatalogKeyNormalizer.Key($"SKU-{name}"), Barcode = $"86900000{++barcode:D4}", BarcodeNormalized = $"86900000{barcode:D4}", ModelCode = code, OptionSignature = $"Renk: {colour} | Beden: {size}", Desi = desi, CostPrice = cost, DefaultListPrice = own?.List, DefaultSalePrice = own?.Sale, Status = ProductStatus.Active, CreatedAt = Now, UpdatedAt = Now, Version = 1 };
                seed.Variants[name] = variant.Id;
                db.ProductVariants.Add(variant);
                var reserved = name == "B-M" ? 3m : 0m;
                var item = new InventoryItem { Id = Named($"inventory:{name}"), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 10m, Reserved = reserved, Available = 10m - reserved, ProjectionVersion = 1, Version = 1 };
                db.InventoryItems.Add(item);
                if (reserved > 0)
                    db.StockReservations.Add(new StockReservation { Id = Named($"reservation:{name}"), TenantId = tenant.Id, InventoryItemId = item.Id, SourceType = "ORDER_LINE", SourceId = "golden-line", Quantity = reserved, Status = ReservationStatus.Active, Version = 1 });
            }
        }
        // offer, store, price (list, sale), "Özel Fiyat" choice
        foreach (var (name, store, list, sale, follows) in new (string Variant, string Store, decimal List, decimal Sale, bool? Follows)[]
        {
            ("A-M", "TRENDYOL", 900m, 630m, true), ("A-M", "N11", 880m, 600m, false), ("A-L", "TRENDYOL", 900m, 630m, true),
            ("B-M", "TRENDYOL", 900m, 630m, null), ("E-1", "TRENDYOL", 500m, 350m, null), ("D-1", "N11", 400m, 300m, null), ("D-1", "TRENDYOL", 0m, 0m, null)
        })
        {
            var offer = new ChannelOffer { Id = Named($"offer:{name}@{store}"), TenantId = tenant.Id, ConnectionId = connections[store].Id, VariantId = seed.Variants[name], ListPrice = list, SalePrice = sale, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", FollowsPanelPrice = follows, PriceVersion = 1, Version = 1 };
            seed.Offers[$"{name}@{store}"] = offer.Id;
            db.ChannelOffers.Add(offer);
        }
        foreach (var card in new[] { "A", "B", "C" })
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Named($"link:{card}@TRENDYOL"), TenantId = tenant.Id, ConnectionId = connections["TRENDYOL"].Id, ProductId = seed.Cards[card], ExternalId = $"TY-{card}", SyncStatus = "SYNCED", Version = 1 });
        await db.SaveChangesAsync();
        await ProductModelLinks.ReconcileTenantAsync(db, tenant.Id, Now, CancellationToken.None);
        return seed;
    }

    // The ids the golden names: the seed's and the models the seed made.
    private static async Task<Dictionary<Guid, string>> NamesAsync(AppDbContext db, Seed seed)
    {
        var known = new Dictionary<Guid, string>(seed.Known);
        var brandNames = seed.Known.Where(pair => pair.Value.StartsWith("brand:", StringComparison.Ordinal)).ToDictionary(pair => pair.Key, pair => pair.Value["brand:".Length..]);
        foreach (var model in await db.ProductModels.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToListAsync())
            known.TryAdd(model.Id, $"model:{model.ModelCode}:{(model.BrandId is Guid brand ? brandNames.GetValueOrDefault(brand, "?") : "-")}");
        return known;
    }

    // ---- what a step reads before it builds its change list ---------------------------------------------------------

    private sealed class Ctx(Seed seed, Dictionary<Guid, long> versions, Dictionary<Guid, decimal> onHand, IReadOnlyList<ApplyProductTransferCommand> previous)
    {
        public IReadOnlyList<ApplyProductTransferCommand> Previous { get; } = previous;
        public (Guid Id, long Version) V(string name) => (seed.Variants[name], versions[seed.Variants[name]]);
        public (Guid Id, long Version) P(string name) => (seed.Cards[name], versions[seed.Cards[name]]);
        public (Guid Id, long Version) O(string name) => (seed.Offers[name], versions[seed.Offers[name]]);
        public decimal OnHand(string name) => onHand.GetValueOrDefault(seed.Variants[name]);
    }

    private static async Task<Ctx> LoadAsync(Seed seed, TimeProvider clock, IReadOnlyList<ApplyProductTransferCommand> previous)
    {
        await using var db = Context(clock, []);
        var versions = new Dictionary<Guid, long>();
        foreach (var row in await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == seed.TenantId).Select(x => new { x.Id, x.Version }).ToListAsync()) versions[row.Id] = row.Version;
        foreach (var row in await db.Products.AsNoTracking().Where(x => x.TenantId == seed.TenantId).Select(x => new { x.Id, x.Version }).ToListAsync()) versions[row.Id] = row.Version;
        foreach (var row in await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == seed.TenantId).Select(x => new { x.Id, x.Version }).ToListAsync()) versions[row.Id] = row.Version;
        var onHand = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == seed.TenantId && x.LocationCode == "MAIN").ToDictionaryAsync(x => x.VariantId, x => x.OnHand);
        return new Ctx(seed, versions, onHand, previous);
    }

    // ---- the steps --------------------------------------------------------------------------------------------------

    private sealed record Step(Func<Ctx, ApplyProductTransferCommand>? Build = null, Func<AppDbContext, Seed, Task>? Tweak = null, string? Fault = null);

    private static Step Apply(Func<Ctx, ApplyProductTransferCommand> build, string? fault = null) => new(Build: build, Fault: fault);
    private static Step Tweak(Func<AppDbContext, Seed, Task> tweak) => new(Tweak: tweak);

    private static ApplyProductTransferCommand Command(IReadOnlyList<ProductTransferChange>? changes, IReadOnlyList<ProductTransferProductChange>? products = null, bool confirm = false) => new(changes, products, confirm);

    private static ProductTransferChange Change(Ctx c, string variant, bool setCost = false, decimal? cost = null, bool setDesi = false, decimal? desi = null, ProductTransferStockChange? stock = null,
        IReadOnlyList<ProductTransferPriceChange>? prices = null, string? barcode = null, bool setCode = false, string? code = null, ProductTransferPanelPriceChange? panel = null) =>
        new(c.V(variant).Id, c.V(variant).Version, setCost, cost, setDesi, desi, stock, prices, barcode, setCode, code, panel);

    private static ProductTransferStockChange Stock(Ctx c, string variant, decimal onHand) => new(c.OnHand(variant), onHand);
    private static ProductTransferPriceChange Price(Ctx c, string offer, decimal sale, decimal list) => new(c.O(offer).Id, c.O(offer).Version, sale, list);
    private static ProductTransferPanelPriceChange Panel(decimal sale, decimal list) => new(sale, list);
    private static ProductTransferProductChange Card(Ctx c, string card, string? title = null, decimal? vat = null, string? brand = null, string? description = null) => new(c.P(card).Id, c.P(card).Version, title, vat, brand, description);

    private static IReadOnlyList<Step> Scenario(string name)
    {
        switch (name)
        {
            // Cost, desi, barcode and clearing a cost; the same file again (every value already held); a model's desi reaching
            // its other sizes and colours; a variant of the file that is not asked a desi keeps its own.
            case "variant-fields":
                return
                [
                    Apply(c => Command([Change(c, "A-M", setCost: true, cost: 120m, setDesi: true, desi: 2.5m, barcode: "8690000999001"), Change(c, "A-L", setCost: true, cost: null), Change(c, "C-M", setCost: true, cost: 210.5m)])),
                    Apply(c => c.Previous[0]),
                    Apply(c => Command([Change(c, "B-L", setCost: true, cost: 99m), Change(c, "C-L", setDesi: true, desi: 3m)])),
                    Apply(c => Command([Change(c, "A-M", barcode: "8690000999001"), Change(c, "E-1", setCost: true, cost: 150m)]))
                ];
            // Stock set the way the editor sets it, with a reservation in the way; a count already held; a stale count.
            case "stock":
                return
                [
                    Apply(c => Command([Change(c, "A-M", stock: Stock(c, "A-M", 7m)), Change(c, "B-M", stock: Stock(c, "B-M", 12m)), Change(c, "A-L", stock: Stock(c, "A-L", 10m)), Change(c, "C-M", stock: Stock(c, "C-M", 0m))])),
                    Apply(c => Command([Change(c, "A-M", stock: new ProductTransferStockChange(99m, 5m))])),
                    Apply(c => c.Previous[0]),
                    Apply(c => Command([Change(c, "A-M", setCost: true, cost: 111m, stock: Stock(c, "A-M", 8m))]))
                ];
            // Store prices (a price held already is no change), the same file again, the price guard (refused, then confirmed),
            // an offer that moved on.
            case "store-prices":
                return
                [
                    Apply(c => Command([Change(c, "A-M", prices: [Price(c, "A-M@TRENDYOL", 640m, 910m), Price(c, "A-M@N11", 590m, 870m)]), Change(c, "A-L", prices: [Price(c, "A-L@TRENDYOL", 630m, 900m)])])),
                    Apply(c => c.Previous[0]),
                    Apply(c => Command([Change(c, "B-M", prices: [Price(c, "B-M@TRENDYOL", 1000m, 1100m)])])),
                    Apply(c => Command([Change(c, "B-M", prices: [Price(c, "B-M@TRENDYOL", 1000m, 1100m)])], confirm: true)),
                    Apply(c => Command([Change(c, "E-1", prices: [new ProductTransferPriceChange(c.O("E-1@TRENDYOL").Id, 0, 360m, 510m)])]))
                ];
            // A panel price: the offers that follow it are repriced (a store price in the file wins), Özel Fiyat keeps its own,
            // a single-variant card's own prices follow, a first price reprices (owner rules of 18 Nov 2026).
            case "panel-price":
                return
                [
                    Apply(c => Command([Change(c, "A-M", panel: Panel(500m, 700m)), Change(c, "A-L", panel: Panel(630m, 900m)), Change(c, "E-1", panel: Panel(320m, 450m)), Change(c, "D-1", panel: Panel(250m, 300m)),
                        Change(c, "B-M", panel: Panel(600m, 800m), prices: [Price(c, "B-M@TRENDYOL", 610m, 810m)])])),
                    Apply(c => c.Previous[0]),
                    Apply(c => Command([Change(c, "C-M", panel: Panel(700m, 1000m)), Change(c, "A-M", panel: Panel(500m, 700m))]))
                ];
            // Name, VAT, description and brand of a card reaching the other colours of its model (each with its own colour word,
            // "Modelden uygulandı"), a brand found by its name and one opened, the same file again.
            case "product-fields":
                return
                [
                    Apply(c => Command([], [Card(c, "A", "Kadın Siyah Midi Etek", 20m, "Mavera", "<p>Yeni <b>açıklama</b></p>")])),
                    Apply(c => c.Previous[0]),
                    Apply(c => Command([], [Card(c, "C", brand: "ravencia", vat: 8m)])),
                    Apply(c => Command([], [Card(c, "E", "Tek Varyant Gömlek Yeni"), Card(c, "B", description: "Mavi renge yeni açıklama")])),
                    Apply(c => Command([], [Card(c, "D", brand: "  RAVENCİA ")]))
                ];
            // A draft may lose its desi, model code and cost; a card on sale or closed may not.
            case "draft-and-required":
                return
                [
                    Apply(c => Command([Change(c, "E-1", setDesi: true, desi: null)])),
                    Apply(c => Command([Change(c, "E-1", setCode: true, code: null)])),
                    Apply(c => Command([Change(c, "D-1", setDesi: true, desi: null, setCode: true, code: null, setCost: true, cost: null), Change(c, "A-M", setDesi: true, desi: null)])),
                    Apply(c => Command([Change(c, "D-1", setDesi: true, desi: null, setCode: true, code: null, setCost: true, cost: null)])),
                    Apply(c => Command([Change(c, "D-1", setCode: true, code: "DR2")]))
                ];
            // The model rules: a brand a model cannot take, a code another product holds, a code on only some rows of a card, a
            // card re-coded whole, and rows of one model asking two values.
            case "model-rules":
                return
                [
                    Apply(c => Command([], [Card(c, "A", brand: "Lavian")])),
                    Apply(c => Command([Change(c, "C-M", setCode: true, code: "MZ300"), Change(c, "C-L", setCode: true, code: "MZ300")])),
                    Apply(c => Command([Change(c, "A-M", setCode: true, code: "MZ302")])),
                    Apply(c => Command([Change(c, "A-M", setCode: true, code: "MZ301"), Change(c, "A-L", setCode: true, code: "MZ301"), Change(c, "B-M", setCode: true, code: "MZ301"), Change(c, "B-L", setCode: true, code: "MZ301")])),
                    Apply(c => Command([], [Card(c, "A", "Kadın Siyah Midi Etek"), Card(c, "B", "Kadın Mavi Maxi Etek")])),
                    Apply(c => Command([], [Card(c, "A", vat: 20m), Card(c, "B", vat: 8m)])),
                    Apply(c => Command([], [Card(c, "A", description: "Bir"), Card(c, "B", description: "İki")])),
                    Apply(c => Command([Change(c, "A-M", setDesi: true, desi: 2m), Change(c, "B-M", setDesi: true, desi: 3m)])),
                    Apply(c => Command([Change(c, "A-M", setDesi: true, desi: 2m), Change(c, "B-M", setDesi: true, desi: 2m)])),
                    // A row giving Marka and Model Kodu together: the code is checked under the brand the card has after the file.
                    Apply(c => Command([Change(c, "A-M", setCode: true, code: "MZ310"), Change(c, "A-L", setCode: true, code: "MZ310")], [Card(c, "A", brand: "Lavian")])),
                    Apply(c => Command([Change(c, "B-M", setCode: true, code: "MZ311"), Change(c, "B-L", setCode: true, code: "MZ311")], [Card(c, "B", brand: "Marka Yeni")]))
                ];
            // Every check before the catalogue is read; nothing is written.
            case "refusals":
                return Refusals();
            // What changed since the preview: rows and records gone, versions moved on, a barcode taken, a brand switched off.
            case "stale-and-missing":
                return
                [
                    Apply(c => Command([new ProductTransferChange(Guid.Parse("00000000-0000-7000-8000-000000000bad"), 1, true, 5m, false, null)])),
                    Apply(c => Command([], [new ProductTransferProductChange(Guid.Parse("00000000-0000-7000-8000-000000000bad"), 1, "Yok", null)])),
                    Apply(c => Command([Change(c, "A-M", panel: Panel(500m, 700m)), Change(c, "A-L", setCost: true, cost: 1m)], [new ProductTransferProductChange(Guid.Parse("00000000-0000-7000-8000-000000000bad"), 1, "Yok", null)])),
                    Tweak(async (db, seed) => await db.InventoryItems.Where(x => x.VariantId == seed.Variants["B-L"]).ExecuteDeleteAsync()),
                    Apply(c => Command([new ProductTransferChange(c.V("B-L").Id, c.V("B-L").Version, false, null, false, null, Stock: new ProductTransferStockChange(10m, 4m))])),
                    Apply(c => Command([Change(c, "A-L", prices: [Price(c, "A-M@TRENDYOL", 700m, 800m)])])),
                    Apply(c => Command([new ProductTransferChange(c.V("A-M").Id, 0, true, 5m, false, null)])),
                    Apply(c => Command([new ProductTransferChange(c.V("A-M").Id, 0, true, 100m, false, null)])),
                    Apply(c => Command([new ProductTransferChange(c.V("A-M").Id, c.V("A-M").Version, false, null, false, null, Stock: new ProductTransferStockChange(3m, 4m))])),
                    Apply(c => Command([Change(c, "A-M", prices: [new ProductTransferPriceChange(c.O("A-M@TRENDYOL").Id, 0, 700m, 800m)])])),
                    Apply(c => Command([], [new ProductTransferProductChange(c.P("A").Id, 0, "Başka Ad", null)])),
                    Apply(c => Command([], [new ProductTransferProductChange(c.P("A").Id, 0, "Kadın Siyah Etek", 10m, "Ravencia")])),
                    Apply(c => Command([Change(c, "A-M", barcode: "86900000" + "0003")])),
                    Apply(c => Command([Change(c, "A-M", barcode: " ")])),
                    Apply(c => Command([], [Card(c, "A", brand: "Kapali")]))
                ];
            // A save that meets a deadlock, a barcode taken meanwhile, a row that moved on; then the file goes through.
            case "save-failures":
                return
                [
                    Apply(c => Command([], [Card(c, "A", "Kadın Siyah Etek Yeni", 12m)]), fault: "deadlock"),
                    Apply(c => Command([Change(c, "A-M", barcode: "8690000777001")]), fault: "unique"),
                    Apply(c => Command([], [Card(c, "A", "Kadın Siyah Etek Yeni")]), fault: "race-product"),
                    Apply(c => Command([Change(c, "A-M", setCost: true, cost: 77m)]), fault: "race-variant"),
                    Apply(c => Command([Change(c, "A-M", setCost: true, cost: 77m, barcode: "8690000777001")], [Card(c, "A", "Kadın Siyah Etek Yeni", 12m)]))
                ];
            // One file with every kind of change over several rows, some already held; then again.
            case "mixed-file":
                return
                [
                    Apply(c => Command(
                    [
                        Change(c, "A-M", setCost: true, cost: 130m, setDesi: true, desi: 2m, stock: Stock(c, "A-M", 6m), prices: [Price(c, "A-M@TRENDYOL", 650m, 920m)], barcode: "8690000555001", panel: Panel(640m, 910m)),
                        Change(c, "A-L", setCost: true, cost: 100m, stock: Stock(c, "A-L", 10m)),
                        Change(c, "B-M", stock: Stock(c, "B-M", 9m), prices: [Price(c, "B-M@TRENDYOL", 630m, 900m)]),
                        Change(c, "C-L", setCode: true, code: "TL201", setCost: true, cost: null),
                        Change(c, "C-M", setCode: true, code: "TL201"),
                        Change(c, "E-1", panel: Panel(340m, 480m), stock: Stock(c, "E-1", 2m)),
                        Change(c, "D-1", setDesi: true, desi: null, setCode: true, code: null)
                    ],
                    [
                        Card(c, "A", "Kadın Siyah Etek Plus", 18m, "Yeni Marka X", "<p>Karma açıklama</p><script>x</script>"),
                        Card(c, "E", vat: 20m)
                    ])),
                    Apply(c => c.Previous[0]),
                    Apply(c => c.Previous[0] with { Changes = [.. c.Previous[0].Changes!.Where(change => change.VariantId != c.V("D-1").Id)] })
                ];
            // The owner's rule K1: a price that had no value (or zero) before counts towards the guard's number only, never as a
            // share; a first store price and a first panel price go through unconfirmed.
            case "first-price":
                return
                [
                    Apply(c => Command([Change(c, "D-1", prices: [Price(c, "D-1@TRENDYOL", 500m, 800m)], panel: Panel(5000m, 9000m))])),
                    Apply(c => Command([Change(c, "D-1", panel: Panel(7000m, 9500m))])),
                    Apply(c => Command([Change(c, "D-1", panel: Panel(7000m, 9500m))], confirm: true)),
                    Apply(c => Command([Change(c, "D-1", prices: [Price(c, "D-1@N11", 450m, 700m)])]))
                ];
            default:
                throw new ArgumentOutOfRangeException(nameof(name), name, null);
        }
    }

    private static IReadOnlyList<Step> Refusals()
    {
        ProductTransferChange Valid(Ctx c) => Change(c, "A-M", setCost: true, cost: 130m);
        return
        [
            Apply(c => new ApplyProductTransferCommand(null)),
            Apply(c => Command([], [])),
            Apply(c => Command([.. Enumerable.Range(0, ProductTransferService.MaximumChanges + 1).Select(_ => new ProductTransferChange(Guid.NewGuid(), 1, true, 1m, false, null))])),
            Apply(c => Command([], [.. Enumerable.Range(0, ProductTransferService.MaximumChanges + 1).Select(_ => new ProductTransferProductChange(Guid.NewGuid(), 1, "Ad", null))])),
            Apply(c => Command([Valid(c), Valid(c)])),
            Apply(c => Command([], [Card(c, "A", "Ad"), Card(c, "A", vat: 5m)])),
            Apply(c => Command([new ProductTransferChange(c.V("A-M").Id, 1, false, null, false, null)])),
            Apply(c => Command([], [new ProductTransferProductChange(c.P("A").Id, 1, null, null)])),
            Apply(c => Command([Change(c, "A-M", setCost: true, cost: -1m)])),
            Apply(c => Command([Change(c, "A-M", setCost: true, cost: 10_000_001m)])),
            Apply(c => Command([Change(c, "A-M", setCost: true, cost: 1.234m)])),
            Apply(c => Command([Change(c, "A-M", setDesi: true, desi: 0m)])),
            Apply(c => Command([Change(c, "A-M", setDesi: true, desi: 100000m)])),
            Apply(c => Command([Change(c, "A-M", stock: new ProductTransferStockChange(10m, -1m))])),
            Apply(c => Command([Change(c, "A-M", stock: new ProductTransferStockChange(10m, 1.5m))])),
            Apply(c => Command([Change(c, "A-M", stock: new ProductTransferStockChange(10m, 1_000_000_001m))])),
            Apply(c => Command([Change(c, "A-M", prices: [Price(c, "A-M@TRENDYOL", 700m, 600m)])])),
            Apply(c => Command([Change(c, "A-M", prices: [Price(c, "A-M@TRENDYOL", 0m, 600m)])])),
            Apply(c => Command([Change(c, "A-M", prices: [Price(c, "A-M@TRENDYOL", 10.123m, 20m)])])),
            Apply(c => Command([Change(c, "A-M", prices: [Price(c, "A-M@TRENDYOL", 700m, 800m), Price(c, "A-M@TRENDYOL", 710m, 810m)])])),
            Apply(c => Command([Change(c, "A-M", panel: Panel(700m, 600m))])),
            Apply(c => Command([Change(c, "A-M", panel: Panel(10_000_001m, 10_000_002m))])),
            Apply(c => Command([Change(c, "A-M", barcode: " 8690000999001")])),
            Apply(c => Command([Change(c, "A-M", barcode: "")])),
            Apply(c => Command([Change(c, "A-M", barcode: "=SUM(1;2)")])),
            Apply(c => Command([Change(c, "A-M", setCode: true, code: new string('K', 161))])),
            Apply(c => Command([Change(c, "A-M", setCode: true, code: "---")])),
            Apply(c => Command([Change(c, "A-M", barcode: "ABC-1"), Change(c, "B-M", barcode: "abc_1")])),
            Apply(c => Command([], [Card(c, "A", " Ad")])),
            Apply(c => Command([], [Card(c, "A", "")])),
            Apply(c => Command([], [Card(c, "A", new string('T', 321))])),
            Apply(c => Command([], [Card(c, "A", "=HYPERLINK(1)")])),
            Apply(c => Command([], [Card(c, "A", vat: 101m)])),
            Apply(c => Command([], [Card(c, "A", vat: -1m)])),
            Apply(c => Command([], [Card(c, "A", vat: 10.123m)])),
            Apply(c => Command([], [Card(c, "A", description: "=1+1")])),
            Apply(c => Command([], [Card(c, "A", description: "")])),
            Apply(c => Command([], [Card(c, "A", description: new string('d', 60_001))])),
            Apply(c => Command([], [Card(c, "A", brand: " Marka")])),
            Apply(c => Command([], [Card(c, "A", brand: new string('M', 161))])),
            Apply(c => Command([], [Card(c, "A", brand: "---")])),
            Apply(c => Command([], [Card(c, "A", brand: "=CMD")]))
        ];
    }
}
