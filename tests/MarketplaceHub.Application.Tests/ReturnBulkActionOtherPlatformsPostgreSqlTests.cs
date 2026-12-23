using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Jobs.Handlers;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The bulk return decision on the marketplaces ReturnBulkActionPostgreSqlTests does not seed: Shopify (the whole claim at once),
// Pazarama (its rejection reasons mostly need photos, which the bulk window does not carry) and PTT AVM (decided in its own panel).
[Collection("postgres-integration")]
public sealed class ReturnBulkActionOtherPlatformsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly ReturnDecisionCommand Approve = new("APPROVE", null, null, [], StockLines: null);

    [PostgreSqlTheory]
    [InlineData("SHOPIFY", "APPROVE", null, 2, "OPEN", ReturnClaimStatus.Approved, "1 iade onaylandı.")]
    [InlineData("SHOPIFY", "REJECT", "OTHER", 2, "DECLINED", ReturnClaimStatus.Rejected, "1 iade reddedildi.")]
    [InlineData("PAZARAMA", "APPROVE", null, 1, "APPROVED", ReturnClaimStatus.Approved, "1 iade onaylandı.")]
    [InlineData("PAZARAMA", "REJECT", "10", 1, "REJECTED", ReturnClaimStatus.Rejected, "1 iade reddedildi.")]
    public async Task A_bulk_decision_is_sent_once_for_the_whole_claim_and_told_in_one_notice(string platform, string action, string? reason, int lines, string answer, ReturnClaimStatus status, string message)
    {
        var seed = await SeedAsync("rbo-send", platform, lines);
        var port = new Port(seed.ExternalLineIds, answer);
        try
        {
            var command = action == "APPROVE" ? Approve : new ReturnDecisionCommand("REJECT", reason, "İade paketi boş geldi", []);
            var queued = Assert.Single((await StartAsync(seed, command)).Queued);
            Assert.Equal(JobExecutionResult.Success(), await RunJobAsync(seed, port, queued.JobId));
            // Run again (a worker that died after the send): nothing leaves a second time.
            Assert.Equal(JobExecutionResult.Success(), await RunJobAsync(seed, port, queued.JobId));

            var sent = Assert.Single(port.Commands);
            Assert.Equal(("RBO-CLAIM", action, reason, (string?)null, (ReturnShipmentCommand?)null), (sent.ExternalClaimId, sent.Action, sent.ReasonCode, sent.FinalizedWith, sent.ReturnShipment));
            Assert.Equal(seed.ExternalLineIds, sent.ExternalLineItemIds.Order(StringComparer.Ordinal));
            await using var verify = fixture.CreateContext();
            Assert.Equal(status, (await verify.ReturnClaims.AsNoTracking().SingleAsync(x => x.Id == seed.ClaimId)).Status);
            var decision = await verify.ReturnDecisions.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId);
            Assert.Equal((action, "SUCCEEDED"), (decision.Action, decision.Status));
            Assert.Equal(BackgroundRunItemStatuses.Succeeded, (await verify.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId)).Status);
            var notice = await verify.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId);
            Assert.Equal((PanelNotificationSeverities.Success, message), (notice.Severity, notice.Message));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // The job refuses a Pazarama reason that needs a photo before anything is sent, and the claim still waits.
    [PostgreSqlFact]
    public async Task A_Pazarama_rejection_whose_reason_needs_a_photo_is_not_sent()
    {
        var seed = await SeedAsync("rbo-photo", "PAZARAMA", 1);
        var port = new Port(seed.ExternalLineIds, "REJECTED");
        try
        {
            var queued = Assert.Single((await StartAsync(seed, new("REJECT", "5", "Ürün kullanılmış geldi", []))).Queued);
            Assert.Equal(JobExecutionResult.Success(), await RunJobAsync(seed, port, queued.JobId));
            Assert.Empty(port.Commands);
            await using var verify = fixture.CreateContext();
            var item = await verify.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId);
            Assert.Equal((BackgroundRunItemStatuses.Failed, "VALIDATION_FAILED"), (item.Status, item.ErrorCode));
            Assert.Equal(ReturnClaimStatus.ActionRequired, (await verify.ReturnClaims.AsNoTracking().SingleAsync(x => x.Id == seed.ClaimId)).Status);
            Assert.Equal(PanelNotificationSeverities.Error, (await verify.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId)).Severity);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // A PTT AVM return is read as completed (its decision is made in PTT AVM's own panel), so no bulk decision is queued for it.
    [PostgreSqlFact]
    public async Task A_PttAvm_return_is_refused_before_anything_is_queued()
    {
        var seed = await SeedAsync("rbo-ptt", "PTTAVM", 1, ReturnClaimStatus.Completed, "Completed");
        try
        {
            var started = await StartAsync(seed, Approve);
            Assert.Null(started.RunId);
            Assert.Empty(started.Queued);
            Assert.Equal("RETURN_ACTION_NOT_ALLOWED", Assert.Single(started.Refused).Code);
            await using var verify = fixture.CreateContext();
            Assert.False(await verify.IntegrationJobs.AnyAsync(x => x.TenantId == seed.TenantId));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    private sealed record Seed(string Code, Guid TenantId, Guid ConnectionId, Guid ClaimId, string[] ExternalLineIds);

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

    private MarketplaceSalesService Sales(AppDbContext db, IReturnPort port) =>
        new(db, new CursorCodec(new EphemeralDataProtectionProvider(), fixture.TimeProvider), WritesOnConfiguration(), null!, null!, port, null!, TimeProvider.System);

    private async Task<long> VersionAsync(Guid claimId)
    {
        await using var db = fixture.CreateContext();
        return await db.ReturnClaims.AsNoTracking().Where(x => x.Id == claimId).Select(x => x.Version).SingleAsync();
    }

    // A test store's claim whose lines all wait for the decision (or are settled, for a status given).
    private async Task<Seed> SeedAsync(string code, string platform, int lineCount, ReturnClaimStatus status = ReturnClaimStatus.ActionRequired, string rawStatus = "REQUESTED")
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..20], DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "STAGE", DisplayName = code, ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}" };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = $"{code}-order", OrderNumber = $"{code}-order", Currency = "TRY", GrossAmount = 100m, NetAmount = 100m, OrderedAt = now.AddDays(-5), LastRemoteModifiedAt = now.AddDays(-5), CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
        var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalClaimId = "RBO-CLAIM", Status = status, RawStatus = rawStatus, LastRemoteModifiedAt = now.AddDays(-1), CreatedAt = now, UpdatedAt = now, Version = 1 };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = MarketplaceExternalWritePolicies.Return, IntervalSeconds = 0, Enabled = true, Version = 1 });
        db.Orders.Add(order);
        db.ReturnClaims.Add(claim);
        var externalLineIds = Enumerable.Range(1, lineCount).Select(index => $"CI-{index}").ToArray();
        foreach (var externalLineId in externalLineIds)
        {
            var orderLine = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = $"OL-{externalLineId}", Sku = $"SKU-{externalLineId}", TitleSnapshot = "İade ürünü", OrderedQuantity = 1m, UnitPrice = 50m, VatRate = 20m, RawStatus = "Delivered" };
            db.OrderLines.Add(orderLine);
            db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, OrderLineId = orderLine.Id, ExternalLineId = externalLineId, Quantity = 1m, RawStatus = rawStatus });
        }
        await db.SaveChangesAsync();
        return new(code, tenant.Id, connection.Id, claim.Id, externalLineIds);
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

    // The marketplace: it takes the decision and reads the claim back in the state it answered; Pazarama's reasons are the adapter's own list.
    private sealed class Port(IReadOnlyList<string> externalLineIds, string answer) : IReturnPort
    {
        public List<ReturnActionCommand> Commands { get; } = [];

        public Task<AdapterResult<ReturnActionResult>> ExecuteAsync(AdapterContext context, ReturnActionCommand command, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            return Task.FromResult(AdapterResult<ReturnActionResult>.Success(new(command.ExternalClaimId, answer, null)));
        }

        public Task<AdapterResult<RemoteReturnClaim>> GetAsync(AdapterContext context, string externalReturnId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<RemoteReturnClaim>.Success(new(externalReturnId, "rbo-order", answer, null, null, null, DateTimeOffset.UtcNow,
                externalLineIds.Select(id => new RemoteReturnLine(id, $"OL-{id}", 1m, RawStatus: answer)).ToList(), "{}")));

        public Task<AdapterResult<IReadOnlyList<ReturnIssueReason>>> IssueReasonsAsync(AdapterContext context, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<IReadOnlyList<ReturnIssueReason>>.Success([new("OTHER", "Diğer", false), .. PazaramaReturnMapper.RejectReasons]));

        public Task<AdapterResult<AdapterPageResult<RemoteReturnClaim>>> PollAsync(AdapterContext context, ReturnPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
