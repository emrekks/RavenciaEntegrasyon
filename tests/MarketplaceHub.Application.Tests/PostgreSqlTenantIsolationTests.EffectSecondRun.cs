using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The second run of a job whose first run was answered (ExternalEffectGuard): a refused write was not applied, so its record
// is released and the next run sends it again; an accepted one is never sent a second time.
public sealed partial class PostgreSqlTenantIsolationTests
{
    [PostgreSqlFact]
    public async Task EffectSecondRun_ARefusedReturnDecisionIsSentAgain_AndTheAcceptedAnswerSettlesIt()
    {
        const string name = "effect-again-return";
        var tenant = NewTenant(name);
        var connection = NewQuestionConnection(tenant);
        var orderId = Guid.CreateVersion7();
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, $"{name}-order", isReturnClaim: false, fixture.Now);
        var orderLine = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = orderId, ExternalLineId = $"{name}-line", Sku = "SKU-1", TitleSnapshot = "Test ürün", OrderedQuantity = 1, UnitPrice = 100, VatRate = 20, RawStatus = "Delivered" };
        var claim = NewReturnLifecycleClaim(tenant.Id, connection.Id, orderId, Guid.CreateVersion7(), $"{name}-claim", fixture.Now, hasCargo: false);
        claim.Status = ReturnClaimStatus.ActionRequired;
        claim.RawStatus = "WaitingInAction";
        var decision = new ReturnDecision { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, Action = "APPROVE", IdempotencyKey = $"{name}-{Guid.NewGuid():N}", Status = "PENDING", ActorUserId = Guid.CreateVersion7(), CreatedAt = fixture.Now };
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.OrderLines.Add(orderLine);
            seedDb.ReturnClaims.Add(claim);
            seedDb.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, OrderLineId = orderLine.Id, ExternalLineId = $"{name}-line", Quantity = 1, RawStatus = "WaitingInAction" });
            seedDb.ReturnDecisions.Add(decision);
            await seedDb.SaveChangesAsync();
        }
        async Task<JobCompletionKind> RunAsync(EffectReturnPort port)
        {
            await using var db = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, port, null!, null!,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build(), fixture.TimeProvider);
            return (await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnAction, $$"""{"decisionId":"{{decision.Id}}"}""", name, CancellationToken.None)).Kind;
        }
        async Task<ReturnDecision> SavedAsync()
        {
            await using var check = fixture.CreateContext();
            return await check.ReturnDecisions.AsNoTracking().SingleAsync(x => x.Id == decision.Id);
        }
        try
        {
            var refusing = new EffectReturnPort(EffectAnswer("refused"));
            Assert.Equal(JobCompletionKind.Blocked, await RunAsync(refusing));
            Assert.Equal((1, "FAILED"), (refusing.Executions, (await SavedAsync()).Status));

            // Refused again: asked again, and the decision still says so.
            Assert.Equal(JobCompletionKind.Blocked, await RunAsync(refusing));
            Assert.Equal((2, "FAILED"), (refusing.Executions, (await SavedAsync()).Status));

            // Accepted this time: the refusal leaves nothing behind on the decision.
            var accepting = new EffectReturnPort(EffectAnswer("success"));
            Assert.Equal(JobCompletionKind.Succeeded, await RunAsync(accepting));
            var saved = await SavedAsync();
            Assert.Equal((1, "SUBMITTED", null, null), (accepting.Executions, saved.Status, saved.ErrorCode, saved.CompletedAt));
            await using (var check = fixture.CreateContext())
                Assert.NotNull((await check.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).CompletedAt);

            Assert.Equal(JobCompletionKind.Succeeded, await RunAsync(accepting));
            Assert.Equal(1, accepting.Executions);
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.ExternalEffectRecords.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.OperationalIssues.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.ReturnDecisions.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.ReturnLines.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.OrderLines.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteReturnLifecycleTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task EffectSecondRun_AnAcceptedCommonLabelIsOnlyReadAfterwards_NeverMadeAgain()
    {
        var (tenant, connection, _, _, labelJob, attempt) = await SeedEffectPackageAsync("effect-again-label-ok");
        var port = new LabelAgainPort(null);
        try
        {
            Assert.Equal("COMMON_LABEL_PENDING", (await RunLabelAsync(tenant.Id, connection.Id, port, labelJob.PayloadJson)).ErrorCode);
            Assert.Equal((1, 0), (port.Creates, port.Reads));

            // The run the queue starts next carries the payload the first one stored: it asks for the label.
            string stored;
            await using (var check = fixture.CreateContext())
                stored = await check.IntegrationJobs.AsNoTracking().Where(x => x.Id == labelJob.Id).Select(x => x.PayloadJson).SingleAsync();
            Assert.Equal("POLL", JsonSerializer.Deserialize<CommonLabelJobPayload>(stored)!.Phase);
            var read = await RunLabelAsync(tenant.Id, connection.Id, port, stored);
            Assert.Equal((JobCompletionKind.Retry, "COMMON_LABEL_PENDING"), (read.Kind, read.ErrorCode));
            Assert.Equal((1, 1), (port.Creates, port.Reads));

            // The first payload once more: the record of the accepted request stops a second label.
            var again = await RunLabelAsync(tenant.Id, connection.Id, port, labelJob.PayloadJson);
            Assert.Equal((JobCompletionKind.ManualReview, "EXTERNAL_EFFECT_AMBIGUOUS"), (again.Kind, again.ErrorCode));
            Assert.Equal(1, port.Creates);
            await using (var check = fixture.CreateContext())
                Assert.Equal("POLLING", await check.ShipmentDocumentAttempts.AsNoTracking().Where(x => x.Id == attempt.Id).Select(x => x.Status).SingleAsync());
        }
        finally { await CleanupEffectPackageAsync(tenant.Id); }
    }

    [PostgreSqlFact]
    public async Task EffectSecondRun_ARefusedCommonLabelIsAskedForAgain()
    {
        var (tenant, connection, _, _, labelJob, attempt) = await SeedEffectPackageAsync("effect-again-label-no");
        var refusing = new LabelAgainPort(EffectAnswer("refused"));
        var accepting = new LabelAgainPort(null);
        try
        {
            Assert.Equal(JobCompletionKind.Blocked, (await RunLabelAsync(tenant.Id, connection.Id, refusing, labelJob.PayloadJson)).Kind);
            Assert.Equal(JobCompletionKind.Blocked, (await RunLabelAsync(tenant.Id, connection.Id, refusing, labelJob.PayloadJson)).Kind);
            Assert.Equal(2, refusing.Creates);

            Assert.Equal("COMMON_LABEL_PENDING", (await RunLabelAsync(tenant.Id, connection.Id, accepting, labelJob.PayloadJson)).ErrorCode);
            Assert.Equal(1, accepting.Creates);
            await using var check = fixture.CreateContext();
            Assert.Equal("POLLING", await check.ShipmentDocumentAttempts.AsNoTracking().Where(x => x.Id == attempt.Id).Select(x => x.Status).SingleAsync());
            Assert.NotNull((await check.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).CompletedAt);
        }
        finally { await CleanupEffectPackageAsync(tenant.Id); }
    }

    private async Task<JobExecutionResult> RunLabelAsync(Guid tenantId, Guid connectionId, IOrderPort port, string payload)
    {
        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, port, null!, null!, null!, null!, null!,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build(), fixture.TimeProvider);
        return await processor.ProcessAsync(tenantId, connectionId, MarketplaceJobTypes.CommonLabel, payload, "effect-second-run", CancellationToken.None);
    }

    // Answers a label creation with the given refusal (null: accepted); the label itself is not ready yet when it is read.
    private sealed class LabelAgainPort(AdapterError? answer) : IOrderPort
    {
        public int Creates { get; private set; }
        public int Reads { get; private set; }

        public Task<AdapterResult<bool>> CreateCommonLabelAsync(AdapterContext context, CommonLabelRequest request, CancellationToken cancellationToken)
        {
            Creates++;
            return Task.FromResult(answer is null ? AdapterResult<bool>.Success(true) : AdapterResult<bool>.Failure(answer));
        }

        public Task<AdapterResult<CommonLabelDocument>> GetCommonLabelAsync(AdapterContext context, string cargoTrackingNumber, CancellationToken cancellationToken, string format = "ZPL")
        {
            Reads++;
            return Task.FromResult(AdapterResult<CommonLabelDocument>.Failure(new AdapterError(AdapterErrorClass.NotFound, "TRENDYOL_LABEL_NOT_FOUND", "Etiket hazır değil.", 404, null, null)));
        }

        public Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemoteCargoCompany>>> GetChangeableCargoCompaniesAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemotePackageableLine>>> GetPackageableLineItemsAsync(AdapterContext context, string externalLineItemId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<PackageActionResult>> ExecutePackageActionAsync(AdapterContext context, PackageActionCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CreateOrderPackageResult>> CreateOrderPackageAsync(AdapterContext context, CreateOrderPackageCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<StageTestOrderResult>> CreateStageTestOrderAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
