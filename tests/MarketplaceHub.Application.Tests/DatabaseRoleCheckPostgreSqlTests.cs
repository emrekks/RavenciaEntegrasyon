using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Audit SEC-001: the start-up check reads the connection's own role and whether it is a superuser. The test database
// logs in as the image's superuser, like production before the owner's switch (docs/RUNBOOK-GERI-ALMA.md section 7).
[Collection("postgres-integration")]
public sealed class DatabaseRoleCheckPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task ReadsTheConnectionsRoleAndItsSuperuserFlag()
    {
        await using var db = fixture.CreateContext();
        var expected = (await db.Database.SqlQueryRaw<string>("""SELECT current_user::text AS "Value" """).ToListAsync()).Single();
        var expectedSuper = (await db.Database.SqlQueryRaw<bool>("""SELECT rolsuper AS "Value" FROM pg_roles WHERE rolname = current_user""").ToListAsync()).Single();

        var role = await DatabaseRoleCheck.ReadAsync(db, CancellationToken.None);

        Assert.NotNull(role);
        Assert.Equal(expected, role.Name);
        Assert.Equal(expectedSuper, role.IsSuperuser);
    }
}
