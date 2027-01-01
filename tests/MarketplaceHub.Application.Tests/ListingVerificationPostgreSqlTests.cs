using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The nightly link verification and its single-code lookups against the real schema.
[Collection("postgres-integration")]
public sealed class ListingVerificationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    private static readonly System.Collections.Concurrent.ConcurrentBag<Guid> CreatedTenants = [];
    private static readonly Guid Owner = Guid.CreateVersion7();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        var tenantIds = CreatedTenants.ToArray();
        if (tenantIds.Length == 0) return;
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.ConnectionSyncPolicies.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
    }

    [PostgreSqlFact]
    public async Task A_verification_run_changes_link_health_only_and_never_product_content_prices_or_stock()
    {
        var seed = await Seed("TRENDYOL");
        var port = new ScriptedProductPort { Catalog = [Remote("Pazaryeri Başlığı", "869100000001", salePrice: 999m)] };

        var result = await Verify(seed, port);

        Assert.True(result.Succeeded, result.ErrorSummary);
        // The scan asks for n11's documented maximum; each adapter brings it to its own.
        Assert.Equal([250], port.ScanLimits);
        await using var db = fixture.CreateContext();
        var product = await db.Products.AsNoTracking().SingleAsync(x => x.Id == seed.Seen.ProductId);
        Assert.Equal("Panel Başlığı", product.Title);
        var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Seen.Id);
        Assert.Equal(120m, offer.SalePrice);
        Assert.Equal(150m, offer.ListPrice);
        Assert.Equal(5m, (await db.InventoryItems.AsNoTracking().SingleAsync(x => x.VariantId == seed.Seen.Id)).OnHand);
        Assert.False(await db.ProductImportSessions.AnyAsync(x => x.TenantId == seed.Tenant.Id));
        Assert.Equal(1, await db.Products.CountAsync(x => x.TenantId == seed.Tenant.Id && x.Id == seed.Seen.ProductId));
        var seen = await Link(db, seed.Connection.Id, seed.Seen.Id);
        Assert.Null(seen.HealthStatus);
        Assert.NotNull(seen.LastSeenAt);
        // The missed code is suspect now and goes to a single-code lookup the same night.
        var missed = await Link(db, seed.Connection.Id, seed.Missed.Id);
        Assert.Equal(MarketplaceVariantLinkHealth.Suspect, missed.HealthStatus);
        var lookup = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.JobType == MarketplaceJobTypes.ListingLookup);
        Assert.Contains(seed.Missed.Id.ToString(), lookup.PayloadJson);
        // The run's state: one completed run.
        var state = ListingVerificationState.Parse(await db.SyncCursors.AsNoTracking().Where(x => x.ConnectionId == seed.Connection.Id && x.ResourceType == ListingVerificationPolicy.StateCursorResource).Select(x => x.OpaqueCursor).SingleAsync());
        Assert.Equal(1, state.CompletedRuns);
        Assert.NotNull(state.LastCompletedAt);
        // A full scan: it settles the day and is the flow's completed coverage.
        Assert.False(state.LastRunShort);
        Assert.Equal(state.LastCompletedAt, state.LastFullCompletedAt);
        Assert.Equal(state.LastCompletedAt, state.DayCompletedAt);
    }

    // 28-4: the import's notice of codes not found closes in the scan after which no linked code is broken, not before.
    [PostgreSqlFact]
    public async Task A_verification_run_closes_the_not_found_notice_only_when_no_code_is_broken_any_more()
    {
        var seed = await Seed("TRENDYOL");
        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.NotFound).SetProperty(x => x.HealthChangedAt, fixture.Now.AddDays(-2)));
            await new IssueRecorder(db).RecordAsync(seed.Tenant.Id, $"variant-link-not-found:{seed.Connection.Id}", "VARIANT_LINK_NOT_FOUND", "2 kod", fixture.Now, CancellationToken.None);
            await db.SaveChangesAsync();
        }
        async Task<IssueStatus> Notice()
        {
            await using var db = fixture.CreateContext();
            return (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.Code == "VARIANT_LINK_NOT_FOUND")).Status;
        }

        Assert.True((await Verify(seed, new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")] })).Succeeded);
        Assert.Equal(IssueStatus.Open, await Notice());

        Assert.True((await Verify(seed, new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001"), Remote("Ürün 2", "869100000002")] })).Succeeded);
        Assert.Equal(IssueStatus.Resolved, await Notice());
    }

    // Live 9 Nov 2026: SLR007VCD's seven Trendyol-linked colour cards had no listing profile (only products a product sync
    // read after 6 Nov had one), so "Platformlarda Güncelle" refused them with "yayın kaydı yok". The nightly scan reads
    // every listing, so a product it matched gets the imported profile a product sync gives: local rows only, UNKNOWN.
    [PostgreSqlFact]
    public async Task A_verification_run_gives_the_products_it_saw_their_imported_listing_profile()
    {
        var seed = await Seed("TRENDYOL");
        var port = new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")] };

        Assert.True((await Verify(seed, port)).Succeeded);

        await using var db = fixture.CreateContext();
        var profile = await db.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.ConnectionId == seed.Connection.Id && x.ProductId == seed.Seen.ProductId);
        Assert.Equal((ChannelListingProfileSource.MarketplaceImport, "UNKNOWN", true), (profile.Source, profile.ActualStatus, profile.Enabled));
        Assert.Null(profile.ExternalCategoryId);
        var listing = await db.ChannelListingVariants.AsNoTracking().SingleAsync(x => x.ProfileId == profile.Id);
        Assert.Equal((seed.Seen.Id, "869100000001", "UNKNOWN"), (listing.VariantId, listing.ExternalBarcode, listing.ActualStatus));
        Assert.Equal("UNKNOWN", (await db.MarketplaceListingStates.AsNoTracking().SingleAsync(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Seen.Id)).ActualStatus);
        // A product the scan did not list gets nothing.
        Assert.False(await db.ChannelListingProfiles.AnyAsync(x => x.ConnectionId == seed.Connection.Id && x.ProductId == seed.Missed.ProductId));
        // The run still completes and records its state.
        var state = ListingVerificationState.Parse(await db.SyncCursors.AsNoTracking().Where(x => x.ConnectionId == seed.Connection.Id && x.ResourceType == ListingVerificationPolicy.StateCursorResource).Select(x => x.OpaqueCursor).SingleAsync());
        Assert.Equal(1, state.CompletedRuns);
    }

    // Live 12 Dec 2026: 20 PttAVM listing profiles for 822 linked products. PttAVM lists a product with variants under its
    // model code and names its variants by colour and size only (FK4530/7101), while the panel links each variant by its
    // own stock code, so the scan's codes never met the links and no colour card of a variant model got its profile.
    // The colour cards whose linked variants the listed model shows get one; a colour the model does not list does not.
    [PostgreSqlFact]
    public async Task A_ptt_avm_scan_gives_the_colour_cards_of_a_listed_variant_model_their_imported_listing_profile()
    {
        var seed = await Seed("PTTAVM");
        var (bordo, lacivert, yesil) = (NewVariant(seed.Tenant, "FK4530-BO-S", "8691000045301"), NewVariant(seed.Tenant, "FK4530-LA-M", "8691000045302"), NewVariant(seed.Tenant, "FK4530-YE-M", "8691000045303"));
        (bordo.Variant.OptionSignature, lacivert.Variant.OptionSignature, yesil.Variant.OptionSignature) = ("Renk: Bordo | Beden: S", "Renk: Lacivert | Beden: M", "Renk: Yeşil | Beden: M");
        // A card taken off sale (archived) whose colour the model lists: no profile either.
        var siyah = NewVariant(seed.Tenant, "FK4530-SI-S", "8691000045304");
        siyah.Variant.OptionSignature = "Renk: Siyah | Beden: S";
        siyah.Product.Status = ProductStatus.Archived;
        await using (var db = fixture.CreateContext())
        {
            foreach (var card in new[] { bordo, lacivert, yesil, siyah })
            {
                card.Variant.ModelCode = "FK4530";
                db.Products.Add(card.Product);
                db.ProductVariants.Add(card.Variant);
                db.MarketplaceVariantLinks.Add(NewLink(seed.Tenant, seed.Connection, card.Variant, card.Variant.Sku));
            }
            await db.SaveChangesAsync();
        }
        // The same model twice on one page (PttAVM can list a barcode again): one profile per card all the same.
        var listed = PttModel("FK4530", "Bordo", "Lacivert", "Siyah", "S", "M");
        var port = new ScriptedProductPort { Catalog = [listed, listed] };

        Assert.True((await Verify(seed, port)).Succeeded);

        await using var check = fixture.CreateContext();
        foreach (var card in new[] { bordo, lacivert })
        {
            var profile = await check.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.ConnectionId == seed.Connection.Id && x.ProductId == card.Product.Id);
            Assert.Equal((ChannelListingProfileSource.MarketplaceImport, "UNKNOWN", true), (profile.Source, profile.ActualStatus, profile.Enabled));
            var listing = await check.ChannelListingVariants.AsNoTracking().SingleAsync(x => x.ProfileId == profile.Id);
            Assert.Equal((card.Variant.Id, card.Variant.Sku), (listing.VariantId, listing.ExternalSku));
        }
        // Yeşil is linked, but the listed model has no Yeşil: no profile is made for it.
        Assert.False(await check.ChannelListingProfiles.AnyAsync(x => x.ConnectionId == seed.Connection.Id && x.ProductId == yesil.Product.Id));
        Assert.False(await check.ChannelListingProfiles.AnyAsync(x => x.ConnectionId == seed.Connection.Id && x.ProductId == siyah.Product.Id));
        // Only panel rows: nothing was sent (the scripted marketplace answers reads only).
        Assert.False(await check.IntegrationJobs.AnyAsync(x => x.TenantId == seed.Tenant.Id && x.JobType != MarketplaceJobTypes.ListingVerify && x.JobType != MarketplaceJobTypes.ListingLookup));
    }

    // One PttAVM model code over cards of two panel models (two brands: the same code under another brand is another
    // model): which model PttAVM holds is unknown, so no card gets a profile and one warning names it; it closes once the
    // code is no longer ambiguous.
    [PostgreSqlFact]
    public async Task A_ptt_avm_model_code_over_two_panel_models_gets_no_profile_and_one_warning()
    {
        var seed = await Seed("PTTAVM");
        var now = DateTimeOffset.UtcNow;
        var (first, second) = (NewVariant(seed.Tenant, "FK7000-BO-S", "8691000070001"), NewVariant(seed.Tenant, "FK7000-LA-S", "8691000070002"));
        (first.Variant.OptionSignature, second.Variant.OptionSignature) = ("Renk: Bordo | Beden: S", "Renk: Lacivert | Beden: S");
        await using (var db = fixture.CreateContext())
        {
            foreach (var (card, name) in new[] { (first, "MARKAA"), (second, "MARKAB") })
            {
                var brand = new Brand { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, Name = name, NormalizedName = name, IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 };
                db.Brands.Add(brand);
                card.Product.BrandId = brand.Id;
                card.Variant.ModelCode = "FK7000";
                db.Products.Add(card.Product);
                db.ProductVariants.Add(card.Variant);
                db.MarketplaceVariantLinks.Add(NewLink(seed.Tenant, seed.Connection, card.Variant, card.Variant.Sku));
            }
            await db.SaveChangesAsync();
        }

        Assert.True((await Verify(seed, new ScriptedProductPort { Catalog = [PttModel("FK7000", "Bordo", "Lacivert", "S")] })).Succeeded);

        await using (var check = fixture.CreateContext())
        {
            Assert.NotEqual(
                await check.Products.AsNoTracking().Where(x => x.Id == first.Product.Id).Select(x => x.FamilyId).SingleAsync(),
                await check.Products.AsNoTracking().Where(x => x.Id == second.Product.Id).Select(x => x.FamilyId).SingleAsync());
            Assert.False(await check.ChannelListingProfiles.AnyAsync(x => x.ConnectionId == seed.Connection.Id && (x.ProductId == first.Product.Id || x.ProductId == second.Product.Id)));
            var issue = await check.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.Code == "PTTAVM_LISTING_PROFILE_MODEL_AMBIGUOUS");
            Assert.Equal(IssueStatus.Open, issue.Status);
        }

        // The second card's link goes (the owner unlinked it): one model is left, the profile forms and the warning closes.
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id && x.VariantId == second.Variant.Id).ExecuteDeleteAsync();
        Assert.True((await Verify(seed, new ScriptedProductPort { Catalog = [PttModel("FK7000", "Bordo", "Lacivert", "S")] })).Succeeded);

        await using var after = fixture.CreateContext();
        Assert.True(await after.ChannelListingProfiles.AnyAsync(x => x.ConnectionId == seed.Connection.Id && x.ProductId == first.Product.Id));
        Assert.Equal(IssueStatus.Resolved, (await after.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.Code == "PTTAVM_LISTING_PROFILE_MODEL_AMBIGUOUS")).Status);
    }

    private static RemoteCatalogProduct PttModel(string model, params string[] names)
    {
        System.Xml.Linq.XNamespace a = "http://schemas.datacontract.org/2004/07/ePttAVMService";
        System.Xml.Linq.XNamespace n = "http://schemas.datacontract.org/2004/07/ePttAVMService.New";
        var row = new System.Xml.Linq.XElement(a + "StokKontrolDetay", new System.Xml.Linq.XElement(a + "Aktif", "true"),
            new System.Xml.Linq.XElement(a + "Barkod", model), new System.Xml.Linq.XElement(a + "KDVli", "500"), new System.Xml.Linq.XElement(a + "UrunAdi", "Etek"),
            new System.Xml.Linq.XElement(a + "UrunId", "900001"));
        var entries = names.Select((name, index) => new System.Xml.Linq.XElement(n + "Variant", new System.Xml.Linq.XElement(n + "Quantity", "1"),
            new System.Xml.Linq.XElement(n + "VariantId", (7100 + index).ToString()), new System.Xml.Linq.XElement(n + "VariantName", name))).ToList();
        return MarketplaceHub.Infrastructure.Adapters.PttAvm.PttAvmProductMapper.Product(row, [], new Dictionary<string, IReadOnlyList<System.Xml.Linq.XElement>> { [model] = entries })!;
    }

    // T2-D30: the scan records what the marketplace says about the sale of each code it sees, beside the health; an
    // answer that does not say records nothing, and the publication state is never touched. Since 19 Dec 2026 (review of the
    // hourly sale-state reads) an answer that does not say no longer erases a known state: it keeps the last known one with
    // its read time, which says how old it is; unknown stays unknown only where nothing was ever known.
    [PostgreSqlFact]
    public async Task A_verification_run_records_the_sale_state_the_marketplace_gives_and_an_answer_that_does_not_say_keeps_the_known_one()
    {
        var seed = await Seed("TRENDYOL");
        var closed = Remote("Ürün", "869100000001");
        closed = closed with { Variants = [closed.Variants[0] with { SaleState = ListingSaleState.OffSale, SaleStateReason = ListingSaleState.BySeller }] };
        var port = new ScriptedProductPort { Catalog = [closed] };

        Assert.True((await Verify(seed, port)).Succeeded);

        await using (var db = fixture.CreateContext())
        {
            var seen = await Link(db, seed.Connection.Id, seed.Seen.Id);
            Assert.Equal((ListingSaleState.OffSale, ListingSaleState.BySeller), (seen.SaleState, seen.SaleStateReason));
            Assert.NotNull(seen.SaleStateReadAt);
            // A code the scan did not see keeps the unknown it had.
            Assert.Null((await Link(db, seed.Connection.Id, seed.Missed.Id)).SaleState);
            Assert.False(await db.MarketplaceListingStates.AnyAsync(x => x.ConnectionId == seed.Connection.Id && x.ActualStatus == ListingSaleState.OffSale));
        }

        DateTimeOffset? firstRead;
        await using (var db = fixture.CreateContext()) firstRead = (await Link(db, seed.Connection.Id, seed.Seen.Id)).SaleStateReadAt;
        // The next answer has no sale flag: it says nothing, so the last known state stays with its own read time.
        Assert.True((await Verify(seed, new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")] })).Succeeded);
        await using var after = fixture.CreateContext();
        var again = await Link(after, seed.Connection.Id, seed.Seen.Id);
        Assert.Equal((ListingSaleState.OffSale, ListingSaleState.BySeller, firstRead), (again.SaleState, again.SaleStateReason, again.SaleStateReadAt));
    }

    [PostgreSqlFact]
    public async Task A_well_formed_answer_without_the_code_marks_it_not_found_at_once_and_leaves_one_summary()
    {
        var seed = await Seed("TRENDYOL");
        var port = new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")] };
        Assert.True((await Verify(seed, port)).Succeeded);

        var result = await RunLookupJob(seed, port);

        Assert.True(result.Succeeded, result.ErrorSummary);
        await using var db = fixture.CreateContext();
        var missed = await Link(db, seed.Connection.Id, seed.Missed.Id);
        Assert.Equal(MarketplaceVariantLinkHealth.NotFound, missed.HealthStatus);
        Assert.Equal(MarketplaceListingLookupOutcome.NotFound, missed.LastLookupOutcome);
        Assert.Contains(port.LookupFilters, filter => filter.Barcode == "869100000002");
        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.Code == "LISTING_NOT_FOUND");
        Assert.Equal("Trendyol: 1 ürün pazaryerinde bulunamadı.", issue.Summary);
    }

    [PostgreSqlFact]
    public async Task A_lookup_that_fails_leaves_the_code_suspect_and_one_that_finds_it_heals_it()
    {
        var failing = await Seed("TRENDYOL");
        var failingPort = new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")], LookupError = new AdapterError(AdapterErrorClass.Remote5xx, "TRENDYOL_502", "Bad gateway", 502, null, null) };
        Assert.True((await Verify(failing, failingPort)).Succeeded);
        Assert.True((await RunLookupJob(failing, failingPort)).Succeeded);

        var finding = await Seed("TRENDYOL");
        var findingPort = new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")], LookupAnswer = [Remote("Ürün", "869100000002")] };
        Assert.True((await Verify(finding, findingPort)).Succeeded);
        Assert.True((await RunLookupJob(finding, findingPort)).Succeeded);

        await using var db = fixture.CreateContext();
        var unknown = await Link(db, failing.Connection.Id, failing.Missed.Id);
        Assert.Equal(MarketplaceVariantLinkHealth.Suspect, unknown.HealthStatus);
        Assert.Equal(MarketplaceListingLookupOutcome.Unknown, unknown.LastLookupOutcome);
        Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == failing.Tenant.Id && x.Code == "LISTING_NOT_FOUND"));
        var healed = await Link(db, finding.Connection.Id, finding.Missed.Id);
        Assert.Null(healed.HealthStatus);
        Assert.Equal(MarketplaceListingLookupOutcome.Found, healed.LastLookupOutcome);
    }

    // 22 Dec 2026: a link the approval check made holds only Trendyol's variantId. The lookup asks by the barcode the listing was
    // published with, never by that number (Trendyol would answer "not held" for a listing that is there), and an archived listing is
    // asked for among the archived ones before it is called missing.
    [PostgreSqlFact]
    public async Task A_Trendyol_link_without_a_barcode_is_asked_by_its_listings_barcode_and_among_the_archived()
    {
        var seed = await Seed("TRENDYOL");
        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Missed.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalId, "1791753305").SetProperty(x => x.ExternalBarcode, (string?)null).SetProperty(x => x.ExternalSku, (string?)null));
            var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, ProductId = seed.Missed.ProductId, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "LIVE" };
            db.ChannelListingProfiles.Add(profile);
            db.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ProfileId = profile.Id, VariantId = seed.Missed.Id, ExternalSku = "869100000002", ExternalBarcode = "869100000002", DesiredStatus = "LIVE", ActualStatus = "LIVE" });
            await db.SaveChangesAsync();
        }
        var port = new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")], ArchivedAnswer = [Remote("Ürün", "869100000002")] };

        Assert.True((await Verify(seed, port)).Succeeded);
        Assert.True((await RunLookupJob(seed, port)).Succeeded);

        Assert.Equal([("869100000002", false), ("869100000002", true)], port.LookupFilters.Select(filter => (filter.Barcode!, filter.ArchivedOnly)).ToArray());
        await using var check = fixture.CreateContext();
        var link = await Link(check, seed.Connection.Id, seed.Missed.Id);
        Assert.Equal((null, MarketplaceListingLookupOutcome.Found), (link.HealthStatus, link.LastLookupOutcome));
        Assert.Null(link.ExternalBarcode);
    }

    // "Eşleştirmeyi Dene" (owner, 25 Dec 2026): the broken links are asked once by the lookup that exists. A code the marketplace
    // holds heals; one it does not hold is cut, with no new notice. A healthy link is never asked. A press has its own
    // quarter of an hour and leaves the automatic lookups' stamp (their six hours) where it was.
    [PostgreSqlFact]
    public async Task The_owners_lookup_asks_the_broken_links_once_heals_or_cuts()
    {
        var seed = await Seed("TRENDYOL");
        // Whole seconds: the database keeps microseconds.
        var automatic = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.AddHours(-1).ToUnixTimeSeconds());
        void InAQuarterOfAnHour(DateTimeOffset? nextAt) => Assert.InRange(nextAt!.Value, automatic.AddMinutes(74), automatic.AddMinutes(80));
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Missed.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.Rejected).SetProperty(x => x.HealthChangedAt, fixture.Now.AddDays(-2))
                    .SetProperty(x => x.LastLookupAt, automatic).SetProperty(x => x.LastLookupOutcome, MarketplaceListingLookupOutcome.Unknown));
        async Task<ServiceResult<PriceStockLostLinksLookupView>> Ask(Guid tenantId)
        {
            await using var db = fixture.CreateContext();
            return await new LostLinkLookupService(db, fixture.TimeProvider).RequestAsync(tenantId, Owner, seed.Connection.Id, [seed.Missed.Id, seed.Seen.Id], true, "test", CancellationToken.None);
        }

        Assert.Equal(404, (await Ask(Guid.CreateVersion7())).Error!.Status);
        var asked = (await Ask(seed.Tenant.Id)).Value!;
        // The automatic lookup of an hour ago does not hold the press back.
        Assert.Equal((1, 0, 1), (asked.Asked, asked.AskedRecently, asked.NotAskable));
        InAQuarterOfAnHour(asked.NextAt);
        // The same press again while it waits: the same job.
        Assert.Equal(asked.JobId, (await Ask(seed.Tenant.Id)).Value!.JobId);

        var missing = new ScriptedProductPort();
        var notHeld = await RunLookupJob(seed, missing);
        Assert.True(notHeld.Succeeded, notHeld.ErrorSummary);
        Assert.Contains("Eşleştirme denendi: 1 varyant bulunamadı, bağlantısı koparıldı.", notHeld.ErrorSummary);
        Assert.All(missing.LookupFilters, filter => Assert.Equal("869100000002", filter.Barcode));
        await using (var db = fixture.CreateContext())
        {
            var link = await Link(db, seed.Connection.Id, seed.Missed.Id);
            Assert.Equal((MarketplaceVariantLinkHealth.Unlinked, MarketplaceVariantLinkHealth.Rejected, MarketplaceListingLookupOutcome.Unknown), (link.HealthStatus, MarketplaceVariantLinkHealth.UnlinkedPrevious(link.HealthReason), link.LastLookupOutcome));
            Assert.Equal(automatic, link.LastLookupAt);
            Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == seed.Tenant.Id && x.Code == "LISTING_NOT_FOUND"));
        }
        // "Bağlantıyı Geri Al": the link is refused again, as it was.
        await using (var db = fixture.CreateContext())
            Assert.Equal(1, (await new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), fixture.TimeProvider).RelinkLostLinksAsync(seed.Tenant.Id, seed.Connection.Id, [seed.Missed.Id], Owner, "test", CancellationToken.None)).Value!.Removed);
        // Within the quarter of an hour nothing is asked again, and the answer says when it may be.
        var early = (await Ask(seed.Tenant.Id)).Value!;
        Assert.Equal((null, 0, 1), (early.JobId, early.Asked, early.AskedRecently));
        InAQuarterOfAnHour(early.NextAt);
        // A press that ended before it asked anything (its codes still wait in the payload) holds nobody back.
        await using (var db = fixture.CreateContext())
        {
            var job = await db.IntegrationJobs.SingleAsync(x => x.Id == asked.JobId);
            var payload = job.PayloadJson;
            job.PayloadJson = System.Text.Json.JsonSerializer.Serialize(new ListingVerificationService.ListingLookupJobPayload(seed.Connection.Id, [seed.Missed.Id], "PANEL", AskedVariantIds: [seed.Missed.Id]));
            job.Status = JobStatus.Dead;
            await db.SaveChangesAsync();
            Assert.Empty(ListingVerificationService.AskedByThePress(job.PayloadJson, closed: true));
            Assert.Equal([seed.Missed.Id], ListingVerificationService.AskedByThePress(job.PayloadJson, closed: false));
            Assert.Equal([seed.Missed.Id], ListingVerificationService.AskedByThePress(payload, closed: true));
            job.PayloadJson = payload;
            job.Status = JobStatus.Succeeded;
            await db.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == asked.JobId)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.CreatedAt, fixture.Now.AddMinutes(-16)).SetProperty(x => x.CompletedAt, fixture.Now.AddMinutes(-15)));
        var second = (await Ask(seed.Tenant.Id)).Value!;
        Assert.Equal(1, second.Asked);
        Assert.NotEqual(asked.JobId, second.JobId);
        var held = await RunLookupJob(seed, new ScriptedProductPort { LookupAnswer = [Remote("Ürün", "869100000002")] });
        Assert.Contains("Eşleştirme denendi: 1 varyant bulundu, bağlı.", held.ErrorSummary);
        await using (var db = fixture.CreateContext())
        {
            var healed = await Link(db, seed.Connection.Id, seed.Missed.Id);
            Assert.Equal((null, MarketplaceListingLookupOutcome.Found, automatic), (healed.HealthStatus, healed.LastLookupOutcome, healed.LastLookupAt));
        }
    }

    // Owner, 25 Dec 2026: only what the marketplace says it does not hold is cut. A partial answer keeps the found one linked, an error or an
    // unclear answer cuts nothing; the cut writes nothing to the marketplace, stops the sends and closes the listing's issue.
    [PostgreSqlTheory]
    [InlineData("missing", MarketplaceVariantLinkHealth.Unlinked, MarketplaceVariantLinkHealth.Unlinked)]
    [InlineData("partial", null, MarketplaceVariantLinkHealth.Unlinked)]
    [InlineData("error", MarketplaceVariantLinkHealth.NotFound, MarketplaceVariantLinkHealth.NotFound)]
    [InlineData("unclear", MarketplaceVariantLinkHealth.NotFound, MarketplaceVariantLinkHealth.NotFound)]
    public async Task The_owners_lookup_cuts_only_what_the_marketplace_does_not_hold(string answer, string? seen, string missed)
    {
        var seed = await Seed("TRENDYOL");
        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.NotFound).SetProperty(x => x.HealthChangedAt, fixture.Now.AddDays(-2)));
            db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, Code = "LISTING_MISSING", DedupeKey = OperationalIssueKeys.Listing(seed.Connection.Id, seed.Missed.Id), Subject = seed.Missed.Id.ToString("D"), Summary = "yok", Status = IssueStatus.Open, FirstSeenAt = fixture.Now, LastSeenAt = fixture.Now });
            await db.SaveChangesAsync();
            Assert.Equal(2, (await new LostLinkLookupService(db, fixture.TimeProvider).RequestAsync(seed.Tenant.Id, Owner, seed.Connection.Id, [seed.Seen.Id, seed.Missed.Id], true, "test", CancellationToken.None)).Value!.Asked);
        }
        var port = answer switch
        {
            "partial" => new ScriptedProductPort { LookupAnswer = [Remote("Ürün", "869100000001")] },
            "error" => new ScriptedProductPort { LookupError = new AdapterError(AdapterErrorClass.TransientNetwork, "TIMEOUT", "timeout", null, null, null) },
            // So many listings that the filter cannot have been applied.
            "unclear" => new ScriptedProductPort { LookupAnswer = [.. Enumerable.Range(0, ListingVerificationPolicy.MaxLookupVariants + 1).Select(i => Remote("Başka", $"8600000{i:0000}"))] },
            _ => new ScriptedProductPort()
        };
        var result = await RunLookupJob(seed, port);

        Assert.Equal(answer switch
        {
            "missing" => "Eşleştirme denendi: 2 varyant bulunamadı, bağlantıları koparıldı.",
            "partial" => "Eşleştirme denendi: 1 varyant bulundu, bağlı. 1 varyant bulunamadı, bağlantısı koparıldı.",
            _ => "Eşleştirme denendi: 2 varyant için net yanıt gelmedi, bağlantısı olduğu gibi kaldı."
        }, result.ErrorSummary);
        await using var check = fixture.CreateContext();
        Assert.Equal((seen, missed), ((await Link(check, seed.Connection.Id, seed.Seen.Id)).HealthStatus, (await Link(check, seed.Connection.Id, seed.Missed.Id)).HealthStatus));
        var cut = missed == MarketplaceVariantLinkHealth.Unlinked;
        Assert.Equal(cut ? IssueStatus.Resolved : IssueStatus.Open, (await check.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.Code == "LISTING_MISSING")).Status);
        var audits = await check.AuditLogs.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id && x.Action == PriceStockMonitorService.LostLinkRemovedAction).ToListAsync();
        Assert.Equal(answer switch { "missing" => 2, "partial" => 1, _ => 0 }, audits.Count);
        Assert.All(audits, audit => Assert.Equal(Owner, audit.ActorUserId));
        // The panel's own work alone: no send was queued, and none is built for a cut variant, asked for by itself too.
        Assert.Equal(1, await check.IntegrationJobs.CountAsync(x => x.TenantId == seed.Tenant.Id));
        if (!cut) return;
        var build = await new PriceInventoryComposer(check).BuildAsync(seed.Tenant.Id, seed.Connection.Id, new() { VariantId = seed.Missed.Id }, CancellationToken.None);
        Assert.False(build.Succeeded && build.Value!.Lines.Count > 0);
        // "Eksik Teklifleri Aç" leaves it out as well.
        await check.ChannelOffers.Where(x => x.ConnectionId == seed.Connection.Id).ExecuteDeleteAsync();
        Assert.DoesNotContain(await PanelPriceOffers.CandidatesAsync(check, seed.Tenant.Id, seed.Connection.Id, CancellationToken.None), candidate => candidate.VariantId == seed.Missed.Id);
    }

    private static AdapterResult<AdapterPageResult<RemoteCatalogProduct>> Page(IReadOnlyList<RemoteCatalogProduct> items, params AdapterPageIssue[] issues) =>
        AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(items, null, false, items.Count, issues));

    private async Task SetHealth(Seeded seed, Guid variantId, string? status, string? reason = null)
    {
        await using var db = fixture.CreateContext();
        await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id && x.VariantId == variantId)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthStatus, status).SetProperty(x => x.HealthReason, reason).SetProperty(x => x.HealthChangedAt, fixture.Now.AddDays(-2)));
    }

    private async Task<PriceStockLostLinksLookupView> Press(Seeded seed, params Guid[] variantIds)
    {
        await using var db = fixture.CreateContext();
        return (await new LostLinkLookupService(db, fixture.TimeProvider).RequestAsync(seed.Tenant.Id, Owner, seed.Connection.Id, variantIds, true, "test", CancellationToken.None)).Value!;
    }

    private async Task<MarketplaceVariantLink> LinkOf(Seeded seed, Guid variantId)
    {
        await using var db = fixture.CreateContext();
        return await Link(db, seed.Connection.Id, variantId);
    }

    // What a press cut stays a lost link: the next press asks about it again (no second cut, its own sentence) and heals it once the
    // marketplace holds it. What the owner cut himself is never asked about.
    [PostgreSqlFact]
    public async Task A_link_the_lookup_cut_is_asked_again_and_one_the_owner_cut_is_not()
    {
        var seed = await Seed("TRENDYOL");
        await SetHealth(seed, seed.Missed.Id, MarketplaceVariantLinkHealth.Unlinked, MarketplaceVariantLinkHealth.UnlinkedByLookupReasonPrefix + MarketplaceVariantLinkHealth.NotFound);
        await SetHealth(seed, seed.Seen.Id, MarketplaceVariantLinkHealth.Unlinked, MarketplaceVariantLinkHealth.UnlinkedReasonPrefix + MarketplaceVariantLinkHealth.NotFound);

        var asked = await Press(seed, seed.Seen.Id, seed.Missed.Id);
        Assert.Equal((1, 1), (asked.Asked, asked.NotAskable));
        var again = new ScriptedProductPort();
        Assert.Equal("Eşleştirme denendi: 1 varyant yine bulunamadı, bağlantısı kopuk kaldı.", (await RunLookupJob(seed, again)).ErrorSummary);
        Assert.All(again.LookupFilters, filter => Assert.Equal("869100000002", filter.Barcode));
        await using (var db = fixture.CreateContext())
        {
            Assert.True(MarketplaceVariantLinkHealth.IsCutByLookup((await LinkOf(seed, seed.Missed.Id)).HealthStatus, (await LinkOf(seed, seed.Missed.Id)).HealthReason));
            Assert.False(await db.AuditLogs.AnyAsync(x => x.TenantId == seed.Tenant.Id && x.Action == PriceStockMonitorService.LostLinkRemovedAction));
            // The two lists the panel reads: every cut link, and the ones the lookup cut.
            var monitor = new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            Assert.Equal(2, (await monitor.LostLinksAsync(seed.Tenant.Id, seed.Connection.Id, "UNLINKED", 1, 50, CancellationToken.None)).Value!.TotalCount);
            Assert.Equal([seed.Missed.Id], (await monitor.LostLinksAsync(seed.Tenant.Id, seed.Connection.Id, "UNLINKED_BY_LOOKUP", 1, 50, CancellationToken.None)).Value!.Items.Select(x => x.VariantId));
            await db.IntegrationJobs.Where(x => x.Id == asked.JobId)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.CreatedAt, fixture.Now.AddMinutes(-16)).SetProperty(x => x.CompletedAt, fixture.Now.AddMinutes(-15)));
        }

        Assert.Equal(1, (await Press(seed, seed.Seen.Id, seed.Missed.Id)).Asked);
        Assert.Equal("Eşleştirme denendi: 1 varyant bulundu, bağlı.", (await RunLookupJob(seed, new ScriptedProductPort { LookupAnswer = [Remote("Ürün", "869100000002")] })).ErrorSummary);
        Assert.Null((await LinkOf(seed, seed.Missed.Id)).HealthStatus);
        Assert.Equal(MarketplaceVariantLinkHealth.Unlinked, (await LinkOf(seed, seed.Seen.Id)).HealthStatus);
    }

    // The night's scan heals what a press cut once it sees the code, as it heals NOT_FOUND; the owner's own cut stays cut.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_nightly_scan_heals_a_link_the_lookup_cut_never_one_the_owner_cut(bool byLookup)
    {
        var seed = await Seed("TRENDYOL");
        var reason = (byLookup ? MarketplaceVariantLinkHealth.UnlinkedByLookupReasonPrefix : MarketplaceVariantLinkHealth.UnlinkedReasonPrefix) + MarketplaceVariantLinkHealth.Rejected;
        await SetHealth(seed, seed.Missed.Id, MarketplaceVariantLinkHealth.Unlinked, reason);

        Assert.True((await Verify(seed, new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001"), Remote("Ürün", "869100000002")] })).Succeeded);

        var link = await LinkOf(seed, seed.Missed.Id);
        Assert.Equal(byLookup ? (null, null) : (MarketplaceVariantLinkHealth.Unlinked, reason), (link.HealthStatus, link.HealthReason));
        Assert.NotNull(link.LastSeenAt);
        // The date of the owner's own cut stays too.
        Assert.Equal(byLookup, link.HealthChangedAt > fixture.Now.AddDays(-1));
    }

    // Not on the night's list: the scan's own lookup asks about the press's cut only, and a "not held" leaves it cut, with no new notice.
    [PostgreSqlFact]
    public async Task The_nightly_lookup_asks_about_a_link_the_lookup_cut_and_leaves_it_cut()
    {
        var seed = await Seed("TRENDYOL");
        var reason = MarketplaceVariantLinkHealth.UnlinkedByLookupReasonPrefix + MarketplaceVariantLinkHealth.NotFound;
        await SetHealth(seed, seed.Missed.Id, MarketplaceVariantLinkHealth.Unlinked, reason);
        var port = new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")] };
        Assert.True((await Verify(seed, port)).Succeeded);
        Assert.True((await RunLookupJob(seed, port)).Succeeded);

        Assert.All(port.LookupFilters, filter => Assert.Equal("869100000002", filter.Barcode));
        Assert.NotEmpty(port.LookupFilters);
        var link = await LinkOf(seed, seed.Missed.Id);
        Assert.Equal((MarketplaceVariantLinkHealth.Unlinked, reason), (link.HealthStatus, link.HealthReason));
        await using var db = fixture.CreateContext();
        Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == seed.Tenant.Id && x.Code == "LISTING_NOT_FOUND"));
    }

    // Only a press that asked for it cuts: a job queued before that existed (no user, no CutNotFound) or without the wish cuts nothing.
    [PostgreSqlTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_lookup_without_the_wish_to_cut_cuts_nothing(bool named, bool cutNotFound)
    {
        var seed = await Seed("TRENDYOL");
        await SetHealth(seed, seed.Missed.Id, MarketplaceVariantLinkHealth.NotFound);
        var asked = await Press(seed, seed.Missed.Id);
        await using (var db = fixture.CreateContext())
        {
            var job = await db.IntegrationJobs.SingleAsync(x => x.Id == asked.JobId);
            job.PayloadJson = JsonSerializer.Serialize(new ListingVerificationService.ListingLookupJobPayload(seed.Connection.Id, [seed.Missed.Id], "PANEL", AskedVariantIds: [seed.Missed.Id], UserId: named ? Owner : null, CutNotFound: cutNotFound));
            if (!named && !cutNotFound) Assert.DoesNotContain("CutNotFound", job.PayloadJson);
            await db.SaveChangesAsync();
        }

        Assert.Equal("Eşleştirme denendi: 1 varyant bulunamadı.", (await RunLookupJob(seed, new ScriptedProductPort())).ErrorSummary);
        Assert.Equal(MarketplaceVariantLinkHealth.NotFound, (await LinkOf(seed, seed.Missed.Id)).HealthStatus);
    }

    // The quota ends in the middle: what was answered stays cut and saved, the rest is as it was and waits for the retry.
    [PostgreSqlFact]
    public async Task A_quota_refusal_in_the_middle_keeps_the_rest_linked_until_the_retry()
    {
        var seed = await Seed("PAZARAMA");
        await SetHealth(seed, seed.Seen.Id, MarketplaceVariantLinkHealth.NotFound);
        await SetHealth(seed, seed.Missed.Id, MarketplaceVariantLinkHealth.NotFound);
        var asked = await Press(seed, seed.Seen.Id, seed.Missed.Id);
        var refused = AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Failure(new AdapterError(AdapterErrorClass.RateLimit, "RATE", "kota", null, null, null));

        var stopped = await RunLookupJob(seed, new ScriptedProductPort { Script = (_, turn) => turn == 1 ? null : refused });
        Assert.False(stopped.Succeeded);
        var states = new[] { (await LinkOf(seed, seed.Seen.Id)).HealthStatus, (await LinkOf(seed, seed.Missed.Id)).HealthStatus };
        Assert.Equal([MarketplaceVariantLinkHealth.NotFound, MarketplaceVariantLinkHealth.Unlinked], states.Order(StringComparer.Ordinal));
        await using (var db = fixture.CreateContext())
        {
            var payload = JsonSerializer.Deserialize<ListingVerificationService.ListingLookupJobPayload>((await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == asked.JobId)).PayloadJson)!;
            Assert.Equal((1, 1), (payload.VariantIds.Count, payload.NotFound));
            await db.IntegrationJobs.Where(x => x.Id == asked.JobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Pending));
        }

        Assert.Equal("Eşleştirme denendi: 2 varyant bulunamadı, bağlantıları koparıldı.", (await RunLookupJob(seed, new ScriptedProductPort())).ErrorSummary);
    }

    // A row the adapter could not read may be the one asked about: nothing is cut, and what the answer names is still found.
    [PostgreSqlFact]
    public async Task An_answer_with_an_unreadable_row_never_says_not_held()
    {
        var seed = await Seed("N11");
        await SetHealth(seed, seed.Seen.Id, MarketplaceVariantLinkHealth.NotFound);
        await SetHealth(seed, seed.Missed.Id, MarketplaceVariantLinkHealth.NotFound);
        await Press(seed, seed.Seen.Id, seed.Missed.Id);
        var port = new ScriptedProductPort { Script = (filter, _) => Page(filter.Barcode == "869100000001" ? [Remote("Ürün", "869100000001")] : [], new AdapterPageIssue("PRODUCT_INVALID", "1", "okunamadı")) };

        Assert.Equal("Eşleştirme denendi: 1 varyant bulundu, bağlı. 1 varyant için net yanıt gelmedi, bağlantısı olduğu gibi kaldı.", (await RunLookupJob(seed, port)).ErrorSummary);
        Assert.Equal(MarketplaceVariantLinkHealth.NotFound, (await LinkOf(seed, seed.Missed.Id)).HealthStatus);
    }

    // Hepsiburada: a listing opened again carries a new hbSku under the same stock code. The stock code is asked before the cut.
    [PostgreSqlTheory]
    [InlineData("relisted", null, "HBV0000NEW1")]
    [InlineData("gone", MarketplaceVariantLinkHealth.Unlinked, "HBV0000OLD1")]
    [InlineData("error", MarketplaceVariantLinkHealth.NotFound, "HBV0000OLD1")]
    [InlineData("twice", MarketplaceVariantLinkHealth.NotFound, "HBV0000OLD1")]
    [InlineData("taken", MarketplaceVariantLinkHealth.NotFound, "HBV0000OLD1")]
    public async Task A_hepsiburada_link_is_cut_only_when_neither_of_its_codes_is_held(string answer, string? health, string externalId)
    {
        var seed = await Seed("HEPSIBURADA");
        await SetHealth(seed, seed.Missed.Id, MarketplaceVariantLinkHealth.NotFound);
        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Missed.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.ExternalId, "HBV0000OLD1").SetProperty(x => x.ExternalSku, "LV-MISSED"));
            if (answer == "taken")
                await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Seen.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ExternalId, "HBV0000NEW1"));
            await db.ChannelOffers.Where(x => x.ConnectionId == seed.Connection.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastPriceHash, "SENT").SetProperty(x => x.LastStockProjectionVersion, 4)
                .SetProperty(x => x.LastSentCode, "HBV0000OLD1").SetProperty(x => x.LastSentSalePrice, 120m).SetProperty(x => x.LastSentListPrice, 150m).SetProperty(x => x.LastSentQuantity, 5));
        }
        RemoteCatalogProduct Listed(string hbSku)
        {
            var product = Remote("Ürün", "869100000002");
            return product with { Variants = [product.Variants[0] with { ExternalVariantId = hbSku, Sku = "LV-MISSED" }] };
        }
        await Press(seed, seed.Missed.Id);
        var port = new ScriptedProductPort
        {
            Script = (filter, _) => filter.Sku != "LV-MISSED" ? Page([]) : answer switch
            {
                "gone" => Page([]),
                "error" => AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Failure(new AdapterError(AdapterErrorClass.TransientNetwork, "TIMEOUT", "timeout", null, null, null)),
                "twice" => Page([Listed("HBV0000NEW1"), Listed("HBV0000NEW2")]),
                _ => Page([Listed("HBV0000NEW1")])
            }
        };

        var result = await RunLookupJob(seed, port);
        Assert.Equal(["HBV0000OLD1", "LV-MISSED"], port.LookupFilters.Select(filter => filter.ProductMainId ?? filter.Sku));
        Assert.Contains(answer switch { "relisted" => "1 varyant bulundu, bağlı.", "gone" => "bağlantısı koparıldı.", _ => "net yanıt gelmedi" }, result.ErrorSummary);
        var link = await LinkOf(seed, seed.Missed.Id);
        Assert.Equal((health, externalId, "LV-MISSED"), (link.HealthStatus, link.ExternalId, link.ExternalSku));
        // Moved to a new id: what was sent to the old one is forgotten, by the job's own SettleAsync and never the save's fallback.
        // The other variant's offer, and every offer whose link did not move, keep their marks.
        Assert.Equal(0, lastFallbacks);
        await using var read = fixture.CreateContext();
        var offers = await read.ChannelOffers.AsNoTracking().Where(x => x.ConnectionId == seed.Connection.Id).ToDictionaryAsync(x => x.VariantId);
        Assert.All(offers.Values, offer => Assert.Equal(answer == "relisted" && offer.VariantId == seed.Missed.Id ? (null, null, null, null, null, null) : ("SENT", 4L, "HBV0000OLD1", 120m, 150m, 5m),
            ((string?, long?, string?, decimal?, decimal?, decimal?))(offer.LastPriceHash, offer.LastStockProjectionVersion, offer.LastSentCode, offer.LastSentSalePrice, offer.LastSentListPrice, offer.LastSentQuantity)));
    }

    // The same listing asked about by the panel itself (a refused send, the nightly scan): found under its new hbSku the link moves, so the
    // next send reaches it; otherwise the code is not held, as its own answer said, and nothing is cut.
    [PostgreSqlTheory]
    [InlineData("relisted", null, "HBV0000NEW1")]
    [InlineData("gone", MarketplaceVariantLinkHealth.NotFound, "HBV0000OLD1")]
    [InlineData("twice", MarketplaceVariantLinkHealth.NotFound, "HBV0000OLD1")]
    [InlineData("taken", MarketplaceVariantLinkHealth.NotFound, "HBV0000OLD1")]
    [InlineData("anothers-code", MarketplaceVariantLinkHealth.NotFound, "HBV0000OLD1")]
    [InlineData("another-barcode", MarketplaceVariantLinkHealth.NotFound, "HBV0000OLD1")]
    public async Task A_refused_send_finds_a_hepsiburada_listing_opened_again_under_a_new_code(string answer, string? health, string externalId)
    {
        var seed = await Seed("HEPSIBURADA");
        // Matched by hand, a link can carry the stock code of another panel variant: the listing of that code is the other one's.
        var asked = answer == "anothers-code" ? seed.Seen.Sku : "LV-MISSED";
        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Missed.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.ExternalId, "HBV0000OLD1").SetProperty(x => x.ExternalSku, asked).SetProperty(x => x.ExternalBarcode, answer == "another-barcode" ? "869999999999" : "869100000002"));
            if (answer == "anothers-code")
                await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Seen.Id).ExecuteDeleteAsync();
            if (answer == "taken")
                await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Seen.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ExternalId, "HBV0000NEW1"));
            await db.ChannelOffers.Where(x => x.ConnectionId == seed.Connection.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastPriceHash, "SENT").SetProperty(x => x.LastSentCode, "HBV0000OLD1"));
            await Processor(db, new ScriptedProductPort()).QueueListingLookupsForRefusedCodes(seed.Tenant.Id, seed.Connection.Id, [seed.Missed.Id], CancellationToken.None);
        }
        RemoteCatalogProduct Listed(string hbSku)
        {
            var product = Remote("Ürün", "869100000002");
            return product with { Variants = [product.Variants[0] with { ExternalVariantId = hbSku, Sku = asked }] };
        }
        var port = new ScriptedProductPort
        {
            Script = (filter, _) => filter.Sku != asked || answer == "gone" ? Page([]) : Page(answer == "twice" ? [Listed("HBV0000NEW1"), Listed("HBV0000NEW2")] : [Listed("HBV0000NEW1")])
        };

        Assert.True((await RunLookupJob(seed, port)).Succeeded);
        Assert.Equal(["HBV0000OLD1", asked], port.LookupFilters.Select(filter => filter.ProductMainId ?? filter.Sku));
        var link = await LinkOf(seed, seed.Missed.Id);
        Assert.Equal((health, externalId, asked), (link.HealthStatus, link.ExternalId, link.ExternalSku));
        Assert.Equal(0, lastFallbacks);
        await using var read = fixture.CreateContext();
        Assert.All(await read.ChannelOffers.AsNoTracking().Where(x => x.ConnectionId == seed.Connection.Id).ToListAsync(),
            offer => Assert.Equal(answer == "relisted" && offer.VariantId == seed.Missed.Id ? null : "SENT", offer.LastPriceHash));
    }

    // The "no panel product for this listing" warning of a listing the marketplace does not hold ends with the cut: it no longer closes by
    // age (OwnerWorkCodes). The owner's own cut says nothing of the listing, so it and every other listing's warning stay.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_lookups_cut_closes_the_listings_own_unmatched_warning_and_the_owners_does_not(bool byLookup)
    {
        var seed = await Seed("PTTAVM");
        await SetHealth(seed, seed.Missed.Id, MarketplaceVariantLinkHealth.NotFound);
        string Key(string listing) => $"{OrphanedOperationalIssues.Unmatched}{seed.Connection.Id}:{listing}";
        string[] own = [Key("869100000002"), PttAvmProductMapping.UnmatchedKey(seed.Connection.Id, seed.Missed.Id)];
        string[] others = [Key("869100000001"), PttAvmProductMapping.UnmatchedKey(seed.Connection.Id, seed.Seen.Id), $"{OrphanedOperationalIssues.Unmatched}{Guid.CreateVersion7()}:869100000002"];
        await using var db = fixture.CreateContext();
        db.OperationalIssues.AddRange(own.Concat(others).Select(key => new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, Code = OrphanedOperationalIssues.MappingUnmatchedCode, DedupeKey = key, Summary = "Pazar yeri varyantı eşleşmedi: test.", Status = IssueStatus.Open, FirstSeenAt = fixture.Now, LastSeenAt = fixture.Now, OccurrenceCount = 1 }));
        await db.SaveChangesAsync();

        Assert.Equal(1, (await LostLinkRemoval.ChangeAsync(db, seed.Tenant.Id, seed.Connection.Id, [seed.Missed.Id], undo: false, Owner, "test", fixture.Now, CancellationToken.None, byLookup)).Value!.Removed);

        var open = await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id && x.Status == IssueStatus.Open).Select(x => x.DedupeKey).ToListAsync();
        Assert.Equal((byLookup ? others : [.. own, .. others]).Order(), open.Order());
        Assert.All(await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id && x.Status == IssueStatus.Resolved).ToListAsync(), issue => Assert.Equal(OperationalIssueKinds.ResolvedAuto, issue.ResolutionKind));
    }

    // "Bağlantıyı Geri Al" gives back the state before the cut, whichever way the link was cut.
    [PostgreSqlTheory]
    [InlineData(true, MarketplaceVariantLinkHealth.Rejected)]
    [InlineData(true, MarketplaceVariantLinkHealth.NotFound)]
    [InlineData(false, MarketplaceVariantLinkHealth.Rejected)]
    [InlineData(false, MarketplaceVariantLinkHealth.NotFound)]
    public async Task Giving_a_cut_link_back_restores_its_state_whichever_way_it_was_cut(bool byLookup, string before)
    {
        var seed = await Seed("TRENDYOL");
        await SetHealth(seed, seed.Missed.Id, before);
        await using var db = fixture.CreateContext();
        Assert.Equal(1, (await LostLinkRemoval.ChangeAsync(db, seed.Tenant.Id, seed.Connection.Id, [seed.Missed.Id], undo: false, Owner, "test", fixture.Now, CancellationToken.None, byLookup)).Value!.Removed);
        var cut = await LinkOf(seed, seed.Missed.Id);
        Assert.Equal((MarketplaceVariantLinkHealth.Unlinked, byLookup), (cut.HealthStatus, MarketplaceVariantLinkHealth.IsCutByLookup(cut.HealthStatus, cut.HealthReason)));
        Assert.Equal(1, (await LostLinkRemoval.ChangeAsync(db, seed.Tenant.Id, seed.Connection.Id, [seed.Missed.Id], undo: true, Owner, "test", fixture.Now, CancellationToken.None)).Value!.Removed);
        Assert.Equal(before, (await LinkOf(seed, seed.Missed.Id)).HealthStatus);
    }

    // The press's job died before its first question: the next press asks at once, without the quarter of an hour.
    [PostgreSqlFact]
    public async Task A_press_that_asked_nothing_does_not_hold_the_next_one_back()
    {
        var seed = await Seed("TRENDYOL");
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Missed.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.NotFound).SetProperty(x => x.HealthChangedAt, fixture.Now.AddDays(-2)));
        async Task<PriceStockLostLinksLookupView> Ask()
        {
            await using var db = fixture.CreateContext();
            return (await new LostLinkLookupService(db, fixture.TimeProvider).RequestAsync(seed.Tenant.Id, Owner, seed.Connection.Id, [seed.Missed.Id], true, "test", CancellationToken.None)).Value!;
        }

        var died = await Ask();
        Assert.Equal(1, died.Asked);
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == died.JobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Dead).SetProperty(x => x.CompletedAt, fixture.Now));

        var again = await Ask();
        Assert.Equal((1, 0), (again.Asked, again.AskedRecently));
        Assert.NotNull(again.JobId);
        Assert.NotEqual(died.JobId, again.JobId);
    }

    [PostgreSqlFact]
    public async Task A_suspect_code_missed_again_after_an_undecided_lookup_breaks_on_the_second_scan()
    {
        var seed = await Seed("TRENDYOL");
        var port = new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")], LookupError = new AdapterError(AdapterErrorClass.TransientNetwork, "TIMEOUT", "timeout", null, null, null) };
        Assert.True((await Verify(seed, port)).Succeeded);
        Assert.True((await RunLookupJob(seed, port)).Succeeded);

        Assert.True((await Verify(seed, port)).Succeeded);

        await using var db = fixture.CreateContext();
        Assert.Equal(MarketplaceVariantLinkHealth.NotFound, (await Link(db, seed.Connection.Id, seed.Missed.Id)).HealthStatus);
        Assert.True(await db.OperationalIssues.AnyAsync(x => x.TenantId == seed.Tenant.Id && x.Code == "LISTING_NOT_FOUND"));
    }

    [PostgreSqlFact]
    public async Task A_flat_catalog_only_records_its_first_two_runs_and_enforces_from_the_third()
    {
        var seed = await Seed("N11");
        var port = new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")] };

        Assert.True((await Verify(seed, port)).Succeeded);
        Assert.True((await RunLookupJob(seed, port)).Succeeded);
        await using (var db = fixture.CreateContext())
        {
            var observed = await Link(db, seed.Connection.Id, seed.Missed.Id);
            Assert.Null(observed.HealthStatus);
            Assert.Equal(MarketplaceListingLookupOutcome.NotFound, observed.LastLookupOutcome);
            var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.Code == "LISTING_VERIFY_OBSERVE");
            // Scan 2 Dec 2026, UK-5: the run records when codes were seen and asked; it says so, and changes no health state.
            Assert.Contains("Bağların sağlık durumu değiştirilmedi; yalnız görülme ve sorgu zamanları kaydedildi.", issue.Summary);
            Assert.DoesNotContain("Hiçbir durum değiştirilmedi", issue.Summary);
            Assert.Contains("1 kod bulunamadı", issue.Summary);
            Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == seed.Tenant.Id && x.Code == "LISTING_NOT_FOUND"));
        }

        Assert.True((await Verify(seed, port)).Succeeded);
        await using (var db = fixture.CreateContext())
            Assert.Null((await Link(db, seed.Connection.Id, seed.Missed.Id)).HealthStatus);

        Assert.True((await Verify(seed, port)).Succeeded);
        await using (var db = fixture.CreateContext())
            Assert.Equal(MarketplaceVariantLinkHealth.Suspect, (await Link(db, seed.Connection.Id, seed.Missed.Id)).HealthStatus);
    }

    [PostgreSqlFact]
    public async Task Archived_products_and_publications_on_their_way_are_never_marked_missing()
    {
        var seed = await Seed("TRENDYOL", missedArchived: true);
        var inFlight = NewVariant(seed.Tenant, "LV-FLIGHT", "869100000003");
        await using (var db = fixture.CreateContext())
        {
            db.Products.Add(inFlight.Product);
            db.ProductVariants.Add(inFlight.Variant);
            db.MarketplaceVariantLinks.Add(NewLink(seed.Tenant, seed.Connection, inFlight.Variant, "869100000003"));
            db.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, VariantId = inFlight.Variant.Id, DesiredStatus = "LIVE", ActualStatus = "APPROVAL_PENDING" });
            await db.SaveChangesAsync();
        }
        var port = new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")] };

        Assert.True((await Verify(seed, port)).Succeeded);

        await using var check = fixture.CreateContext();
        Assert.Null((await Link(check, seed.Connection.Id, seed.Missed.Id)).HealthStatus);
        Assert.Null((await Link(check, seed.Connection.Id, inFlight.Variant.Id)).HealthStatus);
        Assert.False(await check.IntegrationJobs.AnyAsync(x => x.TenantId == seed.Tenant.Id && x.JobType == MarketplaceJobTypes.ListingLookup));
    }

    [PostgreSqlFact]
    public async Task A_short_scan_marks_nothing_and_asks_nothing()
    {
        var seed = await Seed("TRENDYOL");
        await using (var db = fixture.CreateContext())
        {
            for (var i = 0; i < 3; i++)
            {
                var extra = NewVariant(seed.Tenant, $"LV-X{i}", $"86910000009{i}");
                db.Products.Add(extra.Product);
                db.ProductVariants.Add(extra.Variant);
                db.MarketplaceVariantLinks.Add(NewLink(seed.Tenant, seed.Connection, extra.Variant, $"86910000009{i}"));
            }
            await db.SaveChangesAsync();
        }
        var port = new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")] };

        Assert.True((await Verify(seed, port)).Succeeded);

        await using var check = fixture.CreateContext();
        Assert.Null((await Link(check, seed.Connection.Id, seed.Missed.Id)).HealthStatus);
        Assert.True(await check.OperationalIssues.AnyAsync(x => x.TenantId == seed.Tenant.Id && x.Code == "VARIANT_LINK_SCAN_SHORT"));
        Assert.False(await check.IntegrationJobs.AnyAsync(x => x.TenantId == seed.Tenant.Id && x.JobType == MarketplaceJobTypes.ListingLookup));
        // A short scan is not the day's run (the scheduler queues another) and not a full completion for the health.
        var state = ListingVerificationState.Parse(await check.SyncCursors.AsNoTracking().Where(x => x.ConnectionId == seed.Connection.Id && x.ResourceType == ListingVerificationPolicy.StateCursorResource).Select(x => x.OpaqueCursor).SingleAsync());
        Assert.True(state.LastRunShort);
        Assert.NotNull(state.LastCompletedAt);
        Assert.Null(state.LastFullCompletedAt);
        Assert.Null(state.DayCompletedAt);
        Assert.Null(state.FullCompletedAt);
    }

    [PostgreSqlFact]
    public async Task A_pazarama_stock_line_refused_for_an_unknown_barcode_makes_the_link_suspect_and_asks_about_it()
    {
        var seed = await Seed("PAZARAMA");
        var barcode = "869100000002";
        long projection;
        long priceVersion;
        await using (var db = fixture.CreateContext())
        {
            projection = (await db.InventoryItems.SingleAsync(x => x.VariantId == seed.Missed.Id)).ProjectionVersion;
            priceVersion = (await db.ChannelOffers.SingleAsync(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Missed.Id)).PriceVersion;
        }
        await using var setup = fixture.CreateContext();
        var offer = await setup.ChannelOffers.AsNoTracking().SingleAsync(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Missed.Id);
        var line = new PriceInventoryPushLine(seed.Missed.Id, offer.Id, barcode, 5m, 150m, 120m, "TRY", projection, priceVersion, "hash");
        var body = PazaramaPriceInventoryRules.Payload([(line, false, true)]);
        var jobId = Guid.CreateVersion7();
        var payload = new PriceInventoryJobPayload(jobId, seed.Connection.Id, "POLL", "hash", body, [line], "s:id-1:1:0", DateTimeOffset.UtcNow.AddMinutes(-1));
        var payloadJson = JsonSerializer.Serialize(payload);
        setup.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = payloadJson, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"pi:{jobId:N}", EffectIdempotencyKey = $"pi:{jobId:N}", Status = JobStatus.Leased, AvailableAt = DateTimeOffset.UtcNow, CorrelationId = "pi", CreatedAt = DateTimeOffset.UtcNow, Version = 1 }.Stamped());
        await setup.SaveChangesAsync();
        var port = new ScriptedProductPort
        {
            Operation = new RemoteOperationStatus("s:id-1:1:0", "COMPLETED", [new RemoteOperationLine(barcode, false, null, "PAZARAMA_STOCK_REJECTED", false, "Ürün bulunamadı")])
        };

        await using var db2 = fixture.CreateContext();
        var result = await Processor(db2, port).ProcessAsync(seed.Tenant.Id, seed.Connection.Id, MarketplaceJobTypes.PriceInventorySync, payloadJson, "pi", CancellationToken.None, jobId);

        Assert.False(result.Succeeded);
        await using var check = fixture.CreateContext();
        Assert.Equal(MarketplaceVariantLinkHealth.Suspect, (await Link(check, seed.Connection.Id, seed.Missed.Id)).HealthStatus);
        var lookup = await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.JobType == MarketplaceJobTypes.ListingLookup);
        Assert.StartsWith($"listing-lookup:{seed.Connection.Id:N}:push:{seed.Missed.Id:N}:", lookup.JobDedupKey);
    }

    [PostgreSqlFact]
    public async Task A_code_the_marketplace_no_longer_knows_gets_no_price_or_stock_even_for_the_variant_alone()
    {
        var seed = await Seed("N11");
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Missed.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.NotFound));

        await using var check = fixture.CreateContext();
        var draft = await new PriceInventoryComposer(check).BuildAsync(seed.Tenant.Id, seed.Connection.Id, new() { VariantId = seed.Missed.Id }, CancellationToken.None);

        Assert.False(draft.Succeeded);
        Assert.Equal("NO_EXTERNAL_CHANGES", draft.Error!.Code);
        var bulk = await new PriceInventoryComposer(check).BuildAsync(seed.Tenant.Id, seed.Connection.Id, new(), CancellationToken.None);
        Assert.True(bulk.Succeeded);
        Assert.DoesNotContain(bulk.Value!.Lines, x => x.VariantId == seed.Missed.Id);
        Assert.Contains(bulk.Value.Lines, x => x.VariantId == seed.Seen.Id);
    }

    [PostgreSqlFact]
    public async Task A_not_found_code_is_asked_again_each_night_and_heals_when_the_marketplace_lists_it_again()
    {
        var seed = await Seed("TRENDYOL");
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Missed.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.NotFound).SetProperty(x => x.HealthChangedAt, DateTimeOffset.UtcNow.AddDays(-2)));
        var port = new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")], LookupAnswer = [Remote("Ürün", "869100000002")] };

        Assert.True((await Verify(seed, port)).Succeeded);
        Assert.True((await RunLookupJob(seed, port)).Succeeded);

        await using var check = fixture.CreateContext();
        var healed = await Link(check, seed.Connection.Id, seed.Missed.Id);
        Assert.Null(healed.HealthStatus);
        Assert.Equal(MarketplaceListingLookupOutcome.Found, healed.LastLookupOutcome);
    }

    // Sorun yaşam döngüsü stage 2 (2 Dec 2026): a twice-refused code (REJECTED) gets no bulk send, so it cannot heal by an
    // accepted one; the nightly lookup asks it like a NOT_FOUND code and heals it when the listing is there.
    [PostgreSqlFact]
    public async Task A_rejected_code_is_asked_again_each_night_and_heals_when_the_marketplace_lists_it()
    {
        var seed = await Seed("TRENDYOL");
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Missed.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.Rejected).SetProperty(x => x.HealthChangedAt, DateTimeOffset.UtcNow.AddDays(-2)));
        var port = new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")], LookupAnswer = [Remote("Ürün", "869100000002")] };

        Assert.True((await Verify(seed, port)).Succeeded);
        Assert.True((await RunLookupJob(seed, port)).Succeeded);

        await using var check = fixture.CreateContext();
        var healed = await Link(check, seed.Connection.Id, seed.Missed.Id);
        Assert.Null(healed.HealthStatus);
        Assert.Equal(MarketplaceListingLookupOutcome.Found, healed.LastLookupOutcome);
    }

    // The nightly re-ask only heals a REJECTED code: a "not held" answer leaves it REJECTED (no new notice, the owner's
    // "Görüldü" stays), and only the answer is recorded.
    [PostgreSqlFact]
    public async Task A_rejected_code_the_nightly_lookup_does_not_find_stays_rejected()
    {
        var seed = await Seed("TRENDYOL");
        var brokeAt = DateTimeOffset.UtcNow.AddDays(-2);
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Missed.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.Rejected).SetProperty(x => x.HealthChangedAt, brokeAt));
        var port = new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")] };

        Assert.True((await Verify(seed, port)).Succeeded);
        Assert.True((await RunLookupJob(seed, port)).Succeeded);

        await using var check = fixture.CreateContext();
        var link = await Link(check, seed.Connection.Id, seed.Missed.Id);
        Assert.Equal(MarketplaceVariantLinkHealth.Rejected, link.HealthStatus);
        Assert.Equal(MarketplaceListingLookupOutcome.NotFound, link.LastLookupOutcome);
        Assert.Equal(brokeAt.ToUnixTimeMilliseconds(), link.HealthChangedAt!.Value.ToUnixTimeMilliseconds());
        Assert.False(await check.OperationalIssues.AnyAsync(x => x.TenantId == seed.Tenant.Id && x.Code == "LISTING_NOT_FOUND"));
    }

    [PostgreSqlFact]
    public async Task A_ptt_avm_code_breaks_only_after_two_nights_of_not_held_answers()
    {
        var seed = await Seed("PTTAVM");
        await using (var db = fixture.CreateContext())
        {
            db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, ResourceType = ListingVerificationPolicy.StateCursorResource, OpaqueCursor = new ListingVerificationState(CompletedRuns: 2).ToJson(), Version = 1 });
            await db.SaveChangesAsync();
        }
        var port = new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")], Held = false };

        Assert.True((await Verify(seed, port)).Succeeded);
        Assert.True((await RunLookupJob(seed, port)).Succeeded);
        await using (var db = fixture.CreateContext())
        {
            var first = await Link(db, seed.Connection.Id, seed.Missed.Id);
            Assert.Equal(MarketplaceVariantLinkHealth.Suspect, first.HealthStatus);
            Assert.Equal(MarketplaceListingLookupOutcome.NotFound, first.LastLookupOutcome);
            // The next night.
            var night = DateTimeOffset.UtcNow.AddHours(-21);
            await db.MarketplaceVariantLinks.Where(x => x.Id == first.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastLookupAt, night).SetProperty(x => x.HealthChangedAt, night));
        }

        Assert.True((await Verify(seed, port)).Succeeded);
        Assert.True((await RunLookupJob(seed, port)).Succeeded);

        await using var check = fixture.CreateContext();
        Assert.Equal(MarketplaceVariantLinkHealth.NotFound, (await Link(check, seed.Connection.Id, seed.Missed.Id)).HealthStatus);
        Assert.True(await check.OperationalIssues.AnyAsync(x => x.TenantId == seed.Tenant.Id && x.Code == "LISTING_NOT_FOUND"));
    }

    [PostgreSqlFact]
    public async Task A_lookup_answer_older_than_a_later_sighting_does_not_break_the_code()
    {
        var seed = await Seed("TRENDYOL");
        var port = new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")] };
        Assert.True((await Verify(seed, port)).Succeeded);
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Missed.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSeenAt, DateTimeOffset.UtcNow.AddMinutes(5)));

        Assert.True((await RunLookupJob(seed, port)).Succeeded);

        await using var check = fixture.CreateContext();
        Assert.Equal(MarketplaceVariantLinkHealth.Suspect, (await Link(check, seed.Connection.Id, seed.Missed.Id)).HealthStatus);
        Assert.False(await check.OperationalIssues.AnyAsync(x => x.TenantId == seed.Tenant.Id && x.Code == "LISTING_NOT_FOUND"));
    }

    [PostgreSqlFact]
    public async Task A_refused_code_on_an_observing_connection_is_only_recorded()
    {
        var seed = await Seed("PAZARAMA");
        await using (var db = fixture.CreateContext())
            await Processor(db, new ScriptedProductPort()).QueueListingLookupsForRefusedCodes(seed.Tenant.Id, seed.Connection.Id, [seed.Missed.Id], CancellationToken.None);
        var port = new ScriptedProductPort();

        Assert.True((await RunLookupJob(seed, port)).Succeeded);

        await using var check = fixture.CreateContext();
        var job = await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.JobType == MarketplaceJobTypes.ListingLookup);
        Assert.Contains("\"ObserveOnly\":true", job.PayloadJson);
        var link = await Link(check, seed.Connection.Id, seed.Missed.Id);
        Assert.Null(link.HealthStatus);
        Assert.Equal(MarketplaceListingLookupOutcome.NotFound, link.LastLookupOutcome);
    }

    [PostgreSqlFact]
    public async Task A_shopify_import_gives_a_publication_placeholder_link_the_variant_id_it_reads()
    {
        var seed = await Seed("SHOPIFY");
        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Seen.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalId, "listing:LV-SEEN").SetProperty(x => x.ExternalSku, "LV-SEEN"));
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, ProductId = seed.Seen.ProductId, ExternalId = "P-869100000001", SyncStatus = "SYNCED", Version = 1 });
            await db.SaveChangesAsync();
        }
        var remote = new RemoteCatalogProduct("P-869100000001", null, "Ürün", "", null, null, null, null, [],
            [new RemoteCatalogVariant("44791234567890", "LV-SEEN", "869100000001", null, new Dictionary<string, string>(), false, 120m, 150m, 20m, 5m, "TRY", "{}")], "{}");
        var port = new ScriptedProductPort { Catalog = [remote] };

        await using (var db = fixture.CreateContext())
        {
            var result = await Processor(db, port).ProcessAsync(seed.Tenant.Id, seed.Connection.Id, MarketplaceJobTypes.ShopifyProductSync, "{\"full\":true,\"updateExistingProducts\":false}", "shopify-placeholder", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }

        await using var check = fixture.CreateContext();
        var link = await Link(check, seed.Connection.Id, seed.Seen.Id);
        Assert.Equal("44791234567890", link.ExternalId);
        Assert.False(await check.OperationalIssues.AnyAsync(x => x.TenantId == seed.Tenant.Id && x.Code == "PRODUCT_VARIANT_LINK_CONFLICT"));
    }

    [PostgreSqlFact]
    public async Task A_connection_is_queued_at_most_three_times_a_cycle_and_a_blocked_run_ends_the_cycle()
    {
        var seed = await Seed("TRENDYOL");
        var cycleStart = ListingVerificationPolicy.CycleStart(DateTimeOffset.UtcNow);
        async Task<(int Queued, bool Blocked)> Attempts()
        {
            await using var db = fixture.CreateContext();
            return await new ScheduledJobProducer(db, fixture.TimeProvider, new ConfigurationBuilder().Build()).ListingVerifyCycleAttemptsAsync(seed.Tenant.Id, seed.Connection.Id, cycleStart, CancellationToken.None);
        }
        async Task AddRun(JobStatus status, DateTimeOffset createdAt)
        {
            await using var db = fixture.CreateContext();
            var id = Guid.CreateVersion7();
            db.IntegrationJobs.Add(new IntegrationJob { Id = id, TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, JobType = MarketplaceJobTypes.ListingVerify, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"scheduled:listing-verify:{id:N}", EffectIdempotencyKey = $"lv:{id:N}", Status = status, AvailableAt = createdAt, CorrelationId = "lv", CreatedAt = createdAt, Version = 1 }.Stamped());
            await db.SaveChangesAsync();
        }

        await AddRun(JobStatus.Dead, cycleStart.AddMinutes(-30));
        await AddRun(JobStatus.Dead, cycleStart.AddMinutes(10));
        await AddRun(JobStatus.Dead, cycleStart.AddMinutes(80));
        var twoFailed = await Attempts();
        Assert.Equal((2, false), twoFailed);
        Assert.True(ListingVerificationPolicy.MayQueueAgain(twoFailed.Queued, twoFailed.Blocked));

        await AddRun(JobStatus.Dead, cycleStart.AddMinutes(150));
        var threeFailed = await Attempts();
        Assert.False(ListingVerificationPolicy.MayQueueAgain(threeFailed.Queued, threeFailed.Blocked));

        var blockedSeed = await Seed("TRENDYOL");
        await using (var db = fixture.CreateContext())
        {
            var id = Guid.CreateVersion7();
            db.IntegrationJobs.Add(new IntegrationJob { Id = id, TenantId = blockedSeed.Tenant.Id, ConnectionId = blockedSeed.Connection.Id, JobType = MarketplaceJobTypes.ListingVerify, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"scheduled:listing-verify:{id:N}", EffectIdempotencyKey = $"lv:{id:N}", Status = JobStatus.Blocked, AvailableAt = cycleStart.AddMinutes(5), CorrelationId = "lv", CreatedAt = cycleStart.AddMinutes(5), Version = 1 }.Stamped());
            await db.SaveChangesAsync();
            var blocked = await new ScheduledJobProducer(db, fixture.TimeProvider, new ConfigurationBuilder().Build()).ListingVerifyCycleAttemptsAsync(blockedSeed.Tenant.Id, blockedSeed.Connection.Id, cycleStart, CancellationToken.None);
            Assert.False(ListingVerificationPolicy.MayQueueAgain(blocked.Queued, blocked.Blocked));
        }
    }

    // K6 (2026-11-01): Pazarama's approval checks, waiting days for their next try, kept the nightly verification out of
    // the queue every night. It is queued now, and the lease still runs the two one at a time.
    [PostgreSqlFact]
    public async Task An_approval_check_waiting_for_its_next_try_lets_the_verification_queue_but_never_run_beside_it()
    {
        var seed = await Seed("PAZARAMA");
        var now = ListingVerificationPolicy.CycleStart(DateTimeOffset.UtcNow).AddMinutes(10);
        var approvalId = Guid.CreateVersion7();
        await using (var db = fixture.CreateContext())
        {
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, ResourceType = ListingVerificationPolicy.ResourceType, IntervalSeconds = ListingVerificationPolicy.DefaultIntervalSeconds, OverlapSeconds = 0, JitterSeconds = 0, Enabled = true, Version = 1 });
            db.IntegrationJobs.Add(new IntegrationJob { Id = approvalId, TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, JobType = MarketplaceJobTypes.ProductApprovalReconcile, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"product-approval:{approvalId:N}", EffectIdempotencyKey = $"pa:{approvalId:N}", Status = JobStatus.RetryScheduled, AttemptCount = 3, MaxAttempts = 50, AvailableAt = now.AddHours(2), CorrelationId = "pa", CreatedAt = now.AddDays(-3), Version = 1 }.Stamped());
            await db.SaveChangesAsync();
        }

        await using (var db = fixture.CreateStrictContext())
            await new ScheduledJobProducer(db, new FixedTimeProvider(now), new ConfigurationBuilder().Build()).EnqueueDueAsync(CancellationToken.None);

        await using var check = fixture.CreateContext();
        var verify = await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.ConnectionId == seed.Connection.Id && x.JobType == MarketplaceJobTypes.ListingVerify);
        Assert.Equal(now, (await check.ConnectionSyncPolicies.AsNoTracking().SingleAsync(x => x.ConnectionId == seed.Connection.Id && x.ResourceType == ListingVerificationPolicy.ResourceType)).LastScheduledAt);

        // Both due now: the verification runs, the approval check waits for the products lane.
        var due = DateTimeOffset.UtcNow.AddMinutes(-1);
        await check.IntegrationJobs.Where(x => x.Id == verify.Id || x.Id == approvalId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AvailableAt, due));
        var leases = JobLeases.For(check, fixture.TokenHasher, fixture.TimeProvider);
        Assert.Equal(verify.Id, (await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: verify.Id))?.Id);
        Assert.Null(await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: approvalId));
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [PostgreSqlFact]
    public async Task A_connection_outside_production_and_stage_is_refused_as_blocked()
    {
        var seed = await Seed("TRENDYOL");
        await using (var db = fixture.CreateContext())
            await db.PlatformConnections.Where(x => x.Id == seed.Connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Environment, "SANDBOX"));

        var result = await Verify(seed, new ScriptedProductPort { Catalog = [Remote("Ürün", "869100000001")] });

        Assert.Equal(JobCompletionKind.Blocked, result.Kind);
    }

    // Live 2026-11-02: Trendyol answered a 28-barcode create batch COMPLETED with 21 items 16 s after the send, and the
    // job stopped in manual review with an internal text and no per-variant rows. A short answer is a result still being
    // written: the job asks again; past the grace the listed item gets its outcome and the missing one stays unknown.
    [PostgreSqlFact]
    public async Task A_create_batch_result_missing_a_sent_barcode_waits_then_records_it_as_unknown()
    {
        var seed = await Seed("TRENDYOL");
        var productId = seed.Seen.ProductId;
        var profileId = Guid.CreateVersion7();
        var jobId = Guid.CreateVersion7();
        await using (var setup = fixture.CreateContext())
        {
            await setup.ProductVariants.Where(x => x.Id == seed.Missed.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ProductId, productId));
            setup.ChannelListingProfiles.Add(new ChannelListingProfile { Id = profileId, TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, ProductId = productId, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "BATCH_SUBMITTED" });
            foreach (var variant in new[] { seed.Seen, seed.Missed })
            {
                setup.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ProfileId = profileId, VariantId = variant.Id, ExternalSku = variant.Barcode, ExternalBarcode = variant.Barcode, DesiredStatus = "LIVE", ActualStatus = "BATCH_SUBMITTED" });
                setup.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = "BATCH_SUBMITTED", PayloadHash = "create-hash" });
            }
            await setup.SaveChangesAsync();
        }
        string Payload(DateTimeOffset submittedAt) => JsonSerializer.Serialize(new ProductPublicationJobPayload(jobId, productId, profileId, "POLL", "create-hash", "{\"items\":[]}", "batch-1", submittedAt));
        await using (var setup = fixture.CreateContext())
        {
            setup.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, JobType = MarketplaceJobTypes.ProductCreate, PayloadJson = Payload(DateTimeOffset.UtcNow.AddSeconds(-16)), PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"product-create:{seed.Connection.Id:N}:{productId:N}:x", EffectIdempotencyKey = $"pc:{jobId:N}", Status = JobStatus.Leased, AvailableAt = DateTimeOffset.UtcNow, CorrelationId = "pc", CreatedAt = DateTimeOffset.UtcNow, Version = 1 }.Stamped());
            await setup.SaveChangesAsync();
        }
        var port = new ScriptedProductPort { Operation = new RemoteOperationStatus("batch-1", "COMPLETED", [new RemoteOperationLine("869100000001", true, null, null, false)], ReportedItemCount: 2) };

        await using (var db = fixture.CreateContext())
        {
            var early = await Processor(db, port).ProcessAsync(seed.Tenant.Id, seed.Connection.Id, MarketplaceJobTypes.ProductCreate, Payload(DateTimeOffset.UtcNow.AddSeconds(-16)), "pc", CancellationToken.None, jobId);
            Assert.Equal(JobCompletionKind.Retry, early.Kind);
            Assert.Equal("PRODUCT_BATCH_PENDING", early.ErrorCode);
            Assert.True(JobWaitingPolicy.IsWaiting(early));
        }
        await using (var check = fixture.CreateContext())
        {
            Assert.Equal("BATCH_IN_PROGRESS", (await check.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.Id == profileId)).ActualStatus);
            Assert.False(await check.JobVariantResults.AnyAsync(x => x.JobId == jobId));
        }

        await using (var db = fixture.CreateContext())
        {
            var settled = await Processor(db, port).ProcessAsync(seed.Tenant.Id, seed.Connection.Id, MarketplaceJobTypes.ProductCreate, Payload(DateTimeOffset.UtcNow - ProductBatchResultPolicy.IncompleteGrace - TimeSpan.FromMinutes(1)), "pc", CancellationToken.None, jobId);
            Assert.Equal(JobCompletionKind.Succeeded, settled.Kind);
            Assert.Equal(ProductBatchResultPolicy.IncompleteResultCode, settled.ErrorCode);
        }
        await using var after = fixture.CreateContext();
        Assert.Equal("APPROVAL_PENDING", (await after.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.Id == profileId)).ActualStatus);
        var listings = await after.ChannelListingVariants.AsNoTracking().Where(x => x.ProfileId == profileId).ToDictionaryAsync(x => x.VariantId);
        Assert.Equal("CREATE_ACCEPTED", listings[seed.Seen.Id].ActualStatus);
        Assert.Equal(ProductBatchResultPolicy.ResultUnknownStatus, listings[seed.Missed.Id].ActualStatus);
        var rows = await after.JobVariantResults.AsNoTracking().Where(x => x.JobId == jobId).ToDictionaryAsync(x => x.VariantId!.Value);
        Assert.Equal(JobVariantResultPolicy.Sent, rows[seed.Seen.Id].Status);
        Assert.Equal(JobVariantResultPolicy.Pending, rows[seed.Missed.Id].Status);
        Assert.Equal(ProductBatchResultPolicy.MissingReason("Trendyol"), rows[seed.Missed.Id].Reason);
        Assert.True(await after.IntegrationJobs.AnyAsync(x => x.TenantId == seed.Tenant.Id && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile));
    }

    // Pazarama accepted a 6-size create without ids; 1 size opened, 5 never did and all 6 were shown as awaiting approval.
    // An answer without ids now leaves every size unknown; the approval check keeps a size it does not find unknown (not
    // "Onay Bekliyor") and sends it to review once it has not been found for 24 hours.
    [PostgreSqlFact]
    public async Task A_Pazarama_create_without_ids_stays_unknown_and_a_size_never_found_goes_to_review_after_a_day()
    {
        var seed = await Seed("PAZARAMA");
        var productId = seed.Seen.ProductId;
        var profileId = Guid.CreateVersion7();
        var jobId = Guid.CreateVersion7();
        await using (var setup = fixture.CreateContext())
        {
            await setup.ProductVariants.Where(x => x.Id == seed.Missed.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ProductId, productId));
            setup.ChannelListingProfiles.Add(new ChannelListingProfile { Id = profileId, TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, ProductId = productId, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "BATCH_SUBMITTED" });
            foreach (var variant in new[] { seed.Seen, seed.Missed })
            {
                setup.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ProfileId = profileId, VariantId = variant.Id, ExternalSku = variant.Barcode, ExternalBarcode = variant.Barcode, DesiredStatus = "LIVE", ActualStatus = "BATCH_SUBMITTED" });
                setup.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = "BATCH_SUBMITTED", PayloadHash = "create-hash" });
            }
            await setup.SaveChangesAsync();
        }
        var operationId = PazaramaOperationId.Unconfirmed(["869100000001", "869100000002"]);
        var createPayload = JsonSerializer.Serialize(new ProductPublicationJobPayload(jobId, productId, profileId, "POLL", "create-hash", "{\"products\":[]}", operationId, DateTimeOffset.UtcNow.AddSeconds(-5)));
        await using (var setup = fixture.CreateContext())
        {
            setup.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, JobType = MarketplaceJobTypes.ProductCreate, PayloadJson = createPayload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"product-create:{seed.Connection.Id:N}:{productId:N}:u", EffectIdempotencyKey = $"pc:{jobId:N}", Status = JobStatus.Leased, AvailableAt = DateTimeOffset.UtcNow, CorrelationId = "pc", CreatedAt = DateTimeOffset.UtcNow, Version = 1 }.Stamped());
            await setup.SaveChangesAsync();
        }
        var port = new ScriptedProductPort
        {
            Operation = new RemoteOperationStatus(operationId, "COMPLETED", [], UnlistedLinesUnconfirmed: true),
            Publication = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["869100000001"] = "PENDING_APPROVAL", ["869100000002"] = "NOT_FOUND" }
        };

        await using (var db = fixture.CreateContext())
        {
            var created = await Processor(db, port).ProcessAsync(seed.Tenant.Id, seed.Connection.Id, MarketplaceJobTypes.ProductCreate, createPayload, "pc", CancellationToken.None, jobId);
            Assert.Equal(JobCompletionKind.Succeeded, created.Kind);
            Assert.Equal(ProductBatchResultPolicy.IncompleteResultCode, created.ErrorCode);
        }
        Guid approvalJobId;
        await using (var check = fixture.CreateContext())
        {
            var listings = await check.ChannelListingVariants.AsNoTracking().Where(x => x.ProfileId == profileId).ToListAsync();
            Assert.All(listings, listing => Assert.Equal(ProductBatchResultPolicy.ResultUnknownStatus, listing.ActualStatus));
            approvalJobId = (await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile)).Id;
        }

        string ApprovalPayload(TimeSpan checkAge) => JsonSerializer.Serialize(new ProductApprovalReconciliationJobPayload(approvalJobId, productId, profileId, "create-hash", DateTimeOffset.UtcNow - checkAge, DateTimeOffset.UtcNow.AddDays(6), operationId));
        await using (var db = fixture.CreateContext())
        {
            var early = await Processor(db, port).ProcessAsync(seed.Tenant.Id, seed.Connection.Id, MarketplaceJobTypes.ProductApprovalReconcile, ApprovalPayload(TimeSpan.FromHours(2)), "pa", CancellationToken.None, approvalJobId);
            Assert.Equal(JobCompletionKind.Retry, early.Kind);
            Assert.Equal("PRODUCT_APPROVAL_PENDING", early.ErrorCode);
        }
        await using (var check = fixture.CreateContext())
        {
            var listings = await check.ChannelListingVariants.AsNoTracking().Where(x => x.ProfileId == profileId).ToDictionaryAsync(x => x.VariantId);
            Assert.Equal("APPROVAL_PENDING", listings[seed.Seen.Id].ActualStatus);
            Assert.Equal(ProductBatchResultPolicy.ResultUnknownStatus, listings[seed.Missed.Id].ActualStatus);
            Assert.Equal("APPROVAL_PENDING", (await check.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.Id == profileId)).ActualStatus);
        }

        await using (var db = fixture.CreateContext())
        {
            var late = await Processor(db, port).ProcessAsync(seed.Tenant.Id, seed.Connection.Id, MarketplaceJobTypes.ProductApprovalReconcile, ApprovalPayload(TimeSpan.FromHours(25)), "pa", CancellationToken.None, approvalJobId);
            // The size never found goes to review; the check keeps following its sibling still awaiting approval.
            Assert.Equal(JobCompletionKind.Retry, late.Kind);
            Assert.Equal("PRODUCT_APPROVAL_PENDING", late.ErrorCode);
        }
        // A later check leaves the missing size in review instead of reading it as awaiting approval again.
        await using (var db = fixture.CreateContext())
            Assert.Equal(JobCompletionKind.Retry, (await Processor(db, port).ProcessAsync(seed.Tenant.Id, seed.Connection.Id, MarketplaceJobTypes.ProductApprovalReconcile, ApprovalPayload(TimeSpan.FromHours(26)), "pa", CancellationToken.None, approvalJobId)).Kind);
        await using var after = fixture.CreateContext();
        var settled = await after.ChannelListingVariants.AsNoTracking().Where(x => x.ProfileId == profileId).ToDictionaryAsync(x => x.VariantId);
        Assert.Equal("APPROVAL_PENDING", settled[seed.Seen.Id].ActualStatus);
        Assert.Equal("MANUAL_REVIEW", settled[seed.Missed.Id].ActualStatus);
        Assert.Equal(ProductApprovalReconciliationPolicy.UnconfirmedNotFoundCode, settled[seed.Missed.Id].RejectionCode);
        Assert.Equal("MANUAL_REVIEW", (await after.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.Id == profileId)).ActualStatus);
    }

    private sealed record Seeded(Tenant Tenant, PlatformConnection Connection, ProductVariant Seen, ProductVariant Missed);

    // A connection with two linked variants of two products: one the catalog lists (…001), one it does not (…002).
    private async Task<Seeded> Seed(string platform, bool missedArchived = false)
    {
        var tenant = NewTenant($"listing-verify-{platform.ToLowerInvariant()}");
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platform,
            Environment = "PRODUCTION",
            DisplayName = $"{platform} doğrulama",
            ExternalStoreId = $"store-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            ApiVersion = "V1",
            SettingsJson = "{\"ExternalWritesEnabled\":true}"
        };
        var seen = NewVariant(tenant, "LV-SEEN", "869100000001");
        var missed = NewVariant(tenant, "LV-MISSED", "869100000002");
        if (missedArchived) missed.Product.Status = ProductStatus.Archived;
        seen.Product.Title = "Panel Başlığı";
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Products.AddRange(seen.Product, missed.Product);
        db.ProductVariants.AddRange(seen.Variant, missed.Variant);
        foreach (var variant in new[] { seen.Variant, missed.Variant })
        {
            db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 5m, Available = 5m });
            db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ListPrice = 150m, SalePrice = 120m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE" });
            db.MarketplaceVariantLinks.Add(NewLink(tenant, connection, variant, variant.Barcode!));
        }
        await db.SaveChangesAsync();
        return new(tenant, connection, seen.Variant, missed.Variant);
    }

    private static MarketplaceVariantLink NewLink(Tenant tenant, PlatformConnection connection, ProductVariant variant, string code) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        ConnectionId = connection.Id,
        VariantId = variant.Id,
        ExternalId = code,
        ExternalBarcode = code,
        ExternalSku = code,
        Version = 1
    };

    private async Task<JobExecutionResult> Verify(Seeded seed, ScriptedProductPort port)
    {
        await using var db = fixture.CreateContext();
        var jobId = Guid.CreateVersion7();
        return await Processor(db, port).ProcessAsync(seed.Tenant.Id, seed.Connection.Id, MarketplaceJobTypes.ListingVerify, JsonSerializer.Serialize(new { connectionId = seed.Connection.Id }), $"verify-{jobId:N}", CancellationToken.None, jobId);
    }

    private async Task<JobExecutionResult> RunLookupJob(Seeded seed, ScriptedProductPort port)
    {
        await using var db = fixture.CreateContext();
        var job = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id && x.JobType == MarketplaceJobTypes.ListingLookup && x.Status == JobStatus.Pending).OrderByDescending(x => x.CreatedAt).FirstAsync();
        var result = await Processor(db, port).ProcessAsync(seed.Tenant.Id, seed.Connection.Id, job.JobType, job.PayloadJson, job.CorrelationId, CancellationToken.None, job.Id);
        lastFallbacks = db.ReaddressedOfferMarksFallbacks;
        await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
        return result;
    }

    // The saves of the last lookup job that settled a re-addressed link themselves (AppDbContext.ReaddressedOfferMarksFallbacks).
    private int lastFallbacks;

    private MarketplaceJobProcessor Processor(AppDbContext db, ScriptedProductPort port) =>
        new(db, null!, null!, port, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build(), fixture.TimeProvider);

    private static Task<MarketplaceVariantLink> Link(AppDbContext db, Guid connectionId, Guid variantId) =>
        db.MarketplaceVariantLinks.AsNoTracking().SingleAsync(x => x.ConnectionId == connectionId && x.VariantId == variantId);

    private static RemoteCatalogProduct Remote(string title, string barcode, decimal salePrice = 120m) =>
        new($"P-{barcode}", $"M-{barcode}", title, "Pazaryeri açıklaması", null, null, null, null, [],
            [new RemoteCatalogVariant(barcode, barcode, barcode, $"M-{barcode}", new Dictionary<string, string>(), false, salePrice, salePrice, 20m, 77m, "TRY", "{}")], "{}");

    private static Tenant NewTenant(string code)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, Version = 1 };
        CreatedTenants.Add(tenant.Id);
        return tenant;
    }

    private static (Product Product, ProductVariant Variant) NewVariant(Tenant tenant, string sku, string barcode)
    {
        var now = DateTimeOffset.UtcNow;
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"Ürün {sku}", Description = "Doğrulama testi", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku.ToUpperInvariant(), Barcode = barcode, BarcodeNormalized = barcode, OptionSignature = sku, CreatedAt = now, UpdatedAt = now };
        return (product, variant);
    }

    // The marketplace: a whole-catalog read (no code filter) answers Catalog; a filtered lookup answers LookupAnswer or
    // LookupError; a price/stock poll answers Operation.
    private sealed class ScriptedProductPort : IProductPort, IListingCodeCheckPort
    {
        // PTT AVM's BarkodKontrol answer: true held, false not held (nil), null unclear.
        public bool? Held { get; init; }

        public Task<AdapterResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>> ProductsHoldingAsync(AdapterContext context, IReadOnlyList<string> barcodes, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>.Success(new Dictionary<string, IReadOnlyList<string>>()));
        public Task<AdapterResult<bool?>> HoldsCodeAsync(AdapterContext context, string code, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<bool?>.Success(Held));

        public IReadOnlyList<RemoteCatalogProduct> Catalog { get; init; } = [];
        public IReadOnlyList<RemoteCatalogProduct> LookupAnswer { get; init; } = [];
        // What the archived list answers a filtered lookup (Trendyol status=archived).
        public IReadOnlyList<RemoteCatalogProduct> ArchivedAnswer { get; init; } = [];
        public AdapterError? LookupError { get; init; }
        public RemoteOperationStatus? Operation { get; init; }
        // The approval check's answer per barcode (GetPublicationStatusAsync).
        public IReadOnlyDictionary<string, string> Publication { get; init; } = new Dictionary<string, string>();
        // The answer to one filtered lookup (the n-th, from 1); null: the standing answer.
        public Func<ProductReadFilter, int, AdapterResult<AdapterPageResult<RemoteCatalogProduct>>?>? Script { get; init; }
        public List<ProductReadFilter> LookupFilters { get; } = [];
        public List<int> ScanLimits { get; } = [];

        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(filter.Barcode) && string.IsNullOrWhiteSpace(filter.ProductMainId) && string.IsNullOrWhiteSpace(filter.Sku))
            {
                ScanLimits.Add(page.Limit);
                return Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(Catalog, null, false, Catalog.Count)));
            }
            lock (LookupFilters) LookupFilters.Add(filter);
            if (Script?.Invoke(filter, LookupFilters.Count) is { } scripted) return Task.FromResult(scripted);
            return Task.FromResult(LookupError is { } error
                ? AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Failure(error)
                : AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(filter.ArchivedOnly ? ArchivedAnswer : LookupAnswer, null, false, (filter.ArchivedOnly ? ArchivedAnswer : LookupAnswer).Count)));
        }

        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<RemoteOperationStatus>.Success(Operation!));

        public Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) =>
            Publication.TryGetValue(barcode, out var status)
                ? Task.FromResult(AdapterResult<RemotePublicationStatus>.Success(new RemotePublicationStatus(barcode, status, null, null, null, "{}")))
                : throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
