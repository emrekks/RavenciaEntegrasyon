using MarketplaceHub.Infrastructure.Persistence;

namespace MarketplaceHub.Application.Tests;

// ARC-011, F1: the queries the tenant filter shadow saw compile without a TenantId condition in the API and tenant isolation tests
// (10 Dec 2026), each named with the reason it is legitimate. A new pair is a query that lost its tenant condition, or a new path that
// reads on purpose without one: either way it is looked at, and only then listed here. Entity@caller, as the shadow names them.
//   AllTenants   a worker loop, a sweep, a backfill or a monitor that serves every tenant (the F2 all-tenants scope will name these).
//   IdBound      a row found by an id (or joined to rows) that a tenant-filtered query or the lease already gave.
//   BeforeTenant a lookup that is what finds the tenant (a session token, a webhook address) or is filtered by the user.
internal static class TenantFilterShadowKnownPaths
{
    public const string AllTenants = "AllTenants";
    public const string IdBound = "IdBound";
    public const string BeforeTenant = "BeforeTenant";

    internal static readonly Dictionary<string, (string Category, string Reason)> Paths = new(StringComparer.Ordinal)
    {
        ["ApiIdempotencyRecord@ApiIdempotencyRetention.SweepAsync"] = (AllTenants, "The hourly sweep removes expired idempotency records of every tenant."),
        ["AuditLog@SignInDeviceHistory.IsNewDeviceAsync"] = (BeforeTenant, "A user's own sign-in history across workspaces (filtered by the user, not by a tenant)."),
        ["ConnectionSyncPolicy@ScheduledJobProducer.DisableExternalWriteAutomationAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["ConnectionSyncPolicy@ScheduledJobProducer.EnqueueDueAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["ConnectionSyncPolicy@ScheduledJobProducer.EnsureDefaultPoliciesAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["ExternalEffectRecord@ExternalEffectGuard.MarkSentAsync"] = (IdBound, "Effect records of the job in hand, by their ids."),
        ["ExternalEffectRecord@ExternalEffectGuard.SaveAcceptedAsync"] = (IdBound, "Effect records of the job in hand, by their ids."),
        ["ExternalEffectRecord@ExternalEffectSweep.SweepAsync"] = (AllTenants, "The sweep verifies unfinished external effects of every tenant."),
        ["ExternalEffectRecord@MarketplaceSyncExecutionLock.EffectActionAsync"] = (IdBound, "An effect record by its id."),
        ["ExternalEffectRecord@PublicationJobSupersession.SettleCreateEffectsAsync"] = (AllTenants, "The job pass settles stuck create effects of every tenant."),
        ["FileAsset@LeftoverSweep.SweepStagedAsync"] = (AllTenants, "The hourly leftover sweep of stored files."),
        ["FileAsset@ProductMediaArchiveService.RemoveOrphansAsync"] = (AllTenants, "The archive sweep removes copies of pictures whose rows are gone."),
        ["FileAsset@ProductMediaRenditionBackfill.RunAsync"] = (AllTenants, "The worker backfill gives the stored photos of every tenant their thumbnails."),
        ["FileAsset@PurgedFileRetention.SweepAsync"] = (AllTenants, "The hourly leftover sweep of purged files."),
        ["FileAssetArchive@ProductMediaArchiveService.RemoveOrphansAsync"] = (AllTenants, "The archive sweep removes copies of pictures whose rows are gone."),
        ["FullStockReconcileRun@FullStockReconcileRuns.SweepAsync"] = (AllTenants, "The sweep closes stuck reconcile runs of every tenant."),
        ["FullStockReconcileSchedule@FullStockReconcileRuns.SweepAsync"] = (AllTenants, "The sweep closes stuck reconcile runs of every tenant."),
        ["IntegrationJob@ApiHealthProbes.JobQueueAsync"] = (AllTenants, "The health probe looks at the whole installation."),
        ["IntegrationJob@ApiHealthSignalsService.SignalsAsync"] = (IdBound, "Jobs joined to the tenant's own attempts (the attempts carry the tenant condition)."),
        ["IntegrationJob@ApiHealthSignalsService.AttemptsAsync"] = (IdBound, "Jobs joined to the tenant's own attempts (the attempts carry the tenant condition)."),
        ["IntegrationJob@ExternalEffectSweep.SweepAsync"] = (AllTenants, "The sweep verifies unfinished external effects of every tenant."),
        ["IntegrationJob@FailedJobSweep.PagesAsync"] = (AllTenants, "The sweep pages the tenants and connections that have failed jobs."),
        ["IntegrationJob@JobLeaseService.CompleteAsync"] = (IdBound, "A leased job is completed by its own id (the lease holder got it from the queue)."),
        ["IntegrationJob@JobLeaseService.ReapExpiredAsync"] = (AllTenants, "The lease reaper closes expired leases of every tenant."),
        ["IntegrationJob@JobRetentionService.PurgeAsync"] = (AllTenants, "Retention purges finished jobs of every tenant."),
        ["IntegrationJob@MarketplaceJobProcessor.ProcessAsync"] = (IdBound, "The worker reads the job it is running by its own id."),
        ["IntegrationJob@QueueHealthService.LanesAsync"] = (AllTenants, "The queue monitor looks at the whole installation."),
        ["IntegrationJob@ReferenceSnapshotBackfill.QueueMissingAsync"] = (AllTenants, "A pass over every tenant's connections queues the reference snapshots that are missing."),
        ["IntegrationJob@ScheduledJobProducer.DisableExternalWriteAutomationAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["IntegrationJob@ScheduledJobProducer.DisableProductAutomationAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["IntegrationJob@ScheduledJobProducer.EnqueueDueAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["IntegrationJob@ScheduledJobProducer.FailingConnectionsAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["IntegrationJob@ScheduledJobProducer.ReferenceBusyTenantsAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["IntegrationJob@ScheduledReadSupersession.CloseAsync"] = (AllTenants, "The job pass closes superseded scheduled reads of every tenant."),
        ["IntegrationJob@ScheduledReadSupersession.RetryCredentialReviewsAsync"] = (AllTenants, "The job pass closes superseded scheduled reads of every tenant."),
        ["IntegrationJobAcknowledgement@DashboardIntegrationMatrix.QueryAsync"] = (IdBound, "Acknowledgements joined to the tenant's own jobs (the jobs carry the tenant condition)."),
        ["IntegrationJobAcknowledgement@DashboardReadService.OpenFailureCountsAsync"] = (IdBound, "Acknowledgements joined to the tenant's own jobs (the jobs carry the tenant condition)."),
        ["IntegrationJobAcknowledgement@JobOperationsService.CountAsync"] = (IdBound, "Acknowledgements joined to the tenant's own jobs (the jobs carry the tenant condition)."),
        ["IntegrationJobAcknowledgement@JobRetentionService.PurgeAsync"] = (AllTenants, "Retention purges finished jobs of every tenant."),
        ["IntegrationJobAcknowledgement@PriceStockMonitorService.FailedPushesAsync"] = (IdBound, "Acknowledgements joined to the tenant's own jobs (the jobs carry the tenant condition)."),
        ["IntegrationJobAcknowledgement@PriceStockMonitorService.MonitorAsync"] = (IdBound, "Acknowledgements joined to the tenant's own jobs (the jobs carry the tenant condition)."),
        ["IntegrationOutboxEvent@OperationsRealtimeOutbox.MarkPublishedAsync"] = (AllTenants, "The realtime dispatcher publishes outbox events of every tenant."),
        ["IntegrationOutboxEvent@OperationsRealtimeOutbox.ReadDueEventsAsync"] = (AllTenants, "The realtime dispatcher publishes outbox events of every tenant."),
        ["IntegrationOutboxEvent@OperationsRealtimeOutboxRetention.DeleteExpiredPublishedBatchAsync"] = (AllTenants, "The realtime dispatcher publishes outbox events of every tenant."),
        ["JobAttempt@JobLeaseService.CompleteAsync"] = (IdBound, "A leased job is completed by its own id (the lease holder got it from the queue)."),
        ["JobAttempt@JobLeaseService.ReapExpiredAsync"] = (AllTenants, "The lease reaper closes expired leases of every tenant."),
        ["JobAttempt@JobStateMachine.CloseRunningAttemptAsync"] = (IdBound, "The running attempt of a job already in hand, found by the job id."),
        ["OperationalIssue@InstantNotificationService.ResolveQuietCallsRejectedAsync"] = (AllTenants, "A maintenance pass over every tenant's quiet webhook issues."),
        ["OperationalIssue@OperationalIssueAlerts.RaiseAsync"] = (IdBound, "Issues, connections and notices of the issues in hand, by their ids."),
        ["OperationalIssue@OperationalIssueRetentionService.DeleteResolvedAsync"] = (AllTenants, "Retention resolves and deletes issues of every tenant."),
        ["OperationalIssue@OperationalIssueRetentionService.ResolveStaleAsync"] = (AllTenants, "Retention resolves and deletes issues of every tenant."),
        ["MarketplaceVariantLink@ShopifyListingLinkBackfill.EnsureAsync"] = (AllTenants, "A worker backfill over every tenant's live Shopify listings; the link check inside it is correlated to the listing's own tenant."),
        ["Order@OrderBuyerTypes.BackfillAsync"] = (AllTenants, "A maintenance backfill over every tenant's orders."),
        ["Order@OrderCustomerSearchNames.BackfillAsync"] = (AllTenants, "A maintenance backfill over every tenant's orders."),
        ["OrderQuarantineEntry@OrderQuarantineActions.RereadAsync"] = (IdBound, "The row re-read by the id of the entry the same method found with the tenant."),
        ["PanelNotification@OperationalIssueAlerts.RaiseAsync"] = (IdBound, "Issues, connections and notices of the issues in hand, by their ids."),
        ["PlatformConnection@ExternalEffectSweep.SweepAsync"] = (AllTenants, "The sweep verifies unfinished external effects of every tenant."),
        ["PlatformConnection@MarketplaceWebhookService.ReceivingConnectionAsync"] = (BeforeTenant, "A webhook address (public id and route token) names its connection before any tenant is known."),
        ["PlatformConnection@OperationalIssueAlerts.RaiseAsync"] = (IdBound, "Issues, connections and notices of the issues in hand, by their ids."),
        ["PlatformConnection@ReferenceSnapshotBackfill.QueueMissingAsync"] = (AllTenants, "A pass over every tenant's active connections."),
        ["PlatformConnection@ScheduledJobProducer.ConnectionsWithoutPoliciesExistAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["PlatformConnection@ScheduledJobProducer.DisableExternalWriteAutomationAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["PlatformConnection@ScheduledJobProducer.EnsureDefaultPoliciesAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["PlatformConnection@ScheduledJobProducer.LatestQuestionAtAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["PlatformConnection@ScheduledJobProducer.LatestReturnAtAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["PlatformConnection@ScheduledJobProducer.RetestFailedOperationalConnectionsAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["PlatformConnection@ScheduledJobProducer.RetestTransientDraftsAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["PlatformCredential@ConnectionLeftovers.RemoveRevokedCredentialsAsync"] = (AllTenants, "The sweep removes replaced keys of every tenant."),
        ["PlatformCredential@ScheduledJobProducer.RetestFailedOperationalConnectionsAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["PlatformCredential@ScheduledJobProducer.RetestTransientDraftsAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["Product@ProductModelLinks.DeleteModelsWithoutCardsAsync"] = (IdBound, "Models joined to cards by the family id (the cards or models carry the tenant condition)."),
        ["ProductModel@EffectiveCatalog.CardModelCodesAsync"] = (IdBound, "Models joined to the tenant's cards by the family id."),
        ["ProductModel@ProductModelLinks.KeysOfProductsAsync"] = (IdBound, "Models joined to cards by the family id (the cards or models carry the tenant condition)."),
        ["ProductModel@ProductModelLinks.RecomputeUnsavedAttributesAsync"] = (AllTenants, "A maintenance pass over every tenant's unsaved model attributes."),
        ["ProductModel@ProductModelValues.RefreshAllAsync"] = (AllTenants, "A maintenance pass over every tenant that has models."),
        ["SyncCursor@SyncCursorWrites.MarkSuccessAsync"] = (IdBound, "The success time of the cursor rows the caller selected by id."),
        ["ReturnClaim@ReturnCardColumns.RefreshAsync"] = (AllTenants, "A maintenance backfill over every tenant's return claims."),
        ["TenantInvitation@UserManagementEndpoints.WithdrawInvitationAsync"] = (IdBound, "The invitation the same method found with the tenant, deleted by its id."),
        ["TenantInvitation@WorkspaceInvitationEndpoints.AcceptAsync"] = (BeforeTenant, "The invited user's own invitation (filtered by the user: the invitee belongs to no workspace of the inviting tenant yet)."),
        ["TenantInvitation@WorkspaceInvitationEndpoints.DeclineAsync"] = (BeforeTenant, "The invited user's own invitation (filtered by the user: the invitee belongs to no workspace of the inviting tenant yet)."),
        ["UserSession@AuthEndpoints.MfaConfirmAsync"] = (BeforeTenant, "A user's own sessions across workspaces (filtered by the user, not by a tenant)."),
        ["UserSession@AuthEndpoints.RevokeOthersAsync"] = (BeforeTenant, "A user's own sessions across workspaces (filtered by the user, not by a tenant)."),
        ["UserSession@AuthEndpoints.SessionsAsync"] = (BeforeTenant, "A user's own sessions across workspaces (filtered by the user, not by a tenant)."),
        ["UserSession@SessionAuthMiddleware.InvokeAsync"] = (BeforeTenant, "The session is found by its token hash before any tenant is known."),
        ["UserSession@UserManagementEndpoints.RevokeAllSessionsAsync"] = (BeforeTenant, "A user's own sessions across workspaces (filtered by the user, not by a tenant)."),
        ["WebhookSubscription@ScheduledJobProducer.HealthyWebhookConnectionsAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["WebhookSubscription@ShopifyWebhookVerifier.VerifyAsync"] = (BeforeTenant, "A webhook delivery is verified by its connection and subscription ids before any tenant is known."),
    };

    // The shapes the shadow saw from our own production code that no entry names. Queries our tests write themselves (origin: the
    // test assembly) are not judged.
    internal static List<TenantFilterShadow.Entry> UnknownEntries(TenantFilterShadow shadow) => [.. shadow.Entries
        .Where(x => x.AllTenantsReason is null && x.Origin != "MarketplaceHub.Application.Tests" && !Paths.ContainsKey($"{x.Entity}@{x.Caller}"))];

    internal static List<string> Unknown(TenantFilterShadow shadow) => [.. UnknownEntries(shadow).Select(x => $"{x.Entity}@{x.Caller} ({x.Shapes})")];
}
