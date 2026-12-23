using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A tariff upload whose save fails says "already uploaded" only when a parallel upload really stored the same file.
[Collection("postgres-integration")]
public sealed class CommissionTariffSaveFailurePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly string[] Headers = ["ÜRÜN İSMİ", "BARKOD", "SATICI STOK KODU", "1.Fiyat Alt Limit", "2.Fiyat Üst Limiti", "2.Fiyat Alt Limit", "3.Fiyat Üst Limiti", "3.Fiyat Alt Limit", "4.Fiyat Üst Limiti", "Tarih aralığı (7 Gün)", "1.KOMİSYON", "2.KOMİSYON", "3.KOMİSYON", "4.KOMİSYON", "KOMİSYONA ESAS FİYAT", "GÜNCEL KOMİSYON", "GÜNCEL TSF"];
    private static readonly TimeProvider Clock = new FixedClock(new DateTimeOffset(2026, 10, 23, 9, 0, 0, TimeSpan.Zero));

    private static byte[] Tariff(string rate) => CommissionTariffTests.Xlsx(Headers,
        [["Bluz", "RYP00101", "RYP00101", "470.64", "470.63", "435.98", "435.97", "388.64", "388.63", "22 Ekim 08.00-29 Ekim 07.59", rate, "20.6", "19.4", "17.5", "519.75", "21.5", "525.0"]]);

    // replacing: both uploads replace an older file of the same days.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSameFileStoredMeanwhile_IsAlreadyUploaded(bool replacing) => await RunAsync(async (tenantId, connectionId) =>
    {
        if (replacing) Assert.True((await UploadAsync(tenantId, connectionId, Tariff("21.5"))).Succeeded);
        var file = Tariff("22.5");
        var answer = await UploadAsync(tenantId, connectionId, file, async () => Assert.True((await UploadAsync(tenantId, connectionId, file)).Succeeded));
        Assert.True(answer.Succeeded, answer.Error?.Message);
        Assert.True(answer.Value!.AlreadyUploaded);
        Assert.Equal(0, answer.Value.ImportedRows);
        Assert.Single(answer.Value.Tariffs);
    });

    [PostgreSqlFact]
    public async Task AnotherFileReplacedTheOldOneMeanwhile_IsNotCalledAlreadyUploaded() => await RunAsync(async (tenantId, connectionId) =>
    {
        Assert.True((await UploadAsync(tenantId, connectionId, Tariff("21.5"))).Succeeded);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => UploadAsync(tenantId, connectionId, Tariff("22.5"),
            async () => Assert.True((await UploadAsync(tenantId, connectionId, Tariff("23.5"))).Succeeded)));
    });

    [PostgreSqlFact]
    public async Task AnyOtherSaveFailure_IsNotCalledAlreadyUploaded() => await RunAsync(async (tenantId, connectionId) =>
    {
        await Assert.ThrowsAsync<DbUpdateException>(() => UploadAsync(tenantId, connectionId, Tariff("21.5"), () => throw new DbUpdateException("disk full")));
        await using var db = fixture.CreateContext();
        Assert.False(await db.CommissionTariffs.AnyAsync(x => x.TenantId == tenantId));
    });

    private async Task<ServiceResult<CommissionTariffUploadResult>> UploadAsync(Guid tenantId, Guid connectionId, byte[] file, Func<Task>? beforeSave = null)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"));
        if (beforeSave is not null) options.AddInterceptors(new BeforeSave(beforeSave));
        await using var db = new AppDbContext(options.Options);
        return await new CommissionTariffService(db, Clock).UploadAsync(tenantId, null, connectionId, "tarife.xlsx", new MemoryStream(file), "test", CancellationToken.None);
    }

    private async Task RunAsync(Func<Guid, Guid, Task> scenario)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"tsf-{Guid.NewGuid():N}"[..16], DisplayName = "tariff-save", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "store", ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "v1" };
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            db.PlatformConnections.Add(connection);
            await db.SaveChangesAsync();
        }
        try
        {
            await scenario(tenant.Id, connection.Id);
        }
        finally
        {
            await using var db = fixture.CreateContext();
            await db.AuditLogs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.CommissionTariffs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.PlatformConnections.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.Tenants.Where(row => row.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    // Runs once, right before this unit of work's first save.
    private sealed class BeforeSave(Func<Task> run) : SaveChangesInterceptor
    {
        private bool _ran;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_ran)
            {
                _ran = true;
                await run();
            }
            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
