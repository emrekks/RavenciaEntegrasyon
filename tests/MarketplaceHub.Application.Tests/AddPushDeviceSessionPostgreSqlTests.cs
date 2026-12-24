using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The migration that records the session of a phone, from EF's own script of this step alone and inside a transaction that is rolled
// back, so later migrations and the other tests' rows are not touched.
[Collection("postgres-integration")]
public sealed class AddPushDeviceSessionPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Previous = "20261222163240_DropPushApnsCredentials";
    private const string Added = "20261224122758_AddPushDeviceSession";

    [PostgreSqlFact]
    public async Task UpAddsTheEmptyColumnKeepsThePhonesAndTheEarlierCodeStillWrites()
    {
        await using var db = fixture.CreateContext();
        var (tenant, user) = await PushTestData.SeedAsync(db);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await RunAsync(db, Added, Previous);
        Assert.Null(await ColumnAsync(db));
        var before = PushDevicePostgreSqlTests.NewToken();
        await InsertAsEarlierCodeAsync(db, tenant, user, before);

        await RunAsync(db, Previous, Added);
        Assert.Equal("uuid YES", await ColumnAsync(db));
        // The previous API keeps running while the deploy migrates: its insert does not know the column.
        var during = PushDevicePostgreSqlTests.NewToken();
        await InsertAsEarlierCodeAsync(db, tenant, user, during);
        var phones = await db.PushDevices.AsNoTracking().Where(x => x.UserId == user).ToListAsync();
        Assert.Equal(new[] { before, during }.Order(StringComparer.Ordinal), phones.Select(x => x.DeviceToken).Order(StringComparer.Ordinal));
        Assert.All(phones, phone => Assert.Null(phone.SessionId));
    }

    private static async Task RunAsync(AppDbContext db, string from, string to)
    {
        var script = db.GetService<IMigrator>().GenerateScript(from, to, MigrationsSqlGenerationOptions.NoTransactions);
        await db.Database.ExecuteSqlRawAsync(script.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal));
    }

    private static Task<int> InsertAsEarlierCodeAsync(AppDbContext db, Guid tenant, Guid user, string token) => db.Database.ExecuteSqlInterpolatedAsync($"""
        INSERT INTO ops.push_devices ("Id", "TenantId", "UserId", "DeviceToken", "Environment", "CreatedAt", "LastSeenAt")
        VALUES ({Guid.CreateVersion7()}, {tenant}, {user}, {token}, 'PRODUCTION', now(), now())
        """);

    // Null: no column.
    private static async Task<string?> ColumnAsync(AppDbContext db) => (await db.Database.SqlQuery<string>($"""
        SELECT udt_name || ' ' || is_nullable AS "Value" FROM information_schema.columns
        WHERE table_schema = 'ops' AND table_name = 'push_devices' AND column_name = 'SessionId'
        """).ToListAsync()).SingleOrDefault();
}
