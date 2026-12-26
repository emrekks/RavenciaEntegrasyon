using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The way back of AllowManyPanelValuesPerMarketplaceValue, from EF's own script of this step alone and inside a transaction that is
// rolled back, so later migrations and the other tests' rows are not touched. A marketplace value mapped by several panel values stops
// it: the narrower index could only come back by deleting mappings.
[Collection("postgres-integration")]
public sealed class AllowManyPanelValuesDownPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Previous = "20261013123807_AddQuestionProductUrl";
    private const string Step = "20261014090000_AllowManyPanelValuesPerMarketplaceValue";
    private const string Wide = """UX_attribute_value_mappings_local_remote_scope ("TenantId", "ConnectionId", "ScopeExternalId", "LocalId", "ExternalId")""";
    private const string Narrow = """UX_attribute_value_mappings_remote_scope ("TenantId", "ConnectionId", "ScopeExternalId", "ExternalId")""";

    // Two marketplace values are shared, one of them by three panel values: the message counts values, not rows.
    [PostgreSqlFact]
    public async Task SharedMarketplaceValuesStopTheWayBackAndNothingChanges()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await EmptyTableAsync(db);
        var first = Mapping();
        var second = Mapping();
        second.ExternalId = "value-2";
        await AddAsync(db, first, Copy(first), Copy(first), second, Copy(second), Mapping());
        var before = await RowsAsync(db);

        var stopped = await RefusedDownAsync(db, transaction);

        Assert.Equal(PostgresErrorCodes.RaiseException, stopped.SqlState);
        Assert.Contains("holds 2 marketplace value(s) mapped by several panel values", stopped.MessageText, StringComparison.Ordinal);
        Assert.Contains("RUNBOOK-GERI-ALMA.md", stopped.Hint, StringComparison.Ordinal);
        Assert.Equal(6, before.Count);
        Assert.Equal(before, await RowsAsync(db));
        Assert.Equal(Wide, await IndexesAsync(db));
        Assert.True(await RecordedAsync(db));
    }

    // Status, origin and snapshot are not part of the narrower index, so they do not make two rows harmless.
    [PostgreSqlTheory]
    [InlineData("status")]
    [InlineData("source")]
    [InlineData("snapshot")]
    public async Task ARowThatDiffersOutsideTheIndexStillStopsTheWayBack(string difference)
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await EmptyTableAsync(db);
        var first = Mapping();
        var other = Copy(first);
        if (difference == "status") (other.Status, other.VerifiedAt) = ("PENDING", null);
        else if (difference == "source") other.Source = MappingSources.Template;
        else other.SnapshotId = Guid.CreateVersion7();
        await AddAsync(db, first, other);

        var stopped = await RefusedDownAsync(db, transaction);

        Assert.Contains("holds 1 marketplace value(s)", stopped.MessageText, StringComparison.Ordinal);
        Assert.Equal(2, (await RowsAsync(db)).Count);
        Assert.Equal(Wide, await IndexesAsync(db));
        Assert.True(await RecordedAsync(db));
    }

    // Each pair shares all but one of the narrower index's columns, and one panel value feeds two marketplace values: none of it is shared.
    [PostgreSqlFact]
    public async Task WithoutASharedMarketplaceValueTheNarrowIndexComesBackAndEveryRowStays()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await EmptyTableAsync(db);
        var first = Mapping();
        var otherTenant = Copy(first);
        otherTenant.TenantId = Guid.CreateVersion7();
        var otherConnection = Copy(first);
        otherConnection.ConnectionId = Guid.CreateVersion7();
        var otherScope = Copy(first);
        otherScope.ScopeExternalId = "category-2/attribute-1";
        var otherValue = Copy(first);
        (otherValue.LocalId, otherValue.ExternalId) = (first.LocalId, "value-2");
        await AddAsync(db, first, otherTenant, otherConnection, otherScope, otherValue);
        var before = await RowsAsync(db);

        await RunAsync(db, Step, Previous);

        Assert.Equal(Narrow, await IndexesAsync(db));
        Assert.False(await RecordedAsync(db));
        Assert.Equal(before, await RowsAsync(db));
        await transaction.CreateSavepointAsync("duplicate");
        var duplicate = await Assert.ThrowsAsync<DbUpdateException>(() => AddAsync(db, Copy(first)));
        Assert.Equal("UX_attribute_value_mappings_remote_scope", Assert.IsType<PostgresException>(duplicate.InnerException).ConstraintName);
        await transaction.RollbackToSavepointAsync("duplicate");

        await RunAsync(db, Previous, Step);
        Assert.Equal(Wide, await IndexesAsync(db));
        Assert.True(await RecordedAsync(db));
    }

    private static AttributeValueMapping Mapping() => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = Guid.CreateVersion7(),
        ConnectionId = Guid.CreateVersion7(),
        SnapshotId = Guid.CreateVersion7(),
        LocalId = Guid.CreateVersion7(),
        ScopeExternalId = "category-1/attribute-1",
        ExternalId = "value-1",
        Status = "VERIFIED",
        VerifiedAt = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero),
    };

    // Another panel value on the same marketplace value.
    private static AttributeValueMapping Copy(AttributeValueMapping of) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = of.TenantId,
        ConnectionId = of.ConnectionId,
        SnapshotId = of.SnapshotId,
        LocalId = Guid.CreateVersion7(),
        ScopeExternalId = of.ScopeExternalId,
        ExternalId = of.ExternalId,
        Status = of.Status,
        VerifiedAt = of.VerifiedAt,
    };

    // Rows other tests left would be counted too; the delete is rolled back with the rest.
    private static async Task<IDbContextTransaction> EmptyTableAsync(AppDbContext db)
    {
        var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("DELETE FROM catalog.attribute_value_mappings");
        return transaction;
    }

    private static async Task AddAsync(AppDbContext db, params AttributeValueMapping[] rows)
    {
        db.AttributeValueMappings.AddRange(rows);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    // The savepoint stands for the migrator's own transaction, which a failed step rolls back.
    private static async Task<PostgresException> RefusedDownAsync(AppDbContext db, IDbContextTransaction transaction)
    {
        await transaction.CreateSavepointAsync("down");
        var stopped = await Assert.ThrowsAsync<PostgresException>(() => RunAsync(db, Step, Previous));
        await transaction.RollbackToSavepointAsync("down");
        return stopped;
    }

    private static async Task RunAsync(AppDbContext db, string from, string to)
    {
        var script = db.GetService<IMigrator>().GenerateScript(from, to, MigrationsSqlGenerationOptions.NoTransactions);
        await db.Database.ExecuteSqlRawAsync(script.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal));
    }

    private static async Task<List<string>> RowsAsync(AppDbContext db) => await db.Database.SqlQuery<string>($"""
        SELECT to_jsonb(m)::text AS "Value" FROM catalog.attribute_value_mappings m ORDER BY m."Id"
        """).ToListAsync();

    // Both unique indexes by name and columns; the primary key stays out.
    private static async Task<string> IndexesAsync(AppDbContext db) => string.Join("; ", await db.Database.SqlQuery<string>($"""
        SELECT indexname || ' ' || substring(indexdef from '\(.*\)') AS "Value" FROM pg_indexes
        WHERE schemaname = 'catalog' AND tablename = 'attribute_value_mappings' AND indexname LIKE 'UX\_%' AND indexdef LIKE 'CREATE UNIQUE%'
        ORDER BY indexname
        """).ToListAsync());

    private static async Task<bool> RecordedAsync(AppDbContext db) =>
        (await db.Database.GetAppliedMigrationsAsync()).Contains(Step);
}
