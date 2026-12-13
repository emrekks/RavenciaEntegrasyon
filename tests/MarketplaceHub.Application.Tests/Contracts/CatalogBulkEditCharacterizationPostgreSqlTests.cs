using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Class split plan, slice K6 (12 Dec 2026): the bulk edits (Toplu Satışa Aç / Kapat, Toplu Değer Ata) pinned before they
// move out of CatalogService. PostgreSqlTenantIsolationTests.BulkField pins every field of Toplu Değer Ata on a model's
// colour cards; ProductRequiredFieldsPostgreSqlTests and StockPricePostgreSqlTests pin the required-field skip. This class
// pins what that leaves open: every row a bulk status change and a bulk güvenlik stoğu write reach (cards, variants,
// marketplace links, offers and their send marks, change rows, audit rows), the drafts left, the refusals (they write
// nothing), another tenant's rows, and what is queued: no integration job on a connection whose external writes are open,
// and the data-change outbox events (the screens' refresh, not a marketplace send) of the cards that changed only.
[Collection("postgres-integration")]
public sealed class CatalogBulkEditCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;
    private static readonly DateTimeOffset Seeded = Start.AddDays(-1);

    private static CatalogService Catalog(AppDbContext db) =>
        CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), new FrozenClock(Start), new MemoryCache(new MemoryCacheOptions()));

    private sealed record Seed(Tenant Tenant, PlatformConnection Connection, Product A, Product B, Product Draft, Dictionary<Guid, Guid[]> VariantsOf, Dictionary<Guid, Guid[]> OffersOf, Dictionary<Guid, Guid> LinkOf);

    // Three cards of two variants each, no model code (each is a model of its own): A and B in the given status, a draft.
    // Every variant has a sent offer (price, stock and code marks) on a Trendyol connection whose external writes are open,
    // and every card a synced marketplace link.
    private async Task<Seed> SeedAsync(ProductStatus status)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"k6-{Guid.NewGuid():N}"[..30], DisplayName = "k6 bulk", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Seeded, UpdatedAt = Seeded, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = PlatformCodes.Trendyol, Environment = "PRODUCTION", DisplayName = "Trendyol k6", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V2", SettingsJson = "{\"ExternalWritesEnabled\":true}", Version = 1 };
        Product Card(string title, ProductStatus cardStatus) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = title, Description = "k6", Status = cardStatus, ArchivedAt = cardStatus == ProductStatus.Archived ? Seeded : null, CreatedAt = Seeded, UpdatedAt = Seeded, Version = 1 };
        var (a, b, draft) = (Card("K6 kart A", status), Card("K6 kart B", status), Card("K6 taslak", ProductStatus.Draft));
        var variants = new List<ProductVariant>();
        var offers = new List<ChannelOffer>();
        var links = new List<MarketplaceProductLink>();
        foreach (var card in new[] { a, b, draft })
        {
            foreach (var index in new[] { 1, 2 })
            {
                var sku = $"K6-{Guid.NewGuid():N}";
                var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = card.Id, Sku = sku, SkuNormalized = sku.ToUpperInvariant(), OptionSignature = $"k6-{index}", SortOrder = index, Status = card.Status, CreatedAt = Seeded, UpdatedAt = Seeded, Version = 1 };
                variants.Add(variant);
                offers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ListPrice = 150m, SalePrice = 120m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", SafetyStock = 0, Status = "ACTIVE", PriceVersion = 1, LastPriceHash = "SENT", LastStockProjectionVersion = 7, LastSentCode = $"sent-{index}", Version = 1 });
            }
            links.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = card.Id, ExternalId = $"remote-{Guid.NewGuid():N}", SyncStatus = "SYNCED", Version = 1 });
        }
        await using (var db = fixture.CreateContext(new FrozenClock(Seeded)))
        {
            db.Tenants.Add(tenant);
            db.PlatformConnections.Add(connection);
            db.Products.AddRange(a, b, draft);
            db.ProductVariants.AddRange(variants);
            db.ChannelOffers.AddRange(offers);
            db.MarketplaceProductLinks.AddRange(links);
            await db.SaveChangesAsync();
        }
        var variantOf = variants.ToDictionary(x => x.Id, x => x.ProductId);
        return new(tenant, connection, a, b, draft,
            variants.GroupBy(x => x.ProductId).ToDictionary(x => x.Key, x => x.Select(v => v.Id).ToArray()),
            offers.GroupBy(x => variantOf[x.VariantId]).ToDictionary(x => x.Key, x => x.Select(o => o.Id).ToArray()),
            links.ToDictionary(x => x.ProductId, x => x.Id));
    }

    private sealed record CardRow(ProductStatus Status, DateTimeOffset? ArchivedAt, DateTimeOffset UpdatedAt, long Version);
    private sealed record VariantRow(ProductStatus Status, DateTimeOffset UpdatedAt, long Version);
    private sealed record OfferRow(decimal SafetyStock, string? LastPriceHash, long? LastStockProjectionVersion, string? LastSentCode, long PriceVersion, long Version);
    private sealed record LinkRow(string? SyncStatus, string? DirtyFieldsJson, long Version);
    private sealed record ChangeRow(Guid ProductId, Guid? VariantId, string Kind, string? Field, string? PreviousStatus, string? NewStatus, string Source, string CorrelationId);
    private sealed record AuditRow(string Action, string TargetType, string? TargetId, string? Reason, string? CorrelationId);

    private sealed record State(Dictionary<Guid, CardRow> Cards, Dictionary<Guid, VariantRow> Variants, Dictionary<Guid, OfferRow> Offers, Dictionary<Guid, LinkRow> Links,
        List<ChangeRow> Changes, List<AuditRow> Audits, int Jobs, List<(Guid Id, string ResourceType, string AggregateType, Guid? AggregateId)> Events);

    private async Task<State> StateAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return new(
            await db.Products.AsNoTracking().Where(x => x.TenantId == tenantId).ToDictionaryAsync(x => x.Id, x => new CardRow(x.Status, x.ArchivedAt, x.UpdatedAt, x.Version)),
            await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId).ToDictionaryAsync(x => x.Id, x => new VariantRow(x.Status, x.UpdatedAt, x.Version)),
            await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId).ToDictionaryAsync(x => x.Id, x => new OfferRow(x.SafetyStock, x.LastPriceHash, x.LastStockProjectionVersion, x.LastSentCode, x.PriceVersion, x.Version)),
            await db.MarketplaceProductLinks.AsNoTracking().Where(x => x.TenantId == tenantId).ToDictionaryAsync(x => x.Id, x => new LinkRow(x.SyncStatus, x.DirtyFieldsJson, x.Version)),
            (await db.ProductChangeEntries.AsNoTracking().Where(x => x.TenantId == tenantId)
                .Select(x => new ChangeRow(x.ProductId, x.VariantId, x.Kind, x.Field, x.PreviousStatus, x.NewStatus, x.Source, x.CorrelationId)).ToListAsync())
                .OrderBy(x => x.ProductId).ThenBy(x => x.Field, StringComparer.Ordinal).ToList(),
            (await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new AuditRow(x.Action, x.TargetType, x.TargetId, x.Reason, x.CorrelationId)).ToListAsync())
                .OrderBy(x => x.TargetId, StringComparer.Ordinal).ToList(),
            await db.IntegrationJobs.CountAsync(x => x.TenantId == tenantId),
            (await db.IntegrationOutboxEvents.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.Id, x.ResourceType, x.AggregateType, x.AggregateId }).ToListAsync())
                .Select(x => (x.Id, x.ResourceType, x.AggregateType, x.AggregateId)).OrderBy(x => x.Id).ToList());
    }

    // The outbox events the call added, by aggregate.
    private static List<(string, string, Guid?)> NewEvents(State before, State after) =>
        [.. after.Events.Where(x => before.Events.All(y => y.Id != x.Id)).OrderBy(x => x.AggregateId).Select(x => (x.ResourceType, x.AggregateType, x.AggregateId))];

    // Toplu Satışa Kapat on two active cards and a draft: the two cards and their variants are archived (archive time, update
    // time, version), their links hold local product changes, and one STATUS change row each is written; the draft, every
    // offer and its send marks, and another tenant's rows stay. No audit row, no integration job; the outbox announces the
    // two changed cards only (the screens' refresh). The same change again finds nothing to move but still bumps the cards.
    [PostgreSqlFact]
    public async Task BulkStatus_ArchivesTheCards_LeavesTheDraftAndTheOffers_AndQueuesNoJob()
    {
        var seed = await SeedAsync(ProductStatus.Active);
        var other = await SeedAsync(ProductStatus.Active);
        var tenantId = seed.Tenant.Id;
        var before = await StateAsync(tenantId);
        var otherBefore = await StateAsync(other.Tenant.Id);
        var actor = Guid.CreateVersion7();

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var result = await Catalog(db).BulkSetStatusAsync(tenantId, new([seed.A.Id, seed.B.Id, seed.Draft.Id, seed.A.Id], "archived"), CancellationToken.None, actor, "k6-status");
            Assert.True(result.Succeeded, result.Error?.Message);
            Assert.Equal(2, result.Value!.UpdatedCount);
            Assert.Empty(result.Value.Skipped);
        }

        var after = await StateAsync(tenantId);
        foreach (var card in new[] { seed.A, seed.B })
        {
            Assert.Equal(new CardRow(ProductStatus.Archived, Start, Start, 2), after.Cards[card.Id]);
            Assert.All(seed.VariantsOf[card.Id], id => Assert.Equal(new VariantRow(ProductStatus.Archived, Start, 2), after.Variants[id]));
            Assert.Equal(new LinkRow("LOCAL_CHANGES_PENDING", "[\"product\"]", 2), after.Links[seed.LinkOf[card.Id]]);
        }
        Assert.Equal(before.Cards[seed.Draft.Id], after.Cards[seed.Draft.Id]);
        Assert.All(seed.VariantsOf[seed.Draft.Id], id => Assert.Equal(before.Variants[id], after.Variants[id]));
        Assert.Equal(before.Links[seed.LinkOf[seed.Draft.Id]], after.Links[seed.LinkOf[seed.Draft.Id]]);
        Assert.Equal(before.Offers, after.Offers);
        Assert.Equal(
            new[] { seed.A.Id, seed.B.Id }.Order().Select(id => new ChangeRow(id, null, ProductChangeKinds.Status, null, "ACTIVE", "ARCHIVED", ProductChangeSources.BulkEdit, "k6-status")),
            after.Changes);
        Assert.Empty(after.Audits);
        Assert.Equal(0, after.Jobs);
        Assert.Equal(new[] { seed.A.Id, seed.B.Id }.Order().Select(id => ("products", "Product", (Guid?)id)), NewEvents(before, after));

        // Archived already: nothing moves (no variant, link or change row), yet both cards are counted and their version moves.
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var again = await Catalog(db).BulkSetStatusAsync(tenantId, new([seed.A.Id, seed.B.Id], "ARCHIVED"), CancellationToken.None, actor, "k6-status-again");
            Assert.Equal(2, again.Value!.UpdatedCount);
        }
        var twice = await StateAsync(tenantId);
        Assert.All(new[] { seed.A, seed.B }, card => Assert.Equal(new CardRow(ProductStatus.Archived, Start, Start, 3), twice.Cards[card.Id]));
        Assert.Equal(after.Variants, twice.Variants);
        Assert.Equal(after.Links, twice.Links);
        Assert.Equal(after.Offers, twice.Offers);
        Assert.Equal(after.Changes, twice.Changes);
        Assert.Equal(0, twice.Jobs);

        Assert.Equivalent(otherBefore, await StateAsync(other.Tenant.Id), strict: true);
    }

    // Toplu Satışa Aç on archived cards that miss required fields: each is skipped and named with what it misses, the draft
    // is left, nothing is written and nothing queued.
    [PostgreSqlFact]
    public async Task BulkStatus_ActivatingIncompleteCards_SkipsThemAndWritesNothing()
    {
        var seed = await SeedAsync(ProductStatus.Archived);
        var before = await StateAsync(seed.Tenant.Id);

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var result = await Catalog(db).BulkSetStatusAsync(seed.Tenant.Id, new([seed.A.Id, seed.B.Id, seed.Draft.Id], "ACTIVE"), CancellationToken.None);
            Assert.True(result.Succeeded, result.Error?.Message);
            Assert.Equal(0, result.Value!.UpdatedCount);
            Assert.Equal(new[] { seed.A.Id, seed.B.Id }.Order(), result.Value.Skipped.Select(x => x.ProductId).Order());
            Assert.All(result.Value.Skipped, skipped => Assert.NotEmpty(skipped.MissingFields));
            Assert.Equal(["K6 kart A", "K6 kart B"], result.Value.Skipped.Select(x => x.Title).Order(StringComparer.Ordinal));
        }

        Assert.Equivalent(before, await StateAsync(seed.Tenant.Id), strict: true);
    }

    // The refusals: no card or more than 500, a status other than ACTIVE or ARCHIVED (a draft included), and a card of
    // another tenant. Each is answered with its code and writes nothing.
    [PostgreSqlFact]
    public async Task BulkStatus_Refusals_WriteNothing()
    {
        var seed = await SeedAsync(ProductStatus.Active);
        var other = await SeedAsync(ProductStatus.Active);
        var before = await StateAsync(seed.Tenant.Id);
        var otherBefore = await StateAsync(other.Tenant.Id);

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var catalog = Catalog(db);
            async Task Refused(IReadOnlyList<Guid> ids, string status, string code, int httpStatus, string message)
            {
                var result = await catalog.BulkSetStatusAsync(seed.Tenant.Id, new(ids, status), CancellationToken.None);
                Assert.Equal((code, httpStatus, message), (result.Error!.Code, result.Error.Status, result.Error.Message));
            }

            const string limit = "Toplu işlemde 1-500 ürün seçilebilir.";
            await Refused([], "ARCHIVED", "BULK_PRODUCT_LIMIT", 422, limit);
            await Refused([.. Enumerable.Range(0, 501).Select(_ => Guid.CreateVersion7())], "ARCHIVED", "BULK_PRODUCT_LIMIT", 422, limit);
            const string invalid = "Toplu işlem yalnız ACTIVE veya ARCHIVED durumuna izin verir.";
            await Refused([seed.A.Id], "DRAFT", "BULK_PRODUCT_STATUS_INVALID", 422, invalid);
            await Refused([seed.A.Id], "SOLD_OUT", "BULK_PRODUCT_STATUS_INVALID", 422, invalid);
            await Refused([seed.A.Id, other.A.Id], "ARCHIVED", "BULK_PRODUCT_NOT_FOUND", 404, "Seçilen ürünlerden biri bulunamadı veya bu çalışma alanına ait değil.");
        }

        Assert.Equivalent(before, await StateAsync(seed.Tenant.Id), strict: true);
        Assert.Equivalent(otherBefore, await StateAsync(other.Tenant.Id), strict: true);
    }

    // Toplu Değer Ata › Güvenlik Stoğu on card A: every offer of its variants takes the value, loses only its stock mark (the
    // next send of the connection carries the new quantity) and moves its version; the price and code marks, the card, its
    // variants and its link stay. One audit row; no change row, no integration job and no outbox event although the
    // connection's external writes are open. Card B, the draft and another tenant stay.
    [PostgreSqlFact]
    public async Task BulkSafetyStock_ClearsOnlyTheStockMarkOfTheCardsOffers_AndQueuesNothing()
    {
        var seed = await SeedAsync(ProductStatus.Active);
        var other = await SeedAsync(ProductStatus.Active);
        var before = await StateAsync(seed.Tenant.Id);
        var otherBefore = await StateAsync(other.Tenant.Id);

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var result = await Catalog(db).BulkSetFieldAsync(seed.Tenant.Id, new BulkProductFieldCommand([seed.A.Id], BulkProductFields.SafetyStock, "4"), CancellationToken.None, Guid.CreateVersion7(), "k6-safety");
            Assert.True(result.Succeeded, result.Error?.Message);
            Assert.Equal((1, 0, 2), (result.Value!.UpdatedCount, result.Value.UnchangedCount, result.Value.VariantCount));
            Assert.Empty(result.Value.Failures);
            Assert.Empty(result.Value.Skipped!);
        }

        var after = await StateAsync(seed.Tenant.Id);
        foreach (var (offerId, offer) in after.Offers)
            Assert.Equal(seed.OffersOf[seed.A.Id].Contains(offerId) ? before.Offers[offerId] with { SafetyStock = 4, LastStockProjectionVersion = null, Version = 2 } : before.Offers[offerId], offer);
        Assert.Equal(before.Cards, after.Cards);
        Assert.Equal(before.Variants, after.Variants);
        Assert.Equal(before.Links, after.Links);
        Assert.Empty(after.Changes);
        Assert.Equal([new AuditRow(CatalogBulkEditService.BulkFieldAuditAction, "Product", seed.A.Id.ToString("D"), "Toplu Değer Ata: Güvenlik Stoğu = 4", "k6-safety")], after.Audits);
        Assert.Equal(0, after.Jobs);
        Assert.Empty(NewEvents(before, after));
        Assert.Equivalent(otherBefore, await StateAsync(other.Tenant.Id), strict: true);
    }

    // Toplu Değer Ata › Satış Durumu ARCHIVED on card A and the draft: A is archived as the bulk status change does (its
    // variants, its link, a STATUS change row) with one audit row, the draft is left and named; offers stay, no job.
    [PostgreSqlFact]
    public async Task BulkFieldStatus_ArchivesTheCard_NamesTheDraft_AndQueuesNoJob()
    {
        var seed = await SeedAsync(ProductStatus.Active);
        var before = await StateAsync(seed.Tenant.Id);

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var result = await Catalog(db).BulkSetFieldAsync(seed.Tenant.Id, new BulkProductFieldCommand([seed.A.Id, seed.Draft.Id], BulkProductFields.Status, "ARCHIVED"), CancellationToken.None, null, "k6-field-status");
            Assert.True(result.Succeeded, result.Error?.Message);
            // The variant count is every selected model's (the draft's too); the left draft is neither updated nor unchanged.
            Assert.Equal((1, 0, 4), (result.Value!.UpdatedCount, result.Value.UnchangedCount, result.Value.VariantCount));
            Assert.Equal([new BulkProductFieldFailure("K6 taslak", "Taslak ürün kartı; satış durumu yalnız ürün düzenleme ekranından değişir.")], result.Value.Failures);
        }

        var after = await StateAsync(seed.Tenant.Id);
        Assert.Equal(new CardRow(ProductStatus.Archived, Start, Start, 2), after.Cards[seed.A.Id]);
        Assert.All(seed.VariantsOf[seed.A.Id], id => Assert.Equal(new VariantRow(ProductStatus.Archived, Start, 2), after.Variants[id]));
        Assert.Equal(new LinkRow("LOCAL_CHANGES_PENDING", "[\"product\"]", 2), after.Links[seed.LinkOf[seed.A.Id]]);
        Assert.Equal(before.Cards[seed.B.Id], after.Cards[seed.B.Id]);
        Assert.Equal(before.Cards[seed.Draft.Id], after.Cards[seed.Draft.Id]);
        Assert.Equal(before.Links[seed.LinkOf[seed.Draft.Id]], after.Links[seed.LinkOf[seed.Draft.Id]]);
        Assert.Equal(before.Offers, after.Offers);
        Assert.Equal([new ChangeRow(seed.A.Id, null, ProductChangeKinds.Status, null, "ACTIVE", "ARCHIVED", ProductChangeSources.BulkEdit, "k6-field-status")], after.Changes);
        Assert.Equal([new AuditRow(CatalogBulkEditService.BulkFieldAuditAction, "Product", seed.A.Id.ToString("D"), "Toplu Değer Ata: Satış Durumu = Satışa Kapalı", "k6-field-status")], after.Audits);
        Assert.Equal(0, after.Jobs);
        Assert.Equal([("products", "Product", (Guid?)seed.A.Id)], NewEvents(before, after));
    }
}
