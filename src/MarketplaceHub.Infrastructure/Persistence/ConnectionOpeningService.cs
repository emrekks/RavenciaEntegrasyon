using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// Typing the keys is the whole job (owner, 31 Dec 2026: "test etmesini ve aktifleştirmesini manuel değil otomatik yapsın"): the connection is
// tested with the request that saves them and opened when the test passes. What could not be finished there (the marketplace was down, it had
// not granted the panel its access yet, the server went down in between) the scheduler leader leads on (AdvanceAsync): the retests of a draft
// are ScheduledJobProducer.RetestTransientDraftsAsync's, the opening after a passed one is here. One its owner switched off or hid is not opened.
public sealed class ConnectionOpeningService(AppDbContext db, IMarketplaceConnectionService connections, IConnectionTestInlineRunner tests,
    FirstSendService firstSends, ConnectionAuditTrail audit, TimeProvider timeProvider, ILogger<ConnectionOpeningService> logger)
{
    // The connections of the open tenants with a step to take; none on a usual day.
    public static async Task<IReadOnlyList<(Guid TenantId, Guid ConnectionId)>> DueAsync(AppDbContext db, CancellationToken cancellationToken) =>
        [.. (await db.PlatformConnections.AcrossTenants("PlatformConnection@ConnectionOpeningService.DueAsync").AsNoTracking().OfOpenTenants(db)
            .Where(x => x.Status == ConnectionStatus.Verified && x.OpeningState != null || x.Status == ConnectionStatus.Active && x.FirstSendState != null && x.FirstSendState != FirstSendStates.Off)
            .Select(x => new { x.TenantId, x.Id }).ToListAsync(cancellationToken)).Select(x => (x.TenantId, x.Id))];

    // Runs in a scope of the tenant (CreateTenantScope).
    public async Task AdvanceAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => new { x.Status, x.OpeningState, x.DisplayName, x.PlatformCode }).SingleOrDefaultAsync(cancellationToken);
        if (connection is null) return;
        if (connection is { Status: ConnectionStatus.Active }) { await firstSends.AdvanceAsync(tenantId, connectionId, cancellationToken); return; }
        if (connection is not { Status: ConnectionStatus.Verified, OpeningState: not null }) return;
        var opened = await OpenAsync(tenantId, connectionId, null, $"connection-opening:{connectionId:N}", cancellationToken);
        // It waits for its turn (ManualReadWait) or somebody changed it meanwhile: the next pass tries again.
        if (opened is not { Succeeded: true, Value: { Status: ConnectionStatus.Active } view })
        {
            logger.LogInformation("Connection {ConnectionId} passed its test and could not be opened yet ({Code})", connectionId, opened?.Error?.Code);
            return;
        }
        var reads = ActiveIntegrationScope.IsMarketplace(view.PlatformCode) ? " Siparişler okunmaya başladı; ürünleri Ürünler sayfasından çekebilirsiniz." : "";
        await ServerNotices.WriteAsync(db, new ServerNotices.Notice(tenantId, $"{ReactivationCatchUpPolicy.KeyPrefix}connected:{connectionId:N}:{view.Version}",
            PanelNotificationSeverities.Success, "CONNECTION", $"{view.DisplayName} bağlandı",
            $"Bağlantı bilgileri doğrulandı ve mağaza kendiliğinden açıldı.{reads}", $"/integrations?baglanti={connectionId}",
            ReactivationCatchUpPolicy.ConnectionActionLabel, view.PlatformCode, view.DisplayName, At: timeProvider.GetUtcNow()), ServerNotices.Repeat.Keep, cancellationToken);
    }

    // Opens a connection whose test passed. Null: it is not one that waits to be opened.
    public async Task<ServiceResult<ConnectionView>?> OpenAsync(Guid tenantId, Guid connectionId, Guid? actorUserId, string correlationId, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var before = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => new { x.Status, x.Version }).SingleOrDefaultAsync(cancellationToken);
        if (before is not { Status: ConnectionStatus.Draft or ConnectionStatus.Verified }) return null;
        ServiceResult<ConnectionView> opened;
        try
        {
            opened = await connections.SetActiveAsync(tenantId, connectionId, before.Version, active: true, cancellationToken);
        }
        catch (DbUpdateException exception)
        {
            // Another save (a test, the scheduler's default rows) came in between. Nothing was kept of this one.
            logger.LogInformation(exception, "Connection {ConnectionId} changed while it was being opened", connectionId);
            db.ChangeTracker.Clear();
            return ServiceResult<ConnectionView>.Fail("CONCURRENCY_CONFLICT", "Bağlantı bu sırada değişti; panel birazdan yeniden dener.", 409);
        }
        if (opened is { Succeeded: true, Value: { } view })
            await audit.RecordAsync(tenantId, actorUserId, ConnectionAuditTrail.Activated, connectionId, $"{view.PlatformCode}: durum {before.Status} → {view.Status} (otomatik).", correlationId, CancellationToken.None);
        return opened;
    }

    // The test of the saved keys and, when it passes, the opening.
    public async Task<JobExecutionResult> TestAndOpenAsync(Guid tenantId, Guid connectionId, string platformCode, Guid? actorUserId, string correlationId, CancellationToken cancellationToken)
    {
        var result = await TestAsync(tenantId, connectionId, platformCode, correlationId, cancellationToken);
        if (result.Succeeded) await OpenAsync(tenantId, connectionId, actorUserId, correlationId, cancellationToken);
        return result;
    }

    // Aktifleştir on a connection whose test is missing or older than its passivation: the test is run with it. Failed: the marketplace's answer.
    public async Task<ServiceResult<ConnectionView>> ActivateAsync(Guid tenantId, Guid connectionId, long expectedVersion, string correlationId, CancellationToken cancellationToken)
    {
        var activated = await connections.SetActiveAsync(tenantId, connectionId, expectedVersion, active: true, cancellationToken);
        if (activated.Error?.Code != TestRequiredCode) return activated;
        var platform = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == connectionId && db.PlatformCredentials.Any(key => key.TenantId == tenantId && key.ConnectionId == connectionId && key.RevokedAt == null))
            .Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (platform is null) return ServiceResult<ConnectionView>.Fail("CREDENTIAL_REQUIRED", "Bağlantıyı etkinleştirmek için önce API bilgilerini kaydedin.", 422);
        var result = await TestAsync(tenantId, connectionId, platform, correlationId, cancellationToken);
        db.ChangeTracker.Clear();
        if (!result.Succeeded) return ServiceResult<ConnectionView>.Fail(TestRequiredCode, $"Bağlantı denendi ama açılamadı. {result.ErrorSummary?.WithoutRetryPromise()}".TrimEnd(), 422);
        var version = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.Version).SingleAsync(cancellationToken);
        return await connections.SetActiveAsync(tenantId, connectionId, version, active: true, cancellationToken);
    }

    private Task<JobExecutionResult> TestAsync(Guid tenantId, Guid connectionId, string platformCode, string correlationId, CancellationToken cancellationToken) =>
        tests.RunAsync(tenantId, connectionId, ActiveIntegrationScope.ConnectionTestJob(platformCode), ActiveIntegrationScope.IsMarketplace(platformCode), correlationId, cancellationToken);

    private const string TestRequiredCode = "CONNECTION_TEST_REQUIRED";

    // The answer to a connection just created: tested and opened with it, or kept with what to correct. One without keys (Trendyol and
    // E-Faturam take them in a second step) is returned as it is.
    public async Task<ConnectionView> CheckCreatedAsync(Guid tenantId, ConnectionView created, Guid actorUserId, string correlationId, CancellationToken cancellationToken)
    {
        if (!created.HasCredential) return created;
        JobExecutionResult? result = null;
        try
        {
            result = await TestAndOpenAsync(tenantId, created.Id, created.PlatformCode, actorUserId, correlationId, cancellationToken);
        }
        catch (OperationCanceledException exception)
        {
            // The request's time ran out. The store and its keys are saved: the answer must say so, and the test is run again without the person.
            logger.LogWarning(exception, "The test of new connection {ConnectionId} broke off", created.Id);
            db.ChangeTracker.Clear();
        }
        var after = await connections.GetAsync(tenantId, created.Id, CancellationToken.None);
        return (after.Value ?? created) with { Check = await CheckAsync(tenantId, created.Id, result, CancellationToken.None) };
    }

    // result null: the test broke off.
    private async Task<ConnectionCheckView> CheckAsync(Guid tenantId, Guid connectionId, JobExecutionResult? result, CancellationToken cancellationToken)
    {
        if (result is { Succeeded: true }) return new(true, null, null, [], false);
        var stored = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => new { x.PlatformCode, x.LastErrorCode, x.LastErrorClass }).SingleAsync(cancellationToken);
        var fields = ConnectionCheckFields.For(stored.PlatformCode, stored.LastErrorCode, stored.LastErrorClass);
        var summary = result?.ErrorSummary?.WithoutRetryPromise();
        return new(false, result?.ErrorCode ?? stored.LastErrorCode, string.IsNullOrWhiteSpace(summary) ? "Bağlantı şu an denenemedi." : summary, fields,
            stored.LastErrorCode is null || ConnectionRetestPolicy.RetriesItself(stored.LastErrorCode, stored.LastErrorClass));
    }
}
