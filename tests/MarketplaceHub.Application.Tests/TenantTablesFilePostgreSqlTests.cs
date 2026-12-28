using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// deploy/backup/tenant-tables.txt (tenant plan 6.1) is what a workspace's recovery goes by: it names every table of the database with
// the key the table really has, and what is written back never points at what is not.
[Collection("postgres-integration")]
public sealed class TenantTablesFilePostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private sealed record TableRow(string Name, bool Tenant, bool Connection, bool Job, bool User);
    private sealed record LinkRow(string Child, string Parent);
    private sealed record Line(string Name, string Key, string Restore, string Note);

    private static readonly string[] CreatedByAnotherRelease = PanelFactoryResetInventory.CreatedByALaterRelease;

    private static List<Line> Lines() => [.. File.ReadLines(Path.Combine(TestRepository.Root(), "deploy", "backup", "tenant-tables.txt"))
        .Where(line => line.Length > 0 && line[0] != '#').Select(line => line.Split('|')).Select(part => new Line(part[0], part[1], part[2], part[3]))];

    [PostgreSqlFact]
    public async Task TheFileNamesEveryTableWithTheKeyItHas()
    {
        var tables = await InDb(db => db.Database.SqlQuery<TableRow>($"""
            SELECT space.nspname || '.' || entry.relname AS "Name", coalesce(bool_or(field.attname = 'TenantId'), false) AS "Tenant", coalesce(bool_or(field.attname = 'ConnectionId'), false) AS "Connection",
                   coalesce(bool_or(field.attname = 'JobId'), false) AS "Job", coalesce(bool_or(field.attname = 'UserId'), false) AS "User"
            FROM pg_class entry JOIN pg_namespace space ON space.oid = entry.relnamespace
            LEFT JOIN pg_attribute field ON field.attrelid = entry.oid AND field.attnum > 0 AND NOT field.attisdropped
            WHERE entry.relkind IN ('r', 'p') AND space.nspname NOT IN ('information_schema', 'recover_live') AND space.nspname NOT LIKE 'pg\_%'
            GROUP BY 1
            """).ToListAsync());
        var lines = Lines();
        Assert.Equal(lines.Select(line => line.Name).Distinct(), lines.Select(line => line.Name));
        Assert.Equal(tables.Select(table => table.Name).Order(StringComparer.Ordinal), lines.Select(line => line.Name).Except(CreatedByAnotherRelease).Order(StringComparer.Ordinal));
        foreach (var table in tables)
        {
            var line = lines.Single(line => line.Name == table.Name);
            // A table that knows its workspace is always told by it.
            var has = table.Tenant ? line.Key == "tenant" : line.Key switch { "connection" => table.Connection, "job" => table.Job, "user" => table.User || table.Name == "iam.users", "self" => table.Name == "iam.tenants", "none" => !table.Connection && !table.Job, _ => false };
            Assert.True(has, $"{table.Name}: key {line.Key}");
            Assert.True(line.Restore is "never" || (line.Restore is "all" or "missing" && line.Key is "tenant" or "user"), $"{table.Name}: restore {line.Restore}");
        }
    }

    [PostgreSqlFact]
    public async Task WhatIsWrittenBackNeverPointsAtWhatIsNot()
    {
        var links = await InDb(db => db.Database.SqlQuery<LinkRow>($"""
            SELECT child_space.nspname || '.' || child.relname AS "Child", parent_space.nspname || '.' || parent.relname AS "Parent"
            FROM pg_constraint link
            JOIN pg_class child ON child.oid = link.conrelid JOIN pg_namespace child_space ON child_space.oid = child.relnamespace
            JOIN pg_class parent ON parent.oid = link.confrelid JOIN pg_namespace parent_space ON parent_space.oid = parent.relnamespace
            WHERE link.contype = 'f'
            """).ToListAsync());
        Assert.NotEmpty(links);
        var lines = Lines().ToDictionary(line => line.Name);
        // Rows that are the installation's, or stay when a workspace is emptied.
        Assert.Empty(links.Where(link => lines[link.Child].Restore != "never" && lines[link.Parent] is { Restore: "never", Key: not ("none" or "self") }).Select(link => $"{link.Child} -> {link.Parent}"));
    }

    // An old job or event would run and send old prices, stock or an invoice; an invoice that went out is never taken back to an older state.
    [Fact]
    public void JobsEventsAndSendsAreNeverWrittenBack_AndBillingOnlyGainsRows()
    {
        var lines = Lines();
        Assert.All(lines.Where(line => line.Name.StartsWith("integration.job", StringComparison.Ordinal) || line.Name is "integration.outbox_events" or "integration.external_effect_records" or "inventory.offer_write_states" or "iam.user_sessions"),
            line => Assert.Equal("never", line.Restore));
        Assert.All(lines.Where(line => line.Name.StartsWith("billing.", StringComparison.Ordinal) && line.Name is not ("billing.invoice_policies" or "billing.legal_entity_profiles")), line => Assert.Equal("missing", line.Restore));
        Assert.All(lines.Where(line => line.Restore == "never"), line => Assert.NotEqual("", line.Note));
    }

    private async Task<T> InDb<T>(Func<AppDbContext, Task<T>> work)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
