using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The migration that drops the per-workspace APNs keys, through EF's own migrator: from a database that has the table, empty as live
// holds it or with a row, and back to the table as AddPushNotifications made it.
[Collection("postgres-integration")]
public sealed class DropPushApnsCredentialsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Previous = "20261222141521_AddPushNotifications";

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheTableGoesWithOrWithoutARowAndComesBackEmpty(bool withRow)
    {
        var tenant = PushTestData.NewTenant();
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();
        }
        try
        {
            await MigrateAsync(Previous);
            Assert.Equal("KeyId varchar 10,ProtectedPrivateKey varchar 4096,TeamId varchar 10,TenantId uuid 0,UpdatedAt timestamptz 0", await ColumnsAsync());
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(0, await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM ops.push_apns_credentials""").SingleAsync());
                if (withRow)
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO ops.push_apns_credentials ("TenantId", "KeyId", "TeamId", "ProtectedPrivateKey", "UpdatedAt")
                        VALUES ({tenant.Id}, 'ABCDE12345', 'TEAM567890', 'b1.x', {fixture.Now})
                        """);
            }
            await MigrateAsync(null);
            Assert.Null(await ColumnsAsync());
        }
        finally
        {
            await MigrateAsync(null);
        }
    }

    private async Task MigrateAsync(string? target)
    {
        await using var db = fixture.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync(target);
    }

    // Null: no table.
    private async Task<string?> ColumnsAsync()
    {
        await using var db = fixture.CreateContext();
        return await db.Database.SqlQuery<string?>($"""
            SELECT string_agg(column_name || ' ' || udt_name || ' ' || coalesce(character_maximum_length, 0), ',' ORDER BY column_name COLLATE "C") AS "Value"
            FROM information_schema.columns WHERE table_schema = 'ops' AND table_name = 'push_apns_credentials' AND is_nullable = 'NO'
            """).SingleAsync();
    }
}
