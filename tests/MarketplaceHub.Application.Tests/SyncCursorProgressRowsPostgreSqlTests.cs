using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-002 (SyncCursorProgress step): the cursor rows a sequence of real saves leaves in the database, column by column. The
// writers go through SyncCursorWrites (the one door the position fields are written through) in the orders the services use:
// the success time before the counts (the sync completion), a cursor moved and moved back before one save, a watermark that
// goes back, a manual-only resource. The expected rows are literal: the step may move from AppDbContext to the door's tracker,
// the rows may not change.
[Collection("postgres-integration")]
public sealed class SyncCursorProgressRowsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal sealed record Row(string Resource, string? Cursor, DateTimeOffset? Watermark, DateTimeOffset? Success, DateTimeOffset? Advanced, DateTimeOffset? Stagnant, int Received);

    private async Task<List<Row>> Rows(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        var rows = await db.SyncCursors.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync();
        return [.. rows.OrderBy(x => x.ResourceType, StringComparer.Ordinal)
            .Select(x => new Row(x.ResourceType, x.OpaqueCursor, x.LastModifiedWatermark, x.LastSuccessAt, x.LastCursorAdvancedAt, x.CursorStagnantSince, x.LastReceivedCount))];
    }

    [PostgreSqlFact]
    public async Task The_saved_cursor_rows_are_exactly_the_progress_rules_answer()
    {
        var tenant = new Tenant
        {
            Id = Guid.CreateVersion7(),
            Code = $"cursor-rows-{Guid.NewGuid():N}",
            DisplayName = "cursor rows",
            Status = RecordStatus.Active,
            Timezone = "Europe/Istanbul",
            CreatedAt = T0,
            UpdatedAt = T0,
            Version = 1
        };
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "TRENDYOL",
            Environment = "STAGE",
            DisplayName = "cursor rows",
            ExternalStoreId = "seller-rows",
            Status = "ACTIVE",
            ApiVersion = "V1",
            SettingsJson = "{}"
        };
        SyncCursor New(string resource) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = resource, Version = 1 };
        var orders = New("ORDERS");
        var returns = New("RETURNS");
        // A manual-only resource carrying a stagnant mark from before the rule cleared it: any later save of the row clears it.
        var products = New("PRODUCTS");
        products.CursorStagnantSince = T0.AddDays(-3);
        var clock = new Clock(T0);

        try
        {
            await using var db = fixture.CreateContext(clock);
            db.Tenants.Add(tenant);
            db.PlatformConnections.Add(connection);
            db.SyncCursors.AddRange(orders, returns, products);
            // A new row that starts with a position has just advanced; one without stays unknown.
            SyncCursorWrites.SetCursor(orders, "c1");
            await db.SaveChangesAsync();
            Assert.Equal(
            [
                new Row("ORDERS", "c1", null, null, T0, null, 0),
                new Row("PRODUCTS", null, null, null, null, T0.AddDays(-3), 0),
                new Row("RETURNS", null, null, null, null, null, 0),
            ], await Rows(tenant.Id));

            // T1: the sync completion's order (success time first, the counts after it) on an unmoved cursor that received rows:
            // stagnant from now. A watermark set on a row that had none has advanced. The manual-only row loses its mark.
            clock.Now = T0.AddMinutes(10);
            orders.LastAttemptAt = T0.AddMinutes(5);
            SyncCursorWrites.MarkSuccess(orders, clock.Now);
            orders.LastReceivedCount = 3;
            SyncCursorWrites.SetWatermark(returns, T0.AddHours(-1));
            SyncCursorWrites.MarkSuccess(products, clock.Now);
            products.LastReceivedCount = 4;
            await db.SaveChangesAsync();
            Assert.Equal(
            [
                new Row("ORDERS", "c1", null, T0.AddMinutes(10), T0, T0.AddMinutes(10), 3),
                new Row("PRODUCTS", null, null, T0.AddMinutes(10), null, null, 4),
                new Row("RETURNS", null, T0.AddHours(-1), null, T0.AddMinutes(10), null, 0),
            ], await Rows(tenant.Id));

            // T2: the cursor moves: advanced now, the stagnant mark goes.
            clock.Now = T0.AddMinutes(20);
            SyncCursorWrites.SetCursor(orders, "c2");
            await db.SaveChangesAsync();
            Assert.Equal(new Row("ORDERS", "c2", null, T0.AddMinutes(10), T0.AddMinutes(20), null, 3), (await Rows(tenant.Id))[0]);

            // T3: moved and moved back before the save is no move (the rule compares the saved value with the stored one); a new
            // success with rows received and an attempt after the last advance is stagnant again. A pass that completes with a
            // watermark older than the stored one has not advanced; its success with no rows clears nothing it had not set.
            clock.Now = T0.AddMinutes(30);
            orders.LastAttemptAt = T0.AddMinutes(25);
            SyncCursorWrites.SetCursor(orders, "c3");
            SyncCursorWrites.SetCursor(orders, "c2");
            SyncCursorWrites.MarkSuccess(orders, clock.Now);
            orders.LastReceivedCount = 5;
            SyncCursorWrites.Complete(returns, T0.AddHours(-2), clock.Now);
            await db.SaveChangesAsync();
            Assert.Equal(
            [
                new Row("ORDERS", "c2", null, T0.AddMinutes(30), T0.AddMinutes(20), T0.AddMinutes(30), 5),
                new Row("PRODUCTS", null, null, T0.AddMinutes(10), null, null, 4),
                new Row("RETURNS", null, T0.AddHours(-2), T0.AddMinutes(30), T0.AddMinutes(10), null, 0),
            ], await Rows(tenant.Id));

            // T4: a success inside a run that already advanced the cursor (the advance is after the attempt began) is not stagnant.
            clock.Now = T0.AddMinutes(40);
            orders.LastAttemptAt = T0.AddMinutes(35);
            SyncCursorWrites.SetCursor(orders, "c4");
            await db.SaveChangesAsync();
            clock.Now = T0.AddMinutes(41);
            SyncCursorWrites.MarkSuccess(orders, clock.Now);
            orders.LastReceivedCount = 7;
            await db.SaveChangesAsync();
            Assert.Equal(new Row("ORDERS", "c4", null, T0.AddMinutes(41), T0.AddMinutes(40), null, 7), (await Rows(tenant.Id))[0]);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.SyncCursors.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.PlatformConnections.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }
}
