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
    [InlineData("NEVER_OPENED_AND_OFF", 3, null)]
    [InlineData("READING", 3, null)]
    [InlineData("READING", 5, NewStoreSetupSteps.Reads)]
    [InlineData("READ_FAILED", 1, NewStoreSetupSteps.Reads)]
    [InlineData("READ_AGAIN", 5, null)]
    [InlineData("READ_BY_HAND", 5, null)]
    [InlineData("A_CATEGORY_FAILED", 5, null)]
    [InlineData("NO_PRODUCTS", 23, null)]
    [InlineData("NO_PRODUCTS", 25, NewStoreSetupSteps.Products)]
    // Sending that waits is told for as long as it waits, a setup that was never finished for two weeks.
    [InlineData("NO_PRODUCTS", 15 * 24, NewStoreSetupSteps.Products)]
    [InlineData("READ_FAILED", 15 * 24, null)]
    [InlineData("PRODUCTS_AGAIN", 25, null)]
    // Its day counts from when the store began to wait again.
    [InlineData("LONG_PRODUCT_READ_OVER", 25, null)]
    [InlineData("SENDING_ON_AGAIN", 25, null)]
    [InlineData("SENDING_ON_AGAIN", 49, NewStoreSetupSteps.Products)]
    [InlineData("OPEN_AGAIN", 25, null)]
    [InlineData("OPEN_AGAIN", 49, NewStoreSetupSteps.Products)]
    [InlineData("OWNER_LOOKS", 1, null)]
    [InlineData("OWNER_STARTS", 1, NewStoreSetupSteps.Approval)]
    [InlineData("STARTING", 1, null)]
    [InlineData("STARTING", 3, NewStoreSetupSteps.FirstSend)]
    [InlineData("SEND_OFF", 30, null)]
    [InlineData("NO_WEBHOOK", 1, null)]
    [InlineData("NO_WEBHOOK", 3, NewStoreSetupSteps.Webhook)]
    [InlineData("NO_WEBHOOK_WRITES_OFF", 3, null)]
    [InlineData("SET_UP", 30, null)]
    public async Task A_store_is_told_once_its_step_is_overdue(string state, int hours, string? step)
    {
        await using var db = fixture.CreateContext();
        var store = AddStore(db, AddTenant(db), "TRENDYOL", writes: state != "NO_WEBHOOK_WRITES_OFF");
        AddRead(db, store, "1:orders", state switch { "READING" => JobStatus.Leased, "READ_FAILED" or "READ_AGAIN" or "READ_BY_HAND" => JobStatus.Dead, _ => JobStatus.Succeeded }, start);
        AddRead(db, store, "1:categories", JobStatus.Succeeded, start);
        if (state == "READ_AGAIN") AddRead(db, store, "2:orders", JobStatus.Succeeded, start.AddMinutes(5));
        if (state == "READ_BY_HAND") AddRead(db, store, "1:orders", JobStatus.Succeeded, start.AddMinutes(5), byHand: true);
        // Queued by the category list after itself, not a first read.
        if (state == "A_CATEGORY_FAILED") AddRead(db, store, "1:categories:attributes:42", JobStatus.Dead, start);
        if (state == "PRODUCTS_AGAIN") AddJob(db, store, MarketplaceJobTypes.ProductSync, "products-again", JobStatus.Leased, start.AddHours(24));
        if (state == "LONG_PRODUCT_READ_OVER") AddJob(db, store, MarketplaceJobTypes.ProductSync, "products-long", JobStatus.Succeeded, start.AddHours(20), start.AddHours(25));
        if (state == "OPEN_AGAIN") AddRead(db, store, "2:orders", JobStatus.Succeeded, start.AddHours(24));
        if (state == "SENDING_ON_AGAIN") db.AuditLogs.Add(new AuditLog { TenantId = store.TenantId, Action = ConnectionSyncPolicies.WriteSwitchedAuditAction, TargetType = "PlatformConnection", TargetId = store.Id.ToString("D"), Reason = "açıldı", CorrelationId = "stall-test", CreatedAt = start.AddHours(24) });
        (store.Status, store.OpeningState) = state switch
        {
            "NOT_OPEN" => (ConnectionStatus.Draft, ConnectionOpeningStates.New),
            "SWITCHED_OFF" => (ConnectionStatus.Disabled, null),
            "NEVER_OPENED_AND_OFF" => (ConnectionStatus.Disabled, ConnectionOpeningStates.New),
            _ => (ConnectionStatus.Active, (string?)null)
        };
        (store.FirstSendState, store.FirstSendAt) = state switch
        {
            "NO_PRODUCTS" or "PRODUCTS_AGAIN" or "LONG_PRODUCT_READ_OVER" or "SENDING_ON_AGAIN" => (FirstSendStates.Products, null),
            "OPEN_AGAIN" => (FirstSendStates.Orders, null),
            "OWNER_LOOKS" => (FirstSendStates.Scheduled, start.AddHours(1)),
            "OWNER_STARTS" => (FirstSendStates.Scheduled, null),
            "STARTING" => (FirstSendStates.Starting, start),
            "SEND_OFF" => (FirstSendStates.Off, null),
            _ => ((string?)null, (DateTimeOffset?)null)
        };
        if (state.StartsWith("NO_WEBHOOK", StringComparison.Ordinal)) await WebhookPendingNotes.StageAsync(db, store.TenantId, InstantNotificationService.ResumePendingKey(store.Id), "WEBHOOK_RESUME_PENDING", "Bildirim bekliyor", start, CancellationToken.None);
        await db.SaveChangesAsync();

        Assert.Equal(step is null ? [] : [step], (await FindAsync(store, hours)).Select(stall => stall.Step));
    }

    // Writes on: a linked variant that could have an offer and has none, and an offer no send ever confirmed. Where the nightly check sends only
    // the differences an equal offer stays unsent for good, a weekly one has not come yet, switching the sending on forgets what went before it,
    // and with the writes off nothing is expected to go.
    [PostgreSqlTheory]
    [InlineData("SENDS", 2, 0, 0)]
    [InlineData("SENDS", 4, 1, 0)]
    [InlineData("SENDS", 27, 1, 1)]
    [InlineData("SENDS_DIFFERENCES", 27, 1, 0)]
    [InlineData("SENDS_WEEKLY", 27, 1, 0)]
    [InlineData("SWITCHED_ON_LATER", 27, 1, 0)]
    [InlineData("PRICE_TYPED_LATER", 27, 0, 1)]
    [InlineData("TOLD", 27, 1, 0)]
    [InlineData("OFF", 27, 0, 0)]
    public async Task Variants_without_an_offer_and_offers_never_sent_are_counted(string state, int hours, int withoutOffer, int unsent)
    {
        await using var db = fixture.CreateContext();
        var tenant = AddTenant(db);
        var store = AddStore(db, tenant, "N11", state != "OFF", state == "SWITCHED_ON_LATER" ? start.AddHours(20) : start);
        // Connected long ago: these two are asked for as long as the store sends.
        store.ConnectedAt = start.AddDays(-90);
        AddVariant(db, store, "TEKLIFSIZ", 200m, offer: null, state == "PRICE_TYPED_LATER" ? start.AddHours(26) : start);
        // It cannot have one: no panel price.
        AddVariant(db, store, "FIYATSIZ", null, offer: null);
        AddVariant(db, store, "GITMEYEN", 200m, offer: false);
        AddVariant(db, store, "GIDEN", 200m, offer: true);
        db.FullStockReconcileSchedules.Add(new FullStockReconcileSchedule { Id = Guid.CreateVersion7(), TenantId = tenant, ConnectionId = store.Id, Frequency = state == "SENDS_WEEKLY" ? FullStockReconcilePolicy.Weekly : FullStockReconcilePolicy.Daily, Hour = 1, Minute = 25, DayOfWeek = 1, Mode = state == "SENDS_DIFFERENCES" ? "DIFF" : "FULL", UpdatedAt = start });
        await db.SaveChangesAsync();

        var stalls = await FindAsync(store, hours, state == "TOLD" ? [store.Id] : []);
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

    private async Task<IReadOnlyList<NewStoreStalls.Stall>> FindAsync(PlatformConnection store, int hours, params Guid[] told)
    {
        await using var read = fixture.CreateContext();
        var now = start.AddHours(hours).AddMinutes(1);
        return [.. await NewStoreStalls.FindAsync(read, store.TenantId, now, CancellationToken.None), .. await NewStoreStalls.FindUnsentAsync(read, store.TenantId, now, told.ToHashSet(), CancellationToken.None)];
    }

    private Guid AddTenant(AppDbContext db)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"stall-{Guid.NewGuid():N}", DisplayName = "stall", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = start, UpdatedAt = start, Version = 1 };
        db.Tenants.Add(tenant);
        return tenant.Id;
    }

    private PlatformConnection AddStore(AppDbContext db, Guid tenant, string platform, bool writes, DateTimeOffset? on = null)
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
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant, ConnectionId = store.Id, ResourceType = write, IntervalSeconds = 0, Enabled = writes, EnabledAt = writes ? on ?? start : null, Version = 1 });
        return store;
    }

    private static void AddRead(AppDbContext db, PlatformConnection store, string key, JobStatus status, DateTimeOffset at, bool byHand = false) =>
        AddJob(db, store, MarketplaceJobTypes.ForPlatform(store.PlatformCode, key.Contains("orders", StringComparison.Ordinal) ? MarketplaceJobTypes.OrderRecoverySync : MarketplaceJobTypes.ReferenceSync),
            (byHand ? ManualReadWait.InitialSyncPrefix(store.Id) : $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{store.Id:N}:") + key, status, at);

    private static void AddJob(AppDbContext db, PlatformConnection store, string type, string key, JobStatus status, DateTimeOffset at, DateTimeOffset? ended = null)
    {
        var job = IntegrationJobFactory.New(new IntegrationJobRequest(store.TenantId, store.Id, type, "{}", key, "stall-test", at));
        (job.Status, job.CreatedAt, job.CompletedAt) = (status, at, ended);
        db.IntegrationJobs.Add(job);
    }

    // offer: null, none; false, opened and never sent; true, sent.
    private void AddVariant(AppDbContext db, PlatformConnection store, string code, decimal? price, bool? offer, DateTimeOffset? changed = null)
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
            UpdatedAt = changed ?? start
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
