using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs.Handlers;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The bulk return decision in the background (owner, 17 Dec 2026; review Z1-Z11): each return's job sends exactly what the
// instant decision sends, never twice, only while the claim still looks as the owner approved it, and the run ends with one notice.
[Collection("postgres-integration")]
public sealed class ReturnBulkActionPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly ReturnDecisionCommand Approve = new("APPROVE", null, null, [], StockLines: null);

    [PostgreSqlFact]
    public async Task The_job_sends_exactly_what_the_instant_decision_sends_and_the_run_ends_with_one_notice()
    {
        var instant = await SeedAsync("rb-inst");
        var bulk = await SeedAsync("rb-bulk");
        var instantPort = new Port(instant.ExternalLineIds);
        var bulkPort = new Port(bulk.ExternalLineIds);
        try
        {
            var instantCommand = Approve with { StockLines = [new(instant.LineIds[1], 1m)] };
            await using (var db = fixture.CreateContext())
                Assert.Null((await Sales(db, instantPort).ProcessReturnActionInstantAsync(instant.TenantId, Guid.NewGuid(), instant.ClaimId, await VersionAsync(instant.ClaimId),
                    instantCommand, "rb-inst:approve", "rb-inst", CancellationToken.None)).Error);

            var started = await StartAsync(bulk, Approve with { StockLines = [new(bulk.LineIds[1], 1m)] });
            var queued = Assert.Single(started.Queued);
            Assert.Equal(JobExecutionResult.Success(), await RunJobAsync(bulk, bulkPort, queued.JobId));

            var sent = Assert.Single(bulkPort.Commands);
            var expected = Assert.Single(instantPort.Commands);
            Assert.Equal((expected.ExternalClaimId, expected.Action, expected.ReasonCode, expected.Explanation, expected.FinalizedWith, expected.ReturnShipment),
                (sent.ExternalClaimId, sent.Action, sent.ReasonCode, sent.Explanation, sent.FinalizedWith, sent.ReturnShipment));
            // The same lines (the instant decision orders them by the panel's own line ids, which differ between the two seeds).
            Assert.Equal(expected.ExternalLineItemIds.Order(StringComparer.Ordinal), sent.ExternalLineItemIds.Order(StringComparer.Ordinal));
            Assert.Equal(ReturnBulkActionPolicy.DecisionKey(queued.ItemId, 0), Assert.Single(bulkPort.Keys));
            await using var verify = fixture.CreateContext();
            Assert.Equal(await OnHandAsync(verify, instant), await OnHandAsync(verify, bulk));
            var item = await verify.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId);
            Assert.Equal((BackgroundRunItemStatuses.Succeeded, (decimal?)1m), (item.Status, item.StockAdded));
            var run = await verify.Set<BackgroundRun>().AsNoTracking().SingleAsync(x => x.Id == started.RunId);
            Assert.Equal(BackgroundRunStatuses.Completed, run.Status);
            var notice = await verify.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == bulk.TenantId);
            Assert.Equal((BackgroundRunPolicy.NoticeKey(run.Id), PanelNotificationSeverities.Success, "Toplu İade Kabulü Tamamlandı", "1 iade onaylandı. Stok 1 adet artırıldı.", (Guid?)null),
                (notice.ClientKey, notice.Severity, notice.Title, notice.Message, notice.UserId));
        }
        finally
        {
            await CleanupAsync(instant.TenantId);
            await CleanupAsync(bulk.TenantId);
        }
    }

    [PostgreSqlFact]
    public async Task A_job_run_again_after_its_send_never_sends_a_second_time()
    {
        var seed = await SeedAsync("rb-twice");
        var port = new Port(seed.ExternalLineIds);
        try
        {
            var queued = Assert.Single((await StartAsync(seed, Approve)).Queued);
            await RunJobAsync(seed, port, queued.JobId);
            // The item is opened again as if the worker had died after the send, before it closed the item.
            await using (var db = fixture.CreateContext())
                await db.Set<BackgroundRunItem>().Where(x => x.Id == queued.ItemId).ExecuteUpdateAsync(x => x.SetProperty(i => i.Status, BackgroundRunItemStatuses.Running).SetProperty(i => i.CompletedAt, (DateTimeOffset?)null));
            Assert.Equal(JobExecutionResult.Success(), await RunJobAsync(seed, port, queued.JobId));
            Assert.Single(port.Commands);
            await using var verify = fixture.CreateContext();
            Assert.Equal(BackgroundRunItemStatuses.Succeeded, (await verify.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId)).Status);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Z2: a request the local quota held back never left: it goes again, under the next attempt's key.
    [PostgreSqlFact]
    public async Task A_send_held_back_by_the_local_quota_goes_again_under_a_new_key()
    {
        var seed = await SeedAsync("rb-quota");
        var port = new Port(seed.ExternalLineIds);
        port.Refusals.Enqueue(new(AdapterErrorClass.RateLimit, "LOCAL_QUOTA_WAIT", "Trendyol istek kotası dolu olduğu için istek gönderilmedi.", 429, TimeSpan.FromSeconds(15), null));
        try
        {
            var queued = Assert.Single((await StartAsync(seed, Approve)).Queued);
            var first = await RunJobAsync(seed, port, queued.JobId);
            Assert.True(first.Continues);
            await using (var db = fixture.CreateContext())
            {
                var waiting = await db.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId);
                Assert.Equal((1, BackgroundRunItemStatuses.Queued), (waiting.Attempt, waiting.Status));
            }
            Assert.Equal(JobExecutionResult.Success(), await RunJobAsync(seed, port, queued.JobId));
            Assert.Equal([ReturnBulkActionPolicy.DecisionKey(queued.ItemId, 0), ReturnBulkActionPolicy.DecisionKey(queued.ItemId, 1)], port.Keys);
            await using var verify = fixture.CreateContext();
            Assert.Equal(BackgroundRunItemStatuses.Succeeded, (await verify.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId)).Status);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Z2: an effect check that inferred "not applied" is never taken as "not sent".
    [PostgreSqlFact]
    public async Task A_decision_an_effect_check_found_not_applied_is_not_sent_again()
    {
        var seed = await SeedAsync("rb-notap");
        var port = new Port(seed.ExternalLineIds);
        try
        {
            var queued = Assert.Single((await StartAsync(seed, Approve)).Queued);
            await using (var db = fixture.CreateContext())
            {
                db.ReturnDecisions.Add(new ReturnDecision
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = seed.TenantId,
                    ClaimId = seed.ClaimId,
                    Action = "APPROVE",
                    IdempotencyKey = ReturnBulkActionPolicy.DecisionKey(queued.ItemId, 0),
                    Status = "FAILED",
                    ErrorCode = "EXTERNAL_EFFECT_NOT_APPLIED",
                    ActorUserId = Guid.NewGuid(),
                    CreatedAt = DateTimeOffset.UtcNow,
                    CompletedAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();
            }
            Assert.Equal(JobExecutionResult.Success(), await RunJobAsync(seed, port, queued.JobId));
            Assert.Empty(port.Commands);
            await using var verify = fixture.CreateContext();
            var item = await verify.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId);
            Assert.Equal((BackgroundRunItemStatuses.Failed, "EXTERNAL_EFFECT_NOT_APPLIED"), (item.Status, item.ErrorCode));
            Assert.Equal(PanelNotificationSeverities.Error, (await verify.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId)).Severity);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Z3: a claim read that only moved the version is no change; a line the marketplace settled meanwhile is.
    [PostgreSqlFact]
    public async Task A_claim_that_changed_after_the_review_is_not_sent_but_a_moved_version_alone_is()
    {
        var moved = await SeedAsync("rb-moved");
        var changed = await SeedAsync("rb-changed");
        var movedPort = new Port(moved.ExternalLineIds);
        var changedPort = new Port(changed.ExternalLineIds);
        try
        {
            var movedItem = Assert.Single((await StartAsync(moved, Approve)).Queued);
            var changedItem = Assert.Single((await StartAsync(changed, Approve)).Queued);
            await using (var db = fixture.CreateContext())
            {
                await db.ReturnClaims.Where(x => x.Id == moved.ClaimId).ExecuteUpdateAsync(x => x.SetProperty(c => c.Version, c => c.Version + 1));
                await db.ReturnLines.Where(x => x.Id == changed.LineIds[2]).ExecuteUpdateAsync(x => x.SetProperty(l => l.RawStatus, "Accepted"));
            }
            await RunJobAsync(moved, movedPort, movedItem.JobId);
            await RunJobAsync(changed, changedPort, changedItem.JobId);
            Assert.Single(movedPort.Commands);
            Assert.Empty(changedPort.Commands);
            await using var verify = fixture.CreateContext();
            var refused = await verify.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == changedItem.ItemId);
            Assert.Equal((BackgroundRunItemStatuses.Failed, ReturnBulkActionPolicy.ChangedSinceReviewCode), (refused.Status, refused.ErrorCode));
            Assert.False(await verify.ReturnDecisions.AnyAsync(x => x.TenantId == changed.TenantId));
        }
        finally
        {
            await CleanupAsync(moved.TenantId);
            await CleanupAsync(changed.TenantId);
        }
    }

    // Z9: the open-subject index refuses the second bulk decision of a return without aborting the request's transaction.
    [PostgreSqlFact]
    public async Task A_return_already_in_a_running_bulk_decision_is_refused_by_the_next_one()
    {
        var seed = await SeedAsync("rb-dup");
        try
        {
            Assert.Single((await StartAsync(seed, Approve)).Queued);
            var second = await StartAsync(seed, Approve);
            Assert.Null(second.RunId);
            Assert.Empty(second.Queued);
            Assert.Equal("RETURN_BULK_IN_PROGRESS", Assert.Single(second.Refused).Code);
            await using var verify = fixture.CreateContext();
            Assert.Equal(1, await verify.Set<BackgroundRun>().CountAsync(x => x.TenantId == seed.TenantId));
            Assert.Equal(1, await verify.IntegrationJobs.CountAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ReturnBulkAction));

            await using var db = fixture.CreateContext();
            var stale = await new ReturnBulkActionService(db, TimeProvider.System).StartAsync(seed.TenantId, Guid.NewGuid(),
                new("APPROVE", [new(seed.ClaimId, 99, "#rb-dup", Approve)]), "rb-dup", CancellationToken.None);
            Assert.Equal("CONCURRENCY_CONFLICT", Assert.Single(stale.Value!.Refused).Code);
            var tooMany = await new ReturnBulkActionService(db, TimeProvider.System).StartAsync(seed.TenantId, Guid.NewGuid(),
                new("APPROVE", [.. Enumerable.Range(0, 51).Select(_ => new ReturnBulkActionItem(Guid.NewGuid(), 1, "#x", Approve))]), "rb-dup", CancellationToken.None);
            Assert.Equal(422, tooMany.Error!.Status);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Z8: a job cancelled before it sent anything closes its item as not sent, and the run ends with exactly one notice.
    [PostgreSqlFact]
    public async Task The_sweep_closes_the_item_of_a_cancelled_job_and_ends_the_run_once()
    {
        var seed = await SeedAsync("rb-sweep");
        try
        {
            var started = await StartAsync(seed, Approve);
            var queued = Assert.Single(started.Queued);
            await using (var db = fixture.CreateContext())
                await db.IntegrationJobs.Where(x => x.Id == queued.JobId).ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, JobStatus.Cancelled));
            await using (var db = fixture.CreateContext())
                await BackgroundRunSweep.SweepAsync(db, TimeProvider.System, CancellationToken.None);
            await using (var db = fixture.CreateContext())
                await BackgroundRunSweep.SweepAsync(db, TimeProvider.System, CancellationToken.None);
            await using var verify = fixture.CreateContext();
            var item = await verify.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId);
            Assert.Equal((BackgroundRunItemStatuses.Failed, "JOB_CANCELLED"), (item.Status, item.ErrorCode));
            Assert.Equal(BackgroundRunStatuses.Completed, (await verify.Set<BackgroundRun>().AsNoTracking().SingleAsync(x => x.Id == started.RunId)).Status);
            var notice = await verify.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId);
            Assert.Equal(("Toplu İade Kabulü Tamamlanamadı", "1 iade onaylanamadı: #rb-sweep (İşlem durduruldu; karar gönderilmedi)."), (notice.Title, notice.Message));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Z5: while the bulk job runs (it may wait for the quota before its request leaves), the effect sweep does not verify
    // its record; once the job no longer runs, it does.
    [PostgreSqlFact]
    public async Task The_effect_sweep_leaves_the_record_of_a_running_bulk_job_alone()
    {
        var seed = await SeedAsync("rb-z5");
        try
        {
            var queued = Assert.Single((await StartAsync(seed, Approve)).Queued);
            var old = DateTimeOffset.UtcNow.AddMinutes(-10);
            await using (var db = fixture.CreateContext())
            {
                db.ExternalEffectRecords.Add(new ExternalEffectRecord
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = seed.TenantId,
                    EffectType = "TRENDYOL_INSTANT_RETURN_ACTION",
                    IdempotencyKey = ReturnBulkActionPolicy.DecisionKey(queued.ItemId, 0),
                    CreatedAt = old,
                    SentAt = old,
                    ConnectionId = seed.ConnectionId,
                    TargetId = seed.ClaimId,
                    Action = "RETURN_APPROVE"
                });
                await db.SaveChangesAsync();
                await db.IntegrationJobs.Where(x => x.Id == queued.JobId).ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, JobStatus.Leased));
            }
            await using (var db = fixture.CreateContext())
            {
                await new ExternalEffectSweep(db, TimeProvider.System).SweepAsync(CancellationToken.None);
                Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ExternalEffectReconcile));
                await db.IntegrationJobs.Where(x => x.Id == queued.JobId).ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, JobStatus.RetryScheduled));
            }
            await using (var db = fixture.CreateContext())
            {
                await new ExternalEffectSweep(db, TimeProvider.System).SweepAsync(CancellationToken.None);
                Assert.True(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ExternalEffectReconcile));
            }
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    private async Task<ReturnBulkActionResult> StartAsync(Seed seed, ReturnDecisionCommand command)
    {
        await using var db = fixture.CreateContext();
        var answer = await new ReturnBulkActionService(db, TimeProvider.System).StartAsync(seed.TenantId, Guid.NewGuid(),
            new(command.Action, [new(seed.ClaimId, await VersionAsync(seed.ClaimId), $"#{seed.Code}", command)]), seed.Code, CancellationToken.None);
        Assert.Null(answer.Error);
        return answer.Value!;
    }

    // The job as the worker runs it: the handler with scopes of its own over the test database and the given port.
    private async Task<JobExecutionResult> RunJobAsync(Seed seed, IReturnPort port, Guid jobId)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => fixture.CreateContext());
        services.AddScoped<IMarketplaceSalesService>(provider => Sales(provider.GetRequiredService<AppDbContext>(), port));
        await using var provider = services.BuildServiceProvider();
        string payload;
        await using (var db = fixture.CreateContext())
            payload = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == jobId).Select(x => x.PayloadJson).SingleAsync();
        var outcome = await new ReturnBulkActionJobHandler(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System)
            .HandleAsync(new JobRequest(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ReturnBulkAction, payload, seed.Code, jobId), CancellationToken.None);
        return outcome.Result;
    }

    private static IConfiguration WritesOnConfiguration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();

    private sealed record Seed(string Code, Guid TenantId, Guid ConnectionId, Guid ClaimId, Guid[] LineIds, string[] ExternalLineIds, Guid[] InventoryItemIds);

    private MarketplaceSalesService Sales(AppDbContext db, IReturnPort port) =>
        new(db, new CursorCodec(new EphemeralDataProtectionProvider(), fixture.TimeProvider), WritesOnConfiguration(), null!, null!, port, null!, TimeProvider.System);

    private async Task<long> VersionAsync(Guid claimId)
    {
        await using var db = fixture.CreateContext();
        return await db.ReturnClaims.AsNoTracking().Where(x => x.Id == claimId).Select(x => x.Version).SingleAsync();
    }

    private static async Task<decimal[]> OnHandAsync(AppDbContext db, Seed seed)
    {
        var items = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToDictionaryAsync(x => x.Id, x => x.OnHand);
        return seed.InventoryItemIds.Select(id => items[id]).ToArray();
    }

    // A Trendyol test store's claim with three waiting lines, each mapped to its own stock row.
    private async Task<Seed> SeedAsync(string code)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..20], DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "STAGE", DisplayName = code, ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}" };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = $"{code}-order", OrderNumber = $"{code}-order", Currency = "TRY", GrossAmount = 300m, NetAmount = 300m, OrderedAt = now.AddDays(-5), LastRemoteModifiedAt = now.AddDays(-5), CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
        var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalClaimId = "RB-CLAIM", Status = ReturnClaimStatus.ActionRequired, RawStatus = "WaitingInAction", LastRemoteModifiedAt = now.AddDays(-1), CreatedAt = now, UpdatedAt = now, Version = 1 };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "İade ürünü", Description = "", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variants = new List<ProductVariant>(); var orderLines = new List<OrderLine>(); var returnLines = new List<ReturnLine>(); var items = new List<InventoryItem>();
        for (var index = 1; index <= 3; index++)
        {
            var sku = $"{code}-SKU-{index}".ToUpperInvariant();
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, SortOrder = index, Sku = sku, SkuNormalized = sku, OptionSignature = $"Beden={index}", CreatedAt = now, UpdatedAt = now, Version = 1 };
            var orderLine = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, VariantId = variant.Id, ExternalLineId = $"OL-{index}", Sku = sku, TitleSnapshot = $"Ürün {index}", OrderedQuantity = 2m, UnitPrice = 50m, VatRate = 20m, RawStatus = "Delivered" };
            variants.Add(variant); orderLines.Add(orderLine);
            returnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, OrderLineId = orderLine.Id, ExternalLineId = $"CI-{index}", Quantity = 2m, RawStatus = "WaitingInAction" });
            items.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 0m, Available = 0m });
        }
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = MarketplaceExternalWritePolicies.Return, IntervalSeconds = 0, Enabled = true, Version = 1 });
        db.Orders.Add(order);
        db.Products.Add(product);
        db.ProductVariants.AddRange(variants);
        db.OrderLines.AddRange(orderLines);
        db.InventoryItems.AddRange(items);
        db.ReturnClaims.Add(claim);
        db.ReturnLines.AddRange(returnLines);
        await db.SaveChangesAsync();
        return new(code, tenant.Id, connection.Id, claim.Id, returnLines.Select(x => x.Id).ToArray(), returnLines.Select(x => x.ExternalLineId).ToArray(), items.Select(x => x.Id).ToArray());
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.Set<BackgroundRunItem>().Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Set<BackgroundRun>().Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PanelNotifications.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.JobAttempts.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AuditLogs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.StockLedgerEntries.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnStockDispositions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnEvidence.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnDecisions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ExternalEffectRecords.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InventoryItems.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ProductVariants.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Products.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ConnectionSyncPolicies.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    // Trendyol as the decision sees it (each claim item has its own status), with the refusals it answers first.
    private sealed class Port(IReadOnlyList<string> externalLineIds) : IReturnPort
    {
        private readonly Dictionary<string, string> statuses = externalLineIds.ToDictionary(id => id, _ => "WaitingInAction", StringComparer.Ordinal);
        public List<ReturnActionCommand> Commands { get; } = [];
        public List<string> Keys { get; } = [];
        public Queue<AdapterError> Refusals { get; } = new();

        public Task<AdapterResult<ReturnActionResult>> ExecuteAsync(AdapterContext context, ReturnActionCommand command, CancellationToken cancellationToken)
        {
            Keys.Add(context.IdempotencyKey);
            if (Refusals.TryDequeue(out var refusal)) return Task.FromResult(AdapterResult<ReturnActionResult>.Failure(refusal));
            Commands.Add(command);
            foreach (var lineId in command.ExternalLineItemIds) statuses[lineId] = command.Action == "APPROVE" ? "Accepted" : "Rejected";
            return Task.FromResult(AdapterResult<ReturnActionResult>.Success(new(command.ExternalClaimId, statuses[command.ExternalLineItemIds[0]], $"op-{Commands.Count}")));
        }

        public Task<AdapterResult<RemoteReturnClaim>> GetAsync(AdapterContext context, string externalReturnId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<RemoteReturnClaim>.Success(new("RB-CLAIM", "rb-order", statuses[externalLineIds[0]], null, null, null, DateTimeOffset.UtcNow,
                externalLineIds.Select(id => new RemoteReturnLine(id, id.Replace("CI-", "OL-", StringComparison.Ordinal), 2m, RawStatus: statuses[id])).ToList(), "{}")));

        public Task<AdapterResult<IReadOnlyList<ReturnIssueReason>>> IssueReasonsAsync(AdapterContext context, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<IReadOnlyList<ReturnIssueReason>>.Success([]));

        public Task<AdapterResult<AdapterPageResult<RemoteReturnClaim>>> PollAsync(AdapterContext context, ReturnPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

}
