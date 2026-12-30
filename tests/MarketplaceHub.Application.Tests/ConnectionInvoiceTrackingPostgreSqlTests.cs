using System.Runtime.CompilerServices;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The "Fatura Takibi" choice lives in the connection's settings: every save of every platform keeps it, and only the owner's or an
// administrator's own change moves it.
[Collection("postgres-integration")]
public sealed class ConnectionInvoiceTrackingPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    public static TheoryData<string> Platforms => [.. InvoiceWorkspaceMarketplacePolicy.PlatformCodes];

    private static CredentialCommand NewKeys(string platform) => platform == PlatformCodes.Shopify
        ? new(null, null, ShopifyAccessToken: "shpat_yeni")
        : new("yenikullanici1", "yenisifre1");

    [PostgreSqlTheory]
    [MemberData(nameof(Platforms))]
    public async Task EverySaveKeepsTheChoice(string platform)
    {
        var (tenant, id) = await SeedAsync(platform);
        Assert.True((await ViewAsync(tenant, id)).InvoiceTrackingEnabled);

        // An unrelated save of a store that never chose leaves it on.
        Assert.True((await SaveAsync(tenant, id, new("Mağaza 1"))).Value!.InvoiceTrackingEnabled);

        var off = await SaveAsync(tenant, id, new("Mağaza 1", InvoiceTrackingEnabled: false));
        Assert.True(off.Succeeded, off.Error?.Message);
        Assert.False(off.Value!.InvoiceTrackingEnabled);
        Assert.False(off.Value.InvoiceCreationEnabled);
        await AssertStoredAsync(platform, id, tracked: false);

        // The name, new keys, Pasife Al, the stored writes switched off for the installation.
        Assert.False((await SaveAsync(tenant, id, new("Mağaza 2"))).Value!.InvoiceTrackingEnabled);
        var rotated = await WithServiceAsync(id, (service, version) => service.RotateCredentialAsync(tenant, id, version, NewKeys(platform), CancellationToken.None));
        Assert.True(rotated.Succeeded, rotated.Error?.Message);
        Assert.False(rotated.Value!.InvoiceTrackingEnabled);
        var passive = await WithServiceAsync(id, (service, version) => service.SetActiveAsync(tenant, id, version, false, CancellationToken.None));
        Assert.True(passive.Succeeded, passive.Error?.Message);
        Assert.False(passive.Value!.InvoiceTrackingEnabled);
        await AssertStoredAsync(platform, id, tracked: false);
        await using (var db = fixture.CreateContext())
        {
            var settings = await db.PlatformConnections.Where(x => x.Id == id).Select(x => x.SettingsJson).SingleAsync();
            Assert.False(MarketplaceInvoiceTrackingPolicy.IsTracked(platform, ScheduledJobProducer.DisableStoredWrites(settings)));
        }

        // Faturalama on: tracked whatever is stored, and it cannot be switched off then; Faturalama off again: the choice counts again.
        Assert.True((await SaveAsync(tenant, id, new("Mağaza 2", InvoiceCreationEnabled: true))).Value!.InvoiceTrackingEnabled);
        await AssertStoredAsync(platform, id, tracked: true);
        var refused = await SaveAsync(tenant, id, new("Mağaza 2", InvoiceTrackingEnabled: false));
        Assert.Equal((422, MarketplaceInvoiceTrackingPolicy.CreationOnMessage), (refused.Error!.Status, refused.Error.Message));
        Assert.False((await SaveAsync(tenant, id, new("Mağaza 2", InvoiceCreationEnabled: false))).Value!.InvoiceTrackingEnabled);
        Assert.True((await SaveAsync(tenant, id, new("Mağaza 2", InvoiceTrackingEnabled: true))).Value!.InvoiceTrackingEnabled);
        await AssertStoredAsync(platform, id, tracked: true);
    }

    [PostgreSqlFact]
    public async Task OnlyTheOwnerOrAnAdministratorChangesIt()
    {
        var (tenant, id) = await SeedAsync(PlatformCodes.N11);
        var denied = await SaveAsync(tenant, id, new("Mağaza", InvoiceTrackingEnabled: false), elevated: false);
        Assert.Equal(("PERMISSION_DENIED", 403), (denied.Error!.Code, denied.Error.Status));
        Assert.True((await SaveAsync(tenant, id, new("Yeni Ad", InvoiceTrackingEnabled: true), elevated: false)).Succeeded);
        await AssertStoredAsync(PlatformCodes.N11, id, tracked: true);
    }

    // The reports count the uninvoiced packages by the switch: those worked out before a change of it are dropped, an open period's too;
    // a save that changes nothing of it keeps them.
    [PostgreSqlFact]
    public async Task AChangeDropsTheWorkspacesReports()
    {
        var (tenant, id) = await SeedAsync(PlatformCodes.N11);
        var reports = new ReportCache();
        async Task<bool> KeptAfterAsync(UpdateConnectionCommand command)
        {
            var view = (ReportSalesView)RuntimeHelpers.GetUninitializedObject(typeof(ReportSalesView));
            reports.Set(tenant, "report", new ReportCache.Entry(view, fixture.Now, fixture.Now.AddDays(-1), fixture.Now, Closed: false));
            var saved = await WithServiceAsync(id, (service, version) => service.UpdateAsync(tenant, id, version, command, CancellationToken.None, true), reports);
            Assert.True(saved.Succeeded, saved.Error?.Message);
            await using var db = fixture.CreateContext();
            return await reports.GetAsync(db, tenant, "report", CancellationToken.None) is not null;
        }
        Assert.False(await KeptAfterAsync(new("Mağaza", InvoiceTrackingEnabled: false)));
        Assert.True(await KeptAfterAsync(new("Yeni Ad")));
        // Faturalama on counts as tracking on.
        Assert.False(await KeptAfterAsync(new("Yeni Ad", InvoiceCreationEnabled: true)));
        Assert.False(await KeptAfterAsync(new("Yeni Ad", InvoiceCreationEnabled: false)));
        Assert.False(await KeptAfterAsync(new("Yeni Ad", InvoiceTrackingEnabled: true)));
    }

    // The entered order costs of a Shopify store are saved into the same settings.
    [PostgreSqlFact]
    public async Task TheOrderCostsOfAShopifyStoreKeepIt()
    {
        var (tenant, id) = await SeedAsync(PlatformCodes.Shopify);
        Assert.True((await SaveAsync(tenant, id, new("Mağaza", InvoiceTrackingEnabled: false))).Succeeded);
        await using (var db = fixture.CreateContext())
        {
            var version = await db.PlatformConnections.Where(x => x.Id == id).Select(x => x.Version).SingleAsync();
            var saved = await new StoreOrderCostsService(db, new ConnectionAuditTrail(db, TimeProvider.System), new ReportCache())
                .SaveAsync(tenant, Guid.CreateVersion7(), id, version, new StoreOrderCostsCommand(80m, 3m, 1m, 0m, false), "tracking", CancellationToken.None);
            Assert.True(saved.Succeeded, saved.Error?.Message);
        }
        await AssertStoredAsync(PlatformCodes.Shopify, id, tracked: false);
    }

    // What the policy reads and what the database rule (InvoiceLabelPolicy.Untracked) finds are the same.
    private async Task AssertStoredAsync(string platform, Guid id, bool tracked)
    {
        await using var db = fixture.CreateContext();
        var settings = await db.PlatformConnections.Where(x => x.Id == id).Select(x => x.SettingsJson).SingleAsync();
        Assert.Equal(tracked, MarketplaceInvoiceTrackingPolicy.IsTracked(platform, settings));
        Assert.Equal(!tracked, await db.PlatformConnections.Where(x => x.Id == id).Where(InvoiceLabelPolicy.Untracked).AnyAsync());
    }

    private async Task<(Guid Tenant, Guid Id)> SeedAsync(string platform)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"cit-{Guid.NewGuid():N}", DisplayName = "cit", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        // Saved before the switch existed: no InvoiceTrackingEnabled in its settings.
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = "Mağaza", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = """{"ExternalWritesEnabled":false,"InvoiceCreationEnabled":false}""", Version = 1 };
        await using var seed = fixture.CreateContext();
        seed.Tenants.Add(tenant);
        seed.PlatformConnections.Add(connection);
        await seed.SaveChangesAsync();
        return (tenant.Id, connection.Id);
    }

    private Task<ServiceResult<ConnectionView>> SaveAsync(Guid tenant, Guid id, UpdateConnectionCommand command, bool elevated = true) =>
        WithServiceAsync(id, (service, version) => service.UpdateAsync(tenant, id, version, command, CancellationToken.None, elevated));

    private async Task<ConnectionView> ViewAsync(Guid tenant, Guid id) =>
        (await WithServiceAsync(id, (service, _) => service.GetAsync(tenant, id, CancellationToken.None))).Value!;

    private async Task<ServiceResult<ConnectionView>> WithServiceAsync(Guid id, Func<MarketplaceConnectionService, long, Task<ServiceResult<ConnectionView>>> use, ReportCache? reports = null)
    {
        await using var db = fixture.CreateContext();
        var version = await db.PlatformConnections.Where(x => x.Id == id).Select(x => x.Version).SingleAsync();
        var protection = new EphemeralDataProtectionProvider();
        return await use(new MarketplaceConnectionService(db, new CursorCodec(protection, fixture.TimeProvider), protection, fixture.TokenHasher, fixture.TimeProvider, new ConfigurationBuilder().Build(), reports: reports), version);
    }
}
