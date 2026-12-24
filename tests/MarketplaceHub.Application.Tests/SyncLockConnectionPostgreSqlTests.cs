using System.Data;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

[Collection("postgres-integration")]
public sealed class SyncLockConnectionPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // VKK-1: what the reset and connection-delete paths rely on when they release several locks of one context.
    [PostgreSqlFact]
    public async Task ReleasingTheFirstLock_KeepsTheSharedConnectionOpen_AndTheOthersHeld()
    {
        await using var db = fixture.CreateContext();
        await using var other = fixture.CreateContext();
        var id = Guid.CreateVersion7();
        var first = (await MarketplaceSyncExecutionLock.TryAcquireAsync(db, id, "ORDER_SYNC", CancellationToken.None))!;
        var second = (await MarketplaceSyncExecutionLock.TryAcquireAsync(db, id, "RETURN_SYNC", CancellationToken.None))!;

        await first.DisposeAsync();
        Assert.Equal(ConnectionState.Open, db.Database.GetDbConnection().State);
        Assert.Null(await MarketplaceSyncExecutionLock.TryAcquireAsync(other, id, "RETURN_SYNC", CancellationToken.None));

        await second.DisposeAsync();
        await using var free = await MarketplaceSyncExecutionLock.TryAcquireAsync(other, id, "RETURN_SYNC", CancellationToken.None);
        Assert.NotNull(free);
    }
}
