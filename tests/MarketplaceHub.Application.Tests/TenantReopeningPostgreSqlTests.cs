using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Reopening a closed tenant (TenantLifecycleService.ReopenAsync, TenantReopeningService, TenantReopening): what waited to be sent stays
// unsent, a store comes back through its connection test, and no stock, price or product goes to any store of the tenant before the orders of
// every store that is back are read. Tenant B is open all the time and never held. Every test cleans up what it adds.
[Collection("postgres-integration")]
public sealed class TenantReopeningPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Correlation = "tenant-reopening-test";

    [PostgreSqlFact]
    public async Task No_stock_goes_to_any_store_before_the_orders_of_every_store_are_read()
    {
        var (a, b) = (await SeedAsync("tr-hold-a"), await SeedAsync("tr-hold-b"));
        try
        {
            var second = await AddStoreAsync(a.TenantId, PlatformCodes.N11, ConnectionStatus.Verified);
            var passive = await AddStoreAsync(a.TenantId, PlatformCodes.Shopify, ConnectionStatus.Disabled);
            var oldPrice = await AddJobAsync(a.TenantId, a.StoreId, MarketplaceJobTypes.PriceInventorySync);
            var oldRead = await AddJobAsync(a.TenantId, a.StoreId, MarketplaceJobTypes.OrderSync);
            Assert.True(await CloseAsync(a.TenantId));

            Assert.True(await ReopenAsync(a.TenantId));

            // What waited to be sent before the closing is stopped, not sent; the read waits for its store.
            var stopped = await JobAsync(oldPrice);
            Assert.Equal((JobStatus.Blocked, "CONNECTION_INACTIVE"), (stopped.Status, stopped.LastErrorCode));
            Assert.False(await LeaseableAsync(oldRead));
            Assert.Equal((ConnectionStatus.Disabled, ReopenStates.Testing), await StateAsync(a.StoreId));
            Assert.Equal((ConnectionStatus.Disabled, (string?)null), await StateAsync(passive));
            var (testOfFirst, testOfSecond) = (await TestJobAsync(a.StoreId), await TestJobAsync(second));
            Assert.True(await LeaseableAsync(testOfFirst));
            Assert.False(await AdvanceAsync(a.TenantId));
            Assert.Equal((ConnectionStatus.Disabled, ReopenStates.Testing), await StateAsync(a.StoreId));

            // Both tests pass: each store gets the status it had, and reads.
            await EndAsync(testOfFirst, "SUCCEEDED");
            await EndAsync(testOfSecond, "SUCCEEDED");
            Assert.False(await AdvanceAsync(a.TenantId));
            Assert.Equal((ConnectionStatus.Active, ReopenStates.Reading), await StateAsync(a.StoreId));
            Assert.Equal((ConnectionStatus.Verified, ReopenStates.Reading), await StateAsync(second));
            var (ordersOfFirst, ordersOfSecond) = (await OrdersJobAsync(a.StoreId), await OrdersJobAsync(second));
            Assert.True(await LeaseableAsync(ordersOfFirst));

            var prices = new[] { await AddJobAsync(a.TenantId, a.StoreId, MarketplaceJobTypes.PriceInventorySync), await AddJobAsync(a.TenantId, second, MarketplaceJobTypes.ProductUpdate) };
            await EndAsync(ordersOfFirst, "SUCCEEDED");
            Assert.False(await AdvanceAsync(a.TenantId));
            Assert.Equal((ConnectionStatus.Active, (string?)null), await StateAsync(a.StoreId));
            // The first store is read, the second is not: nothing goes to either of them, and the held jobs are not counted as waiting.
            foreach (var price in prices) Assert.False(await LeaseableAsync(price));
            Assert.True(await LeaseableAsync(await AddJobAsync(b.TenantId, b.StoreId, MarketplaceJobTypes.PriceInventorySync)));
            Assert.True(await LeaseableAsync(ordersOfSecond));

            await EndAsync(ordersOfSecond, "SUCCEEDED");
            Assert.True(await AdvanceAsync(a.TenantId));
            var tenant = await TenantAsync(a.TenantId);
            Assert.Null(tenant.SendHeldSince);
            Assert.NotNull(tenant.SendReleasedAt);
            foreach (var price in prices) Assert.True(await LeaseableAsync(price));
            Assert.Equal(JobStatus.Blocked, (await JobAsync(oldPrice)).Status);
            Assert.Equal((ConnectionStatus.Disabled, (string?)null), await StateAsync(passive));
            Assert.False(await AdvanceAsync(a.TenantId));
        }
        finally { await CleanupAsync(a, b); }
    }

    [PostgreSqlFact]
    public async Task What_was_sent_before_the_closing_is_still_asked_for_and_a_reset_is_dropped()
    {
        var a = await SeedAsync("tr-answer-a");
        try
        {
            var submitted = fixture.Now.AddHours(-3);
            var update = JsonSerializer.Serialize(new ProductUpdateJobPayload(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), "POLL_CONTENT", "APPROVED", "h", "{}", "{}", "{}", "{}", "batch-1", submitted));
            var create = JsonSerializer.Serialize(new ProductPublicationJobPayload(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), "SUBMIT", "h", "{}", null, null));
            var (sent, unsent) = (await AddJobAsync(a.TenantId, a.StoreId, MarketplaceJobTypes.ProductUpdate, update), await AddJobAsync(a.TenantId, a.StoreId, MarketplaceJobTypes.ProductCreate, create));
            var reset = await AddJobAsync(a.TenantId, a.StoreId, MarketplaceJobTypes.ConnectionFullReset);
            var invoice = await AddJobAsync(a.TenantId, a.StoreId, InvoicingJobTypes.InvoiceSubmit);
            await CloseAsync(a.TenantId);
            await ReopenAsync(a.TenantId);

            var waiting = await JobAsync(sent);
            Assert.Equal(JobStatus.Pending, waiting.Status);
            // Its answer is read; a next part of the same update is not sent by itself.
            Assert.True(JsonSerializer.Deserialize<ProductUpdateJobPayload>(waiting.PayloadJson)!.StopAfterAnswer);
            Assert.Equal(IntegrationJobFactory.PayloadHash(waiting.PayloadJson), waiting.PayloadHash);
            foreach (var stopped in new[] { unsent, invoice }) Assert.Equal((JobStatus.Blocked, "CONNECTION_INACTIVE"), ((await JobAsync(stopped)).Status, (await JobAsync(stopped)).LastErrorCode));
            Assert.Equal((JobStatus.Cancelled, TenantGate.ClosedCode), ((await JobAsync(reset)).Status, (await JobAsync(reset)).LastErrorCode));

            // A card from before the closing is not sent with its old price and stock.
            await using var db = fixture.CreateContext();
            var refused = await new JobOperationsService(db, TimeProvider.System).RetryAsync(a.TenantId, unsent, CancellationToken.None);
            Assert.Equal(TenantReopening.StaleCardCode, refused.Error?.Code);
        }
        finally { await CleanupAsync(a); }
    }

    [PostgreSqlFact]
    public async Task A_store_whose_test_fails_stays_passive_is_not_waited_for_and_holds_the_sends_again_when_it_comes_back()
    {
        var a = await SeedAsync("tr-fail-a");
        try
        {
            var second = await AddStoreAsync(a.TenantId, PlatformCodes.N11, ConnectionStatus.Active);
            await CloseAsync(a.TenantId);
            await ReopenAsync(a.TenantId);
            await EndAsync(await TestJobAsync(a.StoreId), "SUCCEEDED");
            await EndAsync(await TestJobAsync(second), "BLOCKED");
            await AdvanceAsync(a.TenantId);
            Assert.Equal((ConnectionStatus.Disabled, ReopenStates.Failed), await StateAsync(second));

            await EndAsync(await OrdersJobAsync(a.StoreId), "SUCCEEDED");
            Assert.True(await AdvanceAsync(a.TenantId));

            // The owner corrects the store's credentials and makes it active: what it sold meanwhile is not known yet.
            await MarkTestedAsync(a.TenantId, second);
            var activated = await SetActiveAsync(a.TenantId, second, active: true);
            Assert.True(activated.Succeeded, activated.Error?.Message);
            Assert.Equal((ConnectionStatus.Active, ReopenStates.Reading), await StateAsync(second));
            Assert.NotNull((await TenantAsync(a.TenantId)).SendHeldSince);
            var price = await AddJobAsync(a.TenantId, a.StoreId, MarketplaceJobTypes.PriceInventorySync);
            Assert.False(await LeaseableAsync(price));

            // Pasife Al leads out of a read that does not come.
            Assert.True((await SetActiveAsync(a.TenantId, second, active: false)).Succeeded);
            Assert.Equal((ConnectionStatus.Disabled, (string?)null), await StateAsync(second));
            Assert.True(await AdvanceAsync(a.TenantId));
            Assert.True(await LeaseableAsync(price));

            // In a tenant that is not being reopened an activation holds nothing.
            await MarkTestedAsync(a.TenantId, second);
            Assert.True((await SetActiveAsync(a.TenantId, second, active: true)).Succeeded);
            Assert.Equal((ConnectionStatus.Active, (string?)null), await StateAsync(second));
            Assert.Null((await TenantAsync(a.TenantId)).SendHeldSince);
        }
        finally { await CleanupAsync(a); }
    }

    [PostgreSqlFact]
    public async Task A_tenant_closed_while_it_is_reopened_comes_back_the_same_way()
    {
        var a = await SeedAsync("tr-again-a");
        try
        {
            var second = await AddStoreAsync(a.TenantId, PlatformCodes.N11, ConnectionStatus.Verified);
            await CloseAsync(a.TenantId);
            await ReopenAsync(a.TenantId);
            Assert.False(await ReopenAsync(a.TenantId));
            await EndAsync(await TestJobAsync(a.StoreId), "SUCCEEDED");
            await AdvanceAsync(a.TenantId);

            // One store is back, the other one is under test.
            Assert.True(await CloseAsync(a.TenantId));
            Assert.False(await AdvanceAsync(a.TenantId));
            Assert.Null((await TenantAsync(a.TenantId)).SendHeldSince);
            Assert.Equal((ConnectionStatus.Disabled, (string?)null), await StateAsync(a.StoreId));

            Assert.True(await ReopenAsync(a.TenantId));
            await AdvanceAsync(a.TenantId);
            foreach (var store in new[] { a.StoreId, second }) await EndAsync(await TestJobAsync(store), "SUCCEEDED");
            await AdvanceAsync(a.TenantId);
            Assert.Equal((ConnectionStatus.Active, ReopenStates.Reading), await StateAsync(a.StoreId));
            Assert.Equal((ConnectionStatus.Verified, ReopenStates.Reading), await StateAsync(second));
            Assert.False(await AdvanceAsync(a.TenantId));
        }
        finally { await CleanupAsync(a); }
    }

    [PostgreSqlFact]
    public async Task Orders_that_cannot_be_read_for_a_day_are_told_once_and_the_sends_stay_held()
    {
        var a = await SeedAsync("tr-slow-a");
        try
        {
            await CloseAsync(a.TenantId);
            await ReopenAsync(a.TenantId);
            await EndAsync(await TestJobAsync(a.StoreId), "SUCCEEDED");
            await AdvanceAsync(a.TenantId);
            await EndAsync(await OrdersJobAsync(a.StoreId), "DEAD");

            var later = new FixedClock(DateTimeOffset.UtcNow.AddDays(3));
            Assert.False(await AdvanceAsync(a.TenantId, later));
            Assert.False(await AdvanceAsync(a.TenantId, later));

            Assert.NotNull((await TenantAsync(a.TenantId)).SendHeldSince);
            await using var db = fixture.CreateContext();
            Assert.Equal(1, await db.PanelNotifications.CountAsync(x => x.TenantId == a.TenantId && x.Title == "Siparişler okunamadı, gönderim bekliyor"));
        }
        finally { await CleanupAsync(a); }
    }

    // Only what has nothing left but its answer goes on; whatever may send again on its next run is the owner's to start.
    [PostgreSqlFact]
    public async Task What_may_send_again_is_stopped()
    {
        var a = await SeedAsync("tr-again-send-a");
        try
        {
            string Sale(string result, string[] accepted) => JsonSerializer.Serialize(new SaleStatusJobPayload(Guid.CreateVersion7(), ["b"], true, fixture.Now,
                [new SaleStatusUnit("k", "l", ["c"], "c", []) { Result = result, Accepted = accepted }], fixture.Now));
            var unclear = await AddJobAsync(a.TenantId, a.StoreId, InvoicingJobTypes.MarketplaceDelivery, $"{{\"invoiceId\":\"{Guid.CreateVersion7()}\"}}");
            var cancellation = await AddJobAsync(a.TenantId, a.StoreId, InvoicingJobTypes.InvoiceCancellation);
            var confirmed = await AddJobAsync(a.TenantId, a.StoreId, InvoicingJobTypes.MarketplaceDelivery);
            var refusedSale = await AddJobAsync(a.TenantId, a.StoreId, MarketplaceJobTypes.ProductArchive, Sale(SaleStatusUnitResults.Refused, []));
            var askedSale = await AddJobAsync(a.TenantId, a.StoreId, MarketplaceJobTypes.ProductArchive, Sale(SaleStatusUnitResults.Accepted, ["c"]));
            await ExecuteAsync($"UPDATE integration.jobs SET \"LastErrorCode\" = 'DELIVERY_RESULT_UNKNOWN' WHERE \"Id\" = {unclear}");
            await ExecuteAsync($"UPDATE integration.jobs SET \"LastErrorCode\" = 'INVOICE_CANCELLATION_REMOTE_PENDING' WHERE \"Id\" = {cancellation}");
            await ExecuteAsync($"UPDATE integration.jobs SET \"LastErrorCode\" = 'DELIVERY_REMOTE_PENDING' WHERE \"Id\" = {confirmed}");
            await CloseAsync(a.TenantId);
            Assert.True(await ReopenAsync(a.TenantId));

            foreach (var stopped in new[] { unclear, cancellation, refusedSale }) Assert.Equal(JobStatus.Blocked, (await JobAsync(stopped)).Status);
            foreach (var asked in new[] { confirmed, askedSale }) Assert.Equal(JobStatus.Pending, (await JobAsync(asked)).Status);
            var marked = await JobAsync(unclear);
            Assert.Contains(TenantReopening.StoppedDeliveryMark, marked.PayloadJson, StringComparison.Ordinal);
        }
        finally { await CleanupAsync(a); }
    }

    [PostgreSqlFact]
    public async Task A_write_still_running_at_the_reopening_is_waited_for()
    {
        var a = await SeedAsync("tr-running-a");
        try
        {
            var write = await AddJobAsync(a.TenantId, a.StoreId, MarketplaceJobTypes.PriceInventorySync);
            await CloseAsync(a.TenantId);
            await ExecuteAsync($"UPDATE integration.jobs SET \"Status\" = 'LEASED', \"LeaseExpiresAt\" = now() + interval '1 minute' WHERE \"Id\" = {write}");
            Assert.Equal(TenantReopenResult.StillRunning, await TryReopenAsync(a.TenantId));
            Assert.Equal(RecordStatus.Disabled, (await TenantAsync(a.TenantId)).Status);

            await EndAsync(write, "RETRY_SCHEDULED");
            Assert.Equal(TenantReopenResult.Reopened, await TryReopenAsync(a.TenantId));
            Assert.Equal(JobStatus.Blocked, (await JobAsync(write)).Status);
        }
        finally { await CleanupAsync(a); }
    }

    // A store on its way back keeps what is waited for, whatever is done to it; jobs of one that stays passive end as on any passive store.
    [PostgreSqlFact]
    public async Task What_the_owner_does_with_a_store_meanwhile_does_not_end_its_wait()
    {
        var a = await SeedAsync("tr-meanwhile-a");
        try
        {
            var second = await AddStoreAsync(a.TenantId, PlatformCodes.N11, ConnectionStatus.Active);
            var passive = await AddStoreAsync(a.TenantId, PlatformCodes.Shopify, ConnectionStatus.Disabled);
            long passiveVersion;
            await using (var db = fixture.CreateContext()) passiveVersion = await db.PlatformConnections.Where(x => x.Id == passive).Select(x => x.Version).SingleAsync();
            await CloseAsync(a.TenantId);
            await ReopenAsync(a.TenantId);
            // An activation that read the store before the reopening fails on its version.
            await using (var db = fixture.CreateContext()) Assert.NotEqual(passiveVersion, await db.PlatformConnections.Where(x => x.Id == passive).Select(x => x.Version).SingleAsync());

            await EndAsync(await TestJobAsync(a.StoreId), "SUCCEEDED");
            await EndAsync(await TestJobAsync(second), "BLOCKED");
            var ofFailed = await AddJobAsync(a.TenantId, second, MarketplaceJobTypes.OrderSync);
            Assert.False(await LeaseableAsync(ofFailed));
            await AdvanceAsync(a.TenantId);
            Assert.True(await LeaseableAsync(ofFailed));

            // Aktifleştir on a store that is active already.
            await MarkTestedAsync(a.TenantId, a.StoreId);
            Assert.True((await SetActiveAsync(a.TenantId, a.StoreId, active: true)).Succeeded);
            Assert.Equal((ConnectionStatus.Active, ReopenStates.Reading), await StateAsync(a.StoreId));
            // A draft until its next test, and an order read folded into another one: neither has read the orders.
            await ExecuteAsync($"UPDATE integration.platform_connections SET \"Status\" = 'DRAFT' WHERE \"Id\" = {a.StoreId}");
            Assert.False(await AdvanceAsync(a.TenantId));
            await ExecuteAsync($"UPDATE integration.platform_connections SET \"Status\" = 'ACTIVE' WHERE \"Id\" = {a.StoreId}");
            var orders = await OrdersJobAsync(a.StoreId);
            // The read of the store's first activation, long ago, stands for nothing.
            await EndAsync(await AddJobAsync(a.TenantId, a.StoreId, MarketplaceJobTypes.OrderSync, key: $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{a.StoreId:N}:1:orders", createdAt: DateTimeOffset.UtcNow.AddDays(-90)), "SUCCEEDED");
            await EndAsync(orders, "SUCCEEDED");
            await ExecuteAsync($"UPDATE integration.jobs SET \"LastErrorCode\" = {MarketplaceSyncExecutionLock.CoalescedCode} WHERE \"Id\" = {orders}");
            Assert.False(await AdvanceAsync(a.TenantId));
            await ExecuteAsync($"UPDATE integration.jobs SET \"LastErrorCode\" = NULL WHERE \"Id\" = {orders}");
            Assert.True(await AdvanceAsync(a.TenantId));
        }
        finally { await CleanupAsync(a); }
    }

    // The time nobody could ask for an answer does not count toward how long it may take.
    [PostgreSqlFact]
    public async Task The_time_a_tenant_was_closed_is_no_part_of_the_wait_for_an_answer()
    {
        var a = await SeedAsync("tr-wait-a");
        try
        {
            var (now, window) = (fixture.Now, TimeSpan.FromHours(4));
            async Task<bool> OverAsync(TimeSpan sentBefore)
            {
                await using var db = fixture.CreateContext();
                return await TenantReopening.WaitIsOverAsync(db, a.TenantId, now - sentBefore, window, now, CancellationToken.None);
            }
            Assert.False(await OverAsync(TimeSpan.FromHours(3)));
            Assert.True(await OverAsync(TimeSpan.FromHours(5)));

            // Closed for two days, asked again an hour ago.
            await SetTimesAsync(a.TenantId, now.AddHours(-50), null, now.AddHours(-1));
            Assert.False(await OverAsync(TimeSpan.FromHours(52)));
            Assert.True(await OverAsync(TimeSpan.FromHours(54)));
            Assert.False(await OverAsync(TimeSpan.FromHours(5)));
            // Held still: every hour since the closing is left out.
            await SetTimesAsync(a.TenantId, now.AddHours(-50), now.AddHours(-2), null);
            Assert.False(await OverAsync(TimeSpan.FromHours(53)));
            Assert.True(await OverAsync(TimeSpan.FromHours(55)));
        }
        finally { await CleanupAsync(a); }
    }

    private sealed record Seed(Guid TenantId, Guid StoreId);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private async Task<Seed> SeedAsync(string code)
    {
        var tenant = ScheduledPolicyIsolationTests.NewTenant(code);
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();
        }
        return new(tenant.Id, await AddStoreAsync(tenant.Id, PlatformCodes.Trendyol, ConnectionStatus.Active));
    }

    private async Task<Guid> AddStoreAsync(Guid tenantId, string platform, string status)
    {
        var id = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        db.PlatformConnections.Add(new PlatformConnection
        {
            Id = id,
            TenantId = tenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platform,
            Environment = "PRODUCTION",
            DisplayName = $"{platform} test",
            ExternalStoreId = $"tr-{id:N}",
            Status = status,
            ApiVersion = "V1",
            DisabledAt = status == ConnectionStatus.Disabled ? DateTimeOffset.UtcNow.AddDays(-9) : null
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<Guid> AddJobAsync(Guid tenantId, Guid storeId, string type, string payload = "{}", string? key = null, DateTimeOffset? createdAt = null)
    {
        var id = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, storeId, type, payload, key ?? $"tr:{id:N}", Correlation, DateTimeOffset.UtcNow.AddMinutes(-5)) { Id = id, Priority = 1, CreatedAt = createdAt });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<bool> CloseAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return await new TenantLifecycleService(db, TimeProvider.System).CloseAsync(tenantId, Guid.CreateVersion7(), "test", Correlation, CancellationToken.None);
    }

    private async Task<bool> ReopenAsync(Guid tenantId) => await TryReopenAsync(tenantId) == TenantReopenResult.Reopened;

    private async Task<TenantReopenResult> TryReopenAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return await new TenantLifecycleService(db, TimeProvider.System).ReopenAsync(tenantId, Guid.CreateVersion7(), "test", Correlation, CancellationToken.None);
    }

    private async Task<bool> AdvanceAsync(Guid tenantId, TimeProvider? clock = null)
    {
        await using var db = fixture.CreateContext();
        var configuration = new ConfigurationBuilder().Build();
        clock ??= TimeProvider.System;
        return await new TenantReopeningService(db, new FullStockReconcileService(db, clock, configuration), clock, configuration, NullLogger<TenantReopeningService>.Instance).AdvanceAsync(tenantId, CancellationToken.None);
    }

    private async Task<ServiceResult<ConnectionView>> SetActiveAsync(Guid tenantId, Guid storeId, bool active)
    {
        await using var db = fixture.CreateContext();
        var protection = new EphemeralDataProtectionProvider();
        var version = await db.PlatformConnections.AsNoTracking().Where(x => x.Id == storeId).Select(x => x.Version).SingleAsync();
        return await new MarketplaceConnectionService(db, new CursorCodec(protection, TimeProvider.System), protection, fixture.TokenHasher, TimeProvider.System, new ConfigurationBuilder().Build())
            .SetActiveAsync(tenantId, storeId, version, active, CancellationToken.None);
    }

    // The outcome a passed Bağlantıyı Test Et leaves.
    private async Task MarkTestedAsync(Guid tenantId, Guid storeId)
    {
        await using var db = fixture.CreateContext();
        var store = await db.PlatformConnections.SingleAsync(x => x.Id == storeId);
        store.LastSuccessAt = DateTimeOffset.UtcNow;
        store.BumpVersion();
        if (!await db.PlatformCapabilities.AnyAsync(x => x.ConnectionId == storeId))
            db.PlatformCapabilities.Add(new PlatformCapability { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = storeId, Code = MarketplaceCapabilities.ConnectionTest, SupportLevel = CapabilitySupportLevel.Supported, Environment = store.Environment, StoreScope = store.ExternalStoreId, ApiVersion = "V1", Version = 1 });
        await db.SaveChangesAsync();
    }

    private async Task<Guid> TestJobAsync(Guid storeId)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.AsNoTracking().Where(x => x.ConnectionId == storeId && x.JobDedupKey.StartsWith(TenantReopeningService.TestKeyPrefix)).OrderByDescending(x => x.CreatedAt).Select(x => x.Id).FirstAsync();
    }

    private async Task<Guid> OrdersJobAsync(Guid storeId)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.AsNoTracking().Where(x => x.ConnectionId == storeId && x.JobDedupKey.StartsWith(MarketplaceJobTypes.ActivationBootstrapPrefix) && x.JobDedupKey.EndsWith(":orders"))
            .OrderByDescending(x => x.CreatedAt).Select(x => x.Id).FirstAsync();
    }

    private Task EndAsync(Guid jobId, string status) =>
        ExecuteAsync($"UPDATE integration.jobs SET \"Status\" = {status}, \"CompletedAt\" = now(), \"LeaseTokenHash\" = NULL, \"LeaseExpiresAt\" = NULL WHERE \"Id\" = {jobId}");

    // Whether the queue gives the job to a worker now; the lease is taken back.
    private async Task<bool> LeaseableAsync(Guid jobId)
    {
        var before = await JobAsync(jobId);
        await using var db = fixture.CreateContext();
        var leased = await JobLeases.For(db, fixture.TokenHasher, TimeProvider.System).TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, onlyJobId: jobId);
        if (leased is null) return false;
        await ExecuteAsync($"DELETE FROM integration.job_attempts WHERE \"JobId\" = {jobId}");
        await ExecuteAsync($"UPDATE integration.jobs SET \"Status\" = 'PENDING', \"AttemptCount\" = {before.AttemptCount}, \"LeaseTokenHash\" = NULL, \"LeaseExpiresAt\" = NULL WHERE \"Id\" = {jobId}");
        return true;
    }

    private async Task<IntegrationJob> JobAsync(Guid id)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == id);
    }

    private async Task<Tenant> TenantAsync(Guid id)
    {
        await using var db = fixture.CreateContext();
        return await db.Tenants.AsNoTracking().SingleAsync(x => x.Id == id);
    }

    private async Task<(string Status, string? ReopenState)> StateAsync(Guid storeId)
    {
        await using var db = fixture.CreateContext();
        var store = await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == storeId);
        return (store.Status, store.ReopenState);
    }

    private async Task SetTimesAsync(Guid tenantId, DateTimeOffset? closedAt, DateTimeOffset? heldSince, DateTimeOffset? releasedAt)
    {
        await using var db = fixture.CreateContext();
        await db.Tenants.Where(x => x.Id == tenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.ClosedAt, closedAt).SetProperty(x => x.SendHeldSince, heldSince).SetProperty(x => x.SendReleasedAt, releasedAt));
    }

    private async Task ExecuteAsync(FormattableString sql)
    {
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(sql);
    }

    private async Task CleanupAsync(params Seed[] seeds)
    {
        var tenants = seeds.Select(seed => seed.TenantId).ToArray();
        await ExecuteAsync($"DELETE FROM integration.job_attempts WHERE \"TenantId\" = ANY({tenants})");
        await ExecuteAsync($"DELETE FROM integration.outbox_events WHERE \"TenantId\" = ANY({tenants})");
        await ExecuteAsync($"DELETE FROM integration.jobs WHERE \"TenantId\" = ANY({tenants})");
        await ExecuteAsync($"DELETE FROM integration.connection_sync_policies WHERE \"TenantId\" = ANY({tenants})");
        await using var db = fixture.CreateContext();
        await db.SyncCursors.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.PlatformCapabilities.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
    }
}
