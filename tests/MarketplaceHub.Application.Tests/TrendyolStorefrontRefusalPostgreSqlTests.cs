using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// IND-005 (audit 6 Dec 2026): a one-off 400/404 of a Trendyol storefront that sells no longer counts its window as read.
public sealed partial class PostgreSqlTenantIsolationTests
{
    [PostgreSqlFact]
    public async Task TrendyolOrderSync_ASellingStorefrontRefusingOnceIsRetried_ThreeRefusalsInARowSkipIt()
    {
        var tenant = NewTenant("trendyol-storefront-refusal");
        var connection = NewQuestionConnection(tenant);
        var orderPort = new StorefrontRecordingOrderPort();
        var now = fixture.Now;
        // Whole seconds: PostgreSQL keeps microseconds.
        var watermark = new DateTimeOffset(now.AddMinutes(-1).Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.SyncCursors.Add(new SyncCursor
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = connection.Id,
                ResourceType = "ORDERS_HOT",
                LastModifiedWatermark = watermark,
                LastSuccessAt = watermark,
                Version = 1
            });
            // GR sold an hour ago: it is read on every run.
            seedDb.SyncCursors.Add(new SyncCursor
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = connection.Id,
                ResourceType = TrendyolStorefrontPolicy.CursorResource,
                OpaqueCursor = JsonSerializer.Serialize(new Dictionary<string, TrendyolStorefrontActivity> { ["GR"] = new(now.AddHours(-1), now.AddMinutes(-3)) }),
                Version = 1
            });
            await seedDb.SaveChangesAsync();
        }

        async Task<JobExecutionResult> RunAsync()
        {
            await using var processorDb = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(processorDb, null!, null!, null!, null!, orderPort, null!, null!, null!, null!, null!,
                new ConfigurationBuilder().Build(), fixture.TimeProvider);
            return await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync, "{}", "trendyol-storefront-refusal", CancellationToken.None);
        }

        async Task<DateTimeOffset?> WatermarkAsync()
        {
            await using var check = fixture.CreateContext();
            return await check.SyncCursors.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ResourceType == "ORDERS_HOT").Select(x => x.LastModifiedWatermark).SingleAsync();
        }

        async Task<TrendyolStorefrontActivity> GreeceAsync()
        {
            await using var check = fixture.CreateContext();
            var cursor = await check.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ResourceType == TrendyolStorefrontPolicy.CursorResource);
            return JsonSerializer.Deserialize<Dictionary<string, TrendyolStorefrontActivity>>(cursor.OpaqueCursor!)!["GR"];
        }

        try
        {
            // One refusal: the run is retried and the window is not counted as read.
            orderPort.Refusals["GR"] = 1;
            var refused = await RunAsync();
            Assert.Equal(JobCompletionKind.Retry, refused.Kind);
            Assert.Equal("TRENDYOL_STOREFRONT_REFUSED_ONCE", refused.ErrorCode);
            Assert.Equal(watermark, await WatermarkAsync());
            Assert.Equal(1, (await GreeceAsync()).ConsecutiveRejections);

            // GR answers again: the retry reads it and the window completes; the count starts over.
            var retried = await RunAsync();
            Assert.True(retried.Succeeded, retried.ErrorSummary);
            Assert.True(await WatermarkAsync() > watermark);
            Assert.Equal(0, (await GreeceAsync()).ConsecutiveRejections);

            // Three refusals in a row: the first two retry, the third skips GR as before and the run completes.
            var before = await WatermarkAsync();
            orderPort.Refusals["GR"] = 3;
            Assert.Equal(JobCompletionKind.Retry, (await RunAsync()).Kind);
            Assert.Equal(JobCompletionKind.Retry, (await RunAsync()).Kind);
            Assert.Equal(before, await WatermarkAsync());
            var skipped = await RunAsync();
            Assert.True(skipped.Succeeded, skipped.ErrorSummary);
            Assert.Equal(3, (await GreeceAsync()).ConsecutiveRejections);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }
}
