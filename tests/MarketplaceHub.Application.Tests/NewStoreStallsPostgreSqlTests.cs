using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// NewStoreStalls: a new store that stays half set up is told once its step is overdue, one that is on its way or that its owner stopped is not.
// Time passes by the now that is asked with. Invented stores only.
[Collection("postgres-integration")]
public sealed class NewStoreStallsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private readonly DateTimeOffset start = DateTimeOffset.UtcNow;

    // state; hours after connecting; the step that is told, null: nothing.
    [PostgreSqlTheory]
    [InlineData("NOT_OPEN", 1, null)]
    [InlineData("NOT_OPEN", 3, NewStoreSetupSteps.Opening)]
    [InlineData("SWITCHED_OFF", 3, null)]
    [InlineData("READING", 3, null)]
    [InlineData("READING", 5, NewStoreSetupSteps.Reads)]
    [InlineData("READ_FAILED", 1, NewStoreSetupSteps.Reads)]
    [InlineData("READ_AGAIN", 5, null)]
    [InlineData("NO_PRODUCTS", 23, null)]
    [InlineData("NO_PRODUCTS", 25, NewStoreSetupSteps.Products)]
    [InlineData("NO_PRODUCTS", 15 * 24, null)]
    [InlineData("OWNER_LOOKS", 1, null)]
    [InlineData("OWNER_STARTS", 1, NewStoreSetupSteps.Approval)]
    [InlineData("STARTING", 1, null)]
    [InlineData("STARTING", 3, NewStoreSetupSteps.FirstSend)]
    [InlineData("SEND_OFF", 30, null)]
    [InlineData("NO_WEBHOOK", 1, null)]
    [InlineData("NO_WEBHOOK", 3, NewStoreSetupSteps.Webhook)]
    [InlineData("SET_UP", 30, null)]
    public async Task A_store_is_told_once_its_step_is_overdue(string state, int hours, string? step)
    {
        await using var db = fixture.CreateContext();
        var store = AddStore(db, AddTenant(db), "TRENDYOL", writes: false);
        AddRead(db, store, 1, "orders", state switch { "READING" => JobStatus.Leased, "READ_FAILED" or "READ_AGAIN" => JobStatus.Dead, _ => JobStatus.Succeeded }, start);
        if (state == "READ_AGAIN") AddRead(db, store, 2, "orders", JobStatus.Succeeded, start.AddMinutes(5));
        if (state is "NOT_OPEN" or "SWITCHED_OFF") (store.Status, store.OpeningState) = (state == "NOT_OPEN" ? ConnectionStatus.Draft : ConnectionStatus.Disabled, state == "NOT_OPEN" ? ConnectionOpeningStates.New : null);
        (store.FirstSendState, store.FirstSendAt) = state switch
        {
            "NO_PRODUCTS" => (FirstSendStates.Products, null),
            "OWNER_LOOKS" => (FirstSendStates.Scheduled, start.AddHours(1)),
            "OWNER_STARTS" => (FirstSendStates.Scheduled, null),
            "STARTING" => (FirstSendStates.Starting, start),
            "SEND_OFF" => (FirstSendStates.Off, null),
            _ => ((string?)null, (DateTimeOffset?)null)
        };
        if (state == "NO_WEBHOOK") await WebhookPendingNotes.StageAsync(db, store.TenantId, InstantNotificationService.ResumePendingKey(store.Id), "WEBHOOK_RESUME_PENDING", "Bildirim bekliyor", start, CancellationToken.None);
        await db.SaveChangesAsync();

        Assert.Equal(step is null ? [] : [step], (await FindAsync(store, hours)).Select(stall => stall.Step));
    }

    // Writes on: a linked variant that could have an offer and has none, and an offer no send ever confirmed. Where the nightly check sends only
    // the differences an equal offer stays unsent for good, and with the writes off nothing is expected to go.
    [PostgreSqlTheory]
    [InlineData(true, "FULL", 2, 0, 0)]
    [InlineData(true, "FULL", 4, 1, 0)]
    [InlineData(true, "FULL", 27, 1, 1)]
    [InlineData(true, "DIFF", 27, 1, 0)]
    [InlineData(false, "FULL", 27, 0, 0)]
    public async Task Variants_without_an_offer_and_offers_never_sent_are_counted(bool writes, string mode, int hours, int withoutOffer, int unsent)
    {
        await using var db = fixture.CreateContext();
        var tenant = AddTenant(db);
        var store = AddStore(db, tenant, "N11", writes);
        // Connected long ago: these two are asked for as long as the store sends.
        store.ConnectedAt = start.AddDays(-90);
        AddVariant(db, store, "TEKLIFSIZ", 200m, offer: null);
        // It cannot have one: no panel price.
        AddVariant(db, store, "FIYATSIZ", null, offer: null);
        AddVariant(db, store, "GITMEYEN", 200m, offer: false);
        AddVariant(db, store, "GIDEN", 200m, offer: true);
        db.FullStockReconcileSchedules.Add(new FullStockReconcileSchedule { Id = Guid.CreateVersion7(), TenantId = tenant, ConnectionId = store.Id, Frequency = FullStockReconcilePolicy.Daily, Hour = 1, Minute = 25, DayOfWeek = 1, Mode = mode, UpdatedAt = start });
        await db.SaveChangesAsync();

        var stalls = await FindAsync(store, hours);
        Assert.Equal((withoutOffer, unsent), (stalls.Where(x => x.Step == NewStoreSetupSteps.Offers).Sum(x => x.Count), stalls.Where(x => x.Step == NewStoreSetupSteps.Unsent).Sum(x => x.Count)));
        Assert.DoesNotContain(stalls, x => x.Step is not (NewStoreSetupSteps.Offers or NewStoreSetupSteps.Unsent));
    }

    [Fact]
    public void A_notice_names_the_firm_the_marketplace_and_the_step_and_comes_once_a_week()
    {
        var (store, now) = (Guid.CreateVersion7(), new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));
        string[] steps = [NewStoreSetupSteps.Opening, NewStoreSetupSteps.Reads, NewStoreSetupSteps.Products, NewStoreSetupSteps.Offers, NewStoreSetupSteps.Approval, NewStoreSetupSteps.FirstSend, NewStoreSetupSteps.Unsent, NewStoreSetupSteps.Webhook];
        var messages = steps.Select(step => InstallationRoomPolicy.SetupMessage("Deneme Firma", "Trendyol", step, 1_250)).ToArray();
        Assert.Equal(steps.Length, messages.Distinct().Count());
        Assert.All(messages, message => Assert.StartsWith("Deneme Firma firmasının Trendyol mağazasında ", message, StringComparison.Ordinal));
        Assert.Contains("1.250 varyant", messages[3], StringComparison.Ordinal);
        Assert.Equal(InstallationRoomPolicy.SetupClientKey(store, steps[0], now), InstallationRoomPolicy.SetupClientKey(store, steps[0], now.AddHours(6)));
        Assert.NotEqual(InstallationRoomPolicy.SetupClientKey(store, steps[0], now), InstallationRoomPolicy.SetupClientKey(store, steps[0], now.AddDays(7)));
        Assert.True(InstallationRoomPolicy.IsFirmKey(InstallationRoomPolicy.SetupClientKey(store, steps[0], now)));
    }

    private async Task<IReadOnlyList<NewStoreStalls.Stall>> FindAsync(PlatformConnection store, int hours)
    {
        await using var read = fixture.CreateContext();
        return await NewStoreStalls.FindAsync(read, store.TenantId, start.AddHours(hours).AddMinutes(1), CancellationToken.None);
    }

    private Guid AddTenant(AppDbContext db)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"stall-{Guid.NewGuid():N}", DisplayName = "stall", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = start, UpdatedAt = start, Version = 1 };
        db.Tenants.Add(tenant);
        return tenant.Id;
    }

    private PlatformConnection AddStore(AppDbContext db, Guid tenant, string platform, bool writes)
    {
        var store = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platform,
            Environment = "PRODUCTION",
            DisplayName = "Yarım mağaza",
            ExternalStoreId = $"st{Guid.NewGuid():N}"[..14],
            Status = ConnectionStatus.Active,
            ApiVersion = "V2",
            SettingsJson = writes ? """{"ExternalWritesEnabled":true}""" : "{}",
            ConnectedAt = start
        };
        db.PlatformConnections.Add(store);
        foreach (var write in new[] { MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock })
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant, ConnectionId = store.Id, ResourceType = write, IntervalSeconds = 0, Enabled = writes, Version = 1 });
        return store;
    }

    private static void AddRead(AppDbContext db, PlatformConnection store, int version, string step, JobStatus status, DateTimeOffset at)
    {
        var job = IntegrationJobFactory.New(new IntegrationJobRequest(store.TenantId, store.Id, MarketplaceJobTypes.ForPlatform(store.PlatformCode, MarketplaceJobTypes.OrderRecoverySync), "{}",
            $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{store.Id:N}:{version}:{step}", "stall-test", at));
        (job.Status, job.CreatedAt) = (status, at);
        db.IntegrationJobs.Add(job);
    }

    // offer: null, none; false, opened and never sent; true, sent.
    private void AddVariant(AppDbContext db, PlatformConnection store, string code, decimal? price, bool? offer)
    {
        var barcode = $"869{Guid.NewGuid().ToString("N")[..10]}";
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = store.TenantId, Title = code, Description = "Yarım mağaza testi", Status = ProductStatus.Active, VatRate = 20m, CreatedAt = start, UpdatedAt = start };
        var variant = new ProductVariant
        {
            Id = Guid.CreateVersion7(),
            TenantId = store.TenantId,
            ProductId = product.Id,
            Sku = code,
            SkuNormalized = code,
            Barcode = barcode,
            BarcodeNormalized = barcode.ToUpperInvariant(),
            OptionSignature = code,
            Status = ProductStatus.Active,
            DefaultSalePrice = price,
            DefaultListPrice = price,
            CreatedAt = start,
            UpdatedAt = start
        };
        db.Products.Add(product);
        db.ProductVariants.Add(variant);
        db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = store.TenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 7m, Available = 7m, ProjectionVersion = 5, Version = 1 });
        db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ConnectionId = store.Id, VariantId = variant.Id, ExternalId = barcode, ExternalBarcode = barcode, ExternalSku = code, Version = 1 });
        if (offer is { } sent)
            db.ChannelOffers.Add(new ChannelOffer
            {
                Id = Guid.CreateVersion7(),
                TenantId = store.TenantId,
                ConnectionId = store.Id,
                VariantId = variant.Id,
                ListPrice = price!.Value,
                SalePrice = price.Value,
                Currency = "TRY",
                VatRate = 20m,
                VatInclusion = "INCLUDED",
                RoundingMode = "HALF_EVEN",
                Status = "ACTIVE",
                FollowsPanelPrice = true,
                PriceVersion = 1,
                Version = 1,
                LastSentAt = sent ? start : null
            });
    }
}
