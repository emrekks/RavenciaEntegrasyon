using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A read that takes the first N rows says which rows are first (22 Dec 2026): without an order PostgreSQL returns whichever it meets,
// and Entity Framework warns about it. Here the warning is an error.
[Collection("postgres-integration")]
public sealed class OrderedLimitPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task ReadsWithALimit_AreOrdered()
    {
        await using var source = fixture.CreateContext();
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ordered-{Guid.NewGuid():N}", DisplayName = "ordered", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "TRENDYOL",
            Environment = "PRODUCTION",
            DisplayName = "ordered",
            ExternalStoreId = $"or-{Guid.NewGuid():N}"[..20],
            Status = "ACTIVE",
            ApiVersion = "V1",
            Version = 1
        };
        source.AddRange(tenant, connection);
        await source.SaveChangesAsync();
        try
        {
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(source.Database.GetConnectionString())
                .ConfigureWarnings(warnings => warnings.Throw(CoreEventId.RowLimitingOperationWithoutOrderByWarning)).Options);
            await BackgroundRunSweep.SweepAsync(db, fixture.TimeProvider, CancellationToken.None);
            Assert.True((await new PriceStockSendLogService(db).PageAsync(tenant.Id, new PriceStockSendLogQuery(Search: "yok-boyle-bir-kod"), CancellationToken.None)).Succeeded);
            Assert.Equal(ManualResendService.OrderNotFoundCode,
                (await new ManualResendService(db, fixture.TimeProvider).AddAsync(tenant.Id, Guid.NewGuid(), new ManualResendCreateCommand(connection.Id, "404"), "ordered", CancellationToken.None)).Error?.Code);
        }
        finally
        {
            await source.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await source.PlatformConnections.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await source.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }
}
