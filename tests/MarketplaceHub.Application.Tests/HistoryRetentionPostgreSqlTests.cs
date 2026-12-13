using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// VERITABANI-DAGITIM-13: history tables are purged after their default or configured period, rows on both sides of the cutoff,
// and the newest rows an offer or an order needs stay whatever their age. Each test runs in a transaction that is rolled
// back. Price and order history rows are written without their parents (session_replication_role = replica, local to the
// transaction; the test database user is the superuser, as in CI) because only the purge's own conditions are under test.
[Collection("postgres-integration")]
public sealed class HistoryRetentionPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly TimeSpan Year = TimeSpan.FromDays(365);

    [PostgreSqlFact]
    public async Task AuditAiAndProductChangeRowsGoOnlyBeforeTheCutoff()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = NewTenant("history-plain");
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        var oldAudit = new AuditLog { TenantId = tenant.Id, Action = "HISTORY_TEST", TargetType = "T", Reason = "old", CorrelationId = "c", CreatedAt = now.AddDays(-400) };
        var newAudit = new AuditLog { TenantId = tenant.Id, Action = "HISTORY_TEST", TargetType = "T", Reason = "new", CorrelationId = "c", CreatedAt = now.AddDays(-300) };
        db.AuditLogs.AddRange(oldAudit, newAudit);
        AiUsageLog Ai(int daysAgo) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Feature = "TEST", Model = "m", Status = "SUCCEEDED", CreatedAt = now.AddDays(-daysAgo) };
        var oldAi = Ai(400);
        var newAi = Ai(300);
        db.AiUsageLogs.AddRange(oldAi, newAi);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
        var oldChange = Guid.CreateVersion7();
        var newChange = Guid.CreateVersion7();
        foreach (var (id, daysAgo) in new[] { (oldChange, 400), (newChange, 300) })
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO catalog.product_change_entries ("Id", "TenantId", "ProductId", "Kind", "Source", "CorrelationId", "OccurredAt")
                VALUES ({id}, {tenant.Id}, {Guid.CreateVersion7()}, 'FIELD', 'PANEL', 'c', {now.AddDays(-daysAgo)})
                """);
        db.ChangeTracker.Clear();

        var retention = new JobRetentionService(db, fixture.TimeProvider);
        Assert.True(await retention.PurgeAuditLogsAsync(Year, maximumBatches: 1_000, CancellationToken.None) >= 1);
        Assert.True(await retention.PurgeAiUsageLogsAsync(Year, maximumBatches: 1_000, CancellationToken.None) >= 1);
        Assert.True(await retention.PurgeProductChangeEntriesAsync(Year, maximumBatches: 1_000, CancellationToken.None) >= 1);

        Assert.Equal([newAudit.Id], await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == tenant.Id).Select(x => x.Id).ToListAsync());
        Assert.Equal([newAi.Id], await db.AiUsageLogs.AsNoTracking().Where(x => x.TenantId == tenant.Id).Select(x => x.Id).ToListAsync());
        Assert.Equal([newChange], await db.Database.SqlQuery<Guid>($"SELECT \"Id\" AS \"Value\" FROM catalog.product_change_entries WHERE \"TenantId\" = {tenant.Id}").ToListAsync());
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task OldPriceVersionsGoOnlyBeyondTheNewestFiftyOfTheirOffer()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = NewTenant("history-price");
        var busyOffer = Guid.CreateVersion7();
        var quietOffer = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
        // Busy offer: 55 versions, all older than the cutoff -> the five oldest go. Quiet offer: 3 old versions -> all stay.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inventory.channel_price_history ("Id", "TenantId", "OfferId", "PriceVersion", "ListPrice", "SalePrice", "Currency", "Reason", "ActorSource", "EffectiveAt")
            SELECT gen_random_uuid(), {tenant.Id}, {busyOffer}, version, 10, 9, 'TRY', 'test', 'TEST', {now.AddDays(-500)} + version * interval '1 minute'
            FROM generate_series(1, 55) AS version
            UNION ALL
            SELECT gen_random_uuid(), {tenant.Id}, {quietOffer}, version, 10, 9, 'TRY', 'test', 'TEST', {now.AddDays(-500)}
            FROM generate_series(1, 3) AS version
            """);

        var deleted = await new JobRetentionService(db, fixture.TimeProvider).PurgeChannelPriceHistoryAsync(Year, maximumBatches: 1_000, CancellationToken.None);

        Assert.Equal(5, deleted);
        var busy = await db.ChannelPriceHistory.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.OfferId == busyOffer).Select(x => x.PriceVersion).ToListAsync();
        Assert.Equal(Enumerable.Range(6, 50).Select(x => (long)x), busy.Order());
        Assert.Equal(3, await db.ChannelPriceHistory.AsNoTracking().CountAsync(x => x.TenantId == tenant.Id && x.OfferId == quietOffer));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task OnlyOldOrderStatusRowsNothingReadsGo()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = NewTenant("history-status");
        var order = Guid.CreateVersion7();
        var oldOnlyOrder = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
        // One row without an event id per order at most (unique TenantId, OrderId, SourceEventId): each kept kind gets its own
        // order, each with a newer row, so only the kind decides.
        var shippedOrder = Guid.CreateVersion7();
        var pickingOrder = Guid.CreateVersion7();
        var manualOrder = Guid.CreateVersion7();
        var plainOld = Guid.CreateVersion7();
        var withEvent = Guid.CreateVersion7();
        var shipped = Guid.CreateVersion7();
        var picking = Guid.CreateVersion7();
        var manual = Guid.CreateVersion7();
        var lonely = Guid.CreateVersion7();
        var newer = new[] { order, shippedOrder, pickingOrder, manualOrder }.Select(id => (Guid.CreateVersion7(), id)).ToList();
        var rows = new List<(Guid Id, Guid Order, string Status, string Raw, string Event, int DaysAgo)>
        {
            (plainOld, order, "CREATED", "Created", "", 1210),
            (withEvent, order, "CREATED", "Created", "evt-1", 1209),
            (shipped, shippedOrder, "SHIPPED", "Shipped", "", 1208),
            (picking, pickingOrder, "PROCESSING", PackageIngestionSafety.InstantPickingRawStatus, "", 1207),
            (manual, manualOrder, "CANCELLED", ShopifyManualStatusPolicy.RawStatusPrefix + "CANCELLED", "", 1206),
            (lonely, oldOnlyOrder, "CREATED", "Created", "", 1200),
        };
        rows.AddRange(newer.Select(x => (x.Item1, x.id, "DELIVERED", "Delivered", "evt-new", 10)));
        foreach (var row in rows)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO sales.order_status_history ("Id", "TenantId", "OrderId", "CanonicalStatus", "RawStatus", "SourceEventId", "OccurredAt", "RecordedAt")
                VALUES ({row.Id}, {tenant.Id}, {row.Order}, {row.Status}, {row.Raw}, {row.Event}, {now.AddDays(-row.DaysAgo)}, {now.AddDays(-row.DaysAgo)})
                """);

        var deleted = await new JobRetentionService(db, fixture.TimeProvider).PurgeOrderStatusHistoryAsync(TimeSpan.FromDays(1095), maximumBatches: 1_000, CancellationToken.None);

        // Only the old row without an event id, status time, collection request or manual status, and not its order's newest.
        Assert.Equal(1, deleted);
        var left = await db.OrderStatusHistory.AsNoTracking().Where(x => x.TenantId == tenant.Id).Select(x => x.Id).ToListAsync();
        Assert.Equal(new[] { withEvent, shipped, picking, manual, lonely }.Concat(newer.Select(x => x.Item1)).Order(), left.Order());
        await transaction.RollbackAsync();
    }

    // PRF-003: the offer write shadow's measurement rows keep 14 days (Worker's hourly retention pass); live had only 1.3
    // days of them on 6 Dec 2026, so the purge is proven here.
    [PostgreSqlFact]
    public async Task OfferWriteShadowDiffsGoAfterFourteenDays()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = NewTenant("history-shadow");
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        OfferWriteShadowDiff Diff(double daysAgo) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = Guid.CreateVersion7(), OfferId = Guid.CreateVersion7(), Kind = "TEST", Fingerprint = Guid.NewGuid().ToString("N"), CreatedAt = now.AddDays(-daysAgo) };
        var old = Diff(15);
        var kept = Diff(13);
        db.OfferWriteShadowDiffs.AddRange(old, kept);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var retention = new JobRetentionService(db, fixture.TimeProvider);
        Assert.True(await retention.PurgeOfferWriteShadowDiffsAsync(JobRetentionService.OfferWriteShadowDiffRetention, maximumBatches: 25, CancellationToken.None) >= 1);

        Assert.Equal([kept.Id], await db.OfferWriteShadowDiffs.AsNoTracking().Where(x => x.TenantId == tenant.Id).Select(x => x.Id).ToListAsync());
        await transaction.RollbackAsync();
    }

    private static Tenant NewTenant(string code) => new()
    {
        Id = Guid.CreateVersion7(),
        Code = $"{code}-{Guid.NewGuid():N}",
        DisplayName = code,
        Status = RecordStatus.Active,
        Timezone = "Europe/Istanbul",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };
}

public sealed class HistoryRetentionPolicyTests
{
    // Audit logs have no default (kept forever): unset, empty and "0" keep them; a set period never goes below the floor.
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("0", null)]
    [InlineData("30", 730)]
    [InlineData("1000", 1000)]
    [InlineData("99999", 3650)]
    public void AuditLogPeriodIsOffUntilSetAndNeverBelowItsFloor(string? configured, int? expectedDays)
    {
        var settings = new Dictionary<string, string?>();
        if (configured is not null) settings[HistoryRetentionPolicy.SettingName(HistoryRetentionPolicy.AuditLogs)] = configured;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var period = HistoryRetentionPolicy.Period(HistoryRetentionPolicy.AuditLogs, configuration[HistoryRetentionPolicy.SettingName(HistoryRetentionPolicy.AuditLogs)], out _);

        Assert.Equal(expectedDays, period is null ? null : (int)period.Value.TotalDays);
    }

    // What the owner may type into production.env: a typo (or a negative number) keeps the table forever and is flagged, it
    // never throws (a typed GetValue<int?> threw at worker start and stopped every sync) and never falls back to the default.
    [Theory]
    [InlineData(null, 730, false)]
    [InlineData("", 730, false)]
    [InlineData("  ", 730, false)]
    [InlineData("0", null, false)]
    [InlineData(" 1000 ", 1000, false)]
    [InlineData("30", 365, false)]
    [InlineData("-5", null, true)]
    [InlineData("730gün", null, true)]
    [InlineData("2y", null, true)]
    [InlineData("730.5", null, true)]
    public void ATypedValueThatIsNotANumberKeepsTheTableAndIsFlagged(string? configured, int? expectedDays, bool expectedInvalid)
    {
        var period = HistoryRetentionPolicy.Period(HistoryRetentionPolicy.ProductChangeEntries, configured, out var invalid);
        Assert.Equal(expectedDays, period is null ? null : (int)period.Value.TotalDays);
        Assert.Equal(expectedInvalid, invalid);
    }

    // The periods the owner accepted on 16 Nov 2026 apply without a host step; "0" is the one way to keep a table forever.
    [Theory]
    [InlineData("ProductChangeEntry", 730)]
    [InlineData("ChannelPriceHistory", 730)]
    [InlineData("AiUsageLog", 365)]
    [InlineData("AuditLog", null)]
    [InlineData("OrderStatusHistory", null)]
    public void TheAcceptedPeriodsAreTheDefaultsAndZeroMeansNever(string key, int? expectedDays)
    {
        var table = HistoryRetentionPolicy.Tables.Single(x => x.Key == key);
        var configuration = new ConfigurationBuilder().Build();

        var period = HistoryRetentionPolicy.Period(table, configuration[HistoryRetentionPolicy.SettingName(table)], out var invalid);

        Assert.False(invalid);
        Assert.Equal(expectedDays, period is null ? null : (int)period.Value.TotalDays);
        Assert.Equal(expectedDays, HistoryRetentionPolicy.Period(table, "", out _) is { } empty ? (int)empty.TotalDays : null);
        Assert.Null(HistoryRetentionPolicy.Period(table, HistoryRetentionPolicy.NeverPurge, out _));
    }

    [Fact]
    public void TheWorkerReadsTheRetentionSettingsAsText()
    {
        // Worker is a partial class (Worker.cs and the Worker.<Topic>.cs files) with classes of its own (WorkerUpkeepLoops reads the retention settings): the text of all of them.
        var worker = string.Concat(Directory.EnumerateFiles(Path.Combine(TestRepository.Root(), "src", "MarketplaceHub.Worker"), "Worker*.cs").Order(StringComparer.Ordinal).Select(File.ReadAllText));
        Assert.Contains("HistoryRetentionPolicy.Period(table, configuration[setting], out var invalid)", worker, StringComparison.Ordinal);
        Assert.DoesNotContain("GetValue<int?>(HistoryRetentionPolicy", worker, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryTableAndItsDefaultIsNamedInTheProposal()
    {
        var proposal = File.ReadAllText(Path.Combine(TestRepository.Root(), "docs", "SAKLAMA-SURELERI.md"));
        var compose = File.ReadAllText(Path.Combine(TestRepository.Root(), "deploy", "compose", "compose.production.yaml"));
        foreach (var table in HistoryRetentionPolicy.Tables)
        {
            Assert.Contains(table.Name, proposal, StringComparison.Ordinal);
            if (table.DefaultDays is { } days) Assert.Contains($"**{days} gün", proposal, StringComparison.Ordinal);
            Assert.Contains(HistoryRetentionPolicy.SettingName(table).Replace(":", "__", StringComparison.Ordinal), compose, StringComparison.Ordinal);
        }
    }
}
