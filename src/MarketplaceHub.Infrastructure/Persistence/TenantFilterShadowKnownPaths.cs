using System.Collections.Frozen;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-011, F1: the queries of our own code that the tenant filter shadow (TenantFilterShadow) is known to see compile without a TenantId
// condition, each named with the reason it is legitimate: the one list of the shadow, in production code, so the live log and the tests
// judge a path by the same entries. It decides nothing about a query (no query is changed or refused): it only sorts what the shadow
// counts into KNOWN paths (counted, no warning) and UNKNOWN ones (counted and warned once). A new pair is a query that lost its tenant
// condition, or a new path that reads on purpose without one: either way it is looked at, and only then listed here, with a reason
// (TenantFilterShadowKnownPathsArchitectureTests refuses an entry without one, or one whose method no longer exists).
// Key: Entity@Type.Method, as the shadow names a pair (the type and method that asked, with the compiler's names for async state
// machines and lambdas turned back into the method's own).
// Blind spots (a listed pair is not proof that every query of that method keeps its tenant condition):
//   - The key is Entity@Type.Method, so a query added LATER to the same entity inside a listed method is also counted as known and goes
//     unseen: a change that adds a query to a listed method needs its own look in review. The caller is the INNERMOST frame of our code on
//     the stack, so a helper method stands in for its real caller (e.g. ProductModelLinks.DeleteModelsWithoutCardsAsync, FailedJobSweep.PagesAsync);
//     local functions and lambdas are reduced to their containing method and overloads share one key.
//   - The architecture test only catches a dead entry whose method no longer exists; a method that stays but no longer queries that
//     entity leaves its entry in the list.
//   AllTenants   a worker loop, a sweep, a backfill or a monitor that serves every tenant (it passes the F2 filter through TenantQueryFilter.AcrossTenants).
//   IdBound      a row found by an id (or joined to rows) that a tenant-filtered query or the lease already gave.
//   BeforeTenant a lookup that is what finds the tenant (a session token, a webhook address) or is filtered by the user.
internal static class TenantFilterShadowKnownPaths
{
    public const string AllTenants = "AllTenants";
    public const string IdBound = "IdBound";
    public const string BeforeTenant = "BeforeTenant";

    // Built once and never changed; a lookup is one hash probe.
    internal static readonly FrozenDictionary<string, (string Category, string Reason)> Paths = new Dictionary<string, (string Category, string Reason)>(StringComparer.Ordinal)
    {
        ["ApiIdempotencyRecord@ApiIdempotencyRetention.SweepAsync"] = (AllTenants, "The hourly sweep removes expired idempotency records of every tenant."),
        ["AuditLog@AuthEndpoints.ChangePasswordAsync"] = (BeforeTenant, "The session's own second-factor record, by the session id: written before a workspace was chosen or under the one it had then."),
        ["AuditLog@AuthEndpoints.MfaChallengeAsync"] = (BeforeTenant, "The session's own second-factor record, by the session id, while the session has no workspace yet."),
        ["AuditLog@SignInDeviceHistory.IsNewDeviceAsync"] = (BeforeTenant, "A user's own sign-in history across workspaces (filtered by the user, not by a tenant)."),
        ["BackgroundRun@BackgroundRunSweep.SettleInvoiceRunsAsync"] = (AllTenants, "The background run sweep settles the invoice runs of every tenant."),
        ["BackgroundRun@BackgroundRunSweep.SweepAsync"] = (AllTenants, "The background run sweep ends and removes the runs of every tenant."),
        ["BackgroundRunItem@BackgroundRunSweep.CloseOrphansAsync"] = (AllTenants, "The background run sweep closes the items of every tenant whose job ended."),
        ["BackgroundRunItem@BackgroundRunSweep.RefreshUnknownAsync"] = (AllTenants, "The background run sweep settles the unknown items of every tenant."),
        ["BackgroundRunItem@BackgroundRunSweep.SweepAsync"] = (AllTenants, "The background run sweep ends the runs of every tenant."),
        ["BootstrapState@BootstrapService.RunAsync"] = (BeforeTenant, "The installation's first-owner marker, read before the first tenant exists (the bootstrap makes it)."),
        ["ChannelListingProfile@ApprovalCheckQueue.QueueMissingAsync"] = (AllTenants, "The scheduler's pass finds every tenant's cards that wait for approval without a check; each card's jobs are then read by its tenant."),
        ["ConnectionSyncPolicy@ScheduledJobProducer.DisableExternalWriteAutomationAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["ConnectionSyncPolicy@ScheduledJobProducer.EnqueueDueAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["ConnectionSyncPolicy@ScheduledJobProducer.EnsureDefaultPoliciesAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["ExternalEffectRecord@ExternalEffectGuard.MarkSentAsync"] = (IdBound, "Effect records of the job in hand, by their ids."),
        ["ExternalEffectRecord@ExternalEffectGuard.SaveAcceptedAsync"] = (IdBound, "Effect records of the job in hand, by their ids."),
        ["ExternalEffectRecord@ExternalEffectSweep.SweepAsync"] = (AllTenants, "The sweep verifies unfinished external effects of every tenant."),
        ["ExternalEffectRecord@MarketplaceSyncExecutionLock.EffectActionAsync"] = (IdBound, "An effect record by its id."),
        ["ExternalEffectRecord@PublicationJobSupersession.SettleCreateEffectsAsync"] = (AllTenants, "The job pass settles stuck create effects of every tenant."),
        ["FileAsset@CatalogLookupQueryService.PublicProductMediaTenantAsync"] = (BeforeTenant, "A public picture address names its file by id before any tenant is known."),
        ["FileAsset@LeftoverSweep.SweepStagedAsync"] = (AllTenants, "The hourly leftover sweep of stored files."),
        ["FileAsset@ProductMediaArchiveService.RemoveOrphansAsync"] = (AllTenants, "The archive sweep removes copies of pictures whose rows are gone."),
        ["FileAsset@ProductMediaRenditionBackfill.RunAsync"] = (AllTenants, "The worker backfill gives the stored photos of every tenant their thumbnails."),
        ["FileAsset@PurgedFileRetention.SweepAsync"] = (AllTenants, "The hourly leftover sweep of purged files."),
        ["FileAsset@StuckFileIssue.ReviewAsync"] = (AllTenants, "The leftover sweep closes the stuck-file problem of a tenant that has none left."),
        ["FileAssetArchive@StuckFileIssue.ReviewAsync"] = (AllTenants, "The leftover sweep closes the stuck-file problem of a tenant that has none left."),
        ["OperationalIssue@StuckFileIssue.ReviewAsync"] = (AllTenants, "The leftover sweep looks at the open stuck-file problems of every tenant."),
        ["FileAssetArchive@ProductMediaArchiveService.RemoveOrphansAsync"] = (AllTenants, "The archive sweep removes copies of pictures whose rows are gone."),
        ["FullStockReconcileLine@MarketplaceComparisonRetention.ApplyAsync"] = (AllTenants, "The retention pass removes the old reconcile lines of every tenant."),
        ["FullStockReconcileRun@FullStockReconcileRuns.SweepAsync"] = (AllTenants, "The sweep closes stuck reconcile runs of every tenant."),
        ["FullStockReconcileSchedule@FullStockReconcileRuns.StartScheduleAsync"] = (IdBound, "The schedule row found by its own id after the tenant lock of the slot that is starting."),
        ["FullStockReconcileSchedule@FullStockReconcileRuns.SweepAsync"] = (AllTenants, "The sweep closes stuck reconcile runs of every tenant."),
        ["IntegrationJob@ApiHealthProbes.JobQueueAsync"] = (AllTenants, "The health probe looks at the whole installation."),
        ["IntegrationJob@ApiHealthSignalsService.AttemptsAsync"] = (IdBound, "Jobs joined to the tenant's own attempts (the attempts carry the tenant condition)."),
        ["IntegrationJob@ApiHealthSignalsService.SignalsAsync"] = (IdBound, "Jobs joined to the tenant's own attempts (the attempts carry the tenant condition)."),
        ["IntegrationJob@BackgroundRunSweep.CloseOrphansAsync"] = (AllTenants, "The background run sweep closes the items of every tenant whose job ended."),
        ["IntegrationJob@ExternalEffectReviewClosure.CloseAsync"] = (AllTenants, "The effect sweep closes the waiting checks of every tenant whose action's outcome showed later."),
        ["IntegrationJob@ExternalEffectSweep.SweepAsync"] = (AllTenants, "The sweep verifies unfinished external effects of every tenant."),
        ["IntegrationJob@FailedJobSweep.PagesAsync"] = (AllTenants, "The sweep pages the tenants and connections that have failed jobs."),
        ["IntegrationJob@JobFailureAlerts.RaiseAsync"] = (AllTenants, "The failure alert pass reads the stopped jobs of every tenant (OpenJobFailures.QueryAllTenants)."),
        ["IntegrationJob@JobLeaseService.CompleteAsync"] = (IdBound, "A leased job is completed by its own id (the lease holder got it from the queue)."),
        ["IntegrationJob@JobLeaseService.ReapExpiredAsync"] = (AllTenants, "The lease reaper closes expired leases of every tenant."),
        ["IntegrationJob@JobRetentionService.PurgeAsync"] = (AllTenants, "Retention purges finished jobs of every tenant."),
        ["IntegrationJob@MarketplaceJobProcessor.ProcessAsync"] = (IdBound, "The worker reads the job it is running by its own id."),
        ["IntegrationJob@PriceStockService.OrderFreshnessWaitAsync"] = (IdBound, "The job in hand, read by its own id."),
        ["IntegrationJob@ProductMediaArchiveService.CatalogueJobWaitsAsync"] = (AllTenants, "The picture archive yields its catalogue-lane slot when any tenant's catalogue job waits for it: the lane is the installation's."),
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
        ["IntegrationJobAcknowledgement@JobFailureAlerts.RaiseAsync"] = (AllTenants, "The failure alert pass reads the stopped jobs of every tenant (OpenJobFailures.QueryAllTenants)."),
        ["IntegrationJobAcknowledgement@JobOperationsService.CountAsync"] = (IdBound, "Acknowledgements joined to the tenant's own jobs (the jobs carry the tenant condition)."),
        ["IntegrationJobAcknowledgement@JobRetentionService.PurgeAsync"] = (AllTenants, "Retention purges finished jobs of every tenant."),
        ["IntegrationJobAcknowledgement@OperationalIssueService.AcknowledgeOnceAsync"] = (IdBound, "The \"not marked\" test of OpenJobFailures.Query, correlated to each job by its id (the jobs and the issue carry the tenant condition)."),
        ["IntegrationJobAcknowledgement@OperationalIssueService.ResolveOnceAsync"] = (IdBound, "The \"not marked\" test of OpenJobFailures.Query, correlated to each job by its id (the jobs and the issue carry the tenant condition)."),
        ["IntegrationJobAcknowledgement@OperationalIssueSync.SyncJobsAsync"] = (IdBound, "Acknowledgements joined to the failed jobs of the pass (the jobs carry the pass's tenant scope)."),
        ["IntegrationJobAcknowledgement@PriceStockMonitorService.FailedPushesAsync"] = (IdBound, "Acknowledgements joined to the tenant's own jobs (the jobs carry the tenant condition)."),
        ["IntegrationJobAcknowledgement@PriceStockMonitorService.MonitorAsync"] = (IdBound, "Acknowledgements joined to the tenant's own jobs (the jobs carry the tenant condition)."),
        ["IntegrationOutboxEvent@OperationsRealtimeOutbox.ReadDueEventsAsync"] = (AllTenants, "The realtime dispatcher publishes outbox events of every tenant."),
        ["IntegrationOutboxEvent@OperationsRealtimeOutboxRetention.DeleteExpiredPublishedBatchAsync"] = (AllTenants, "The realtime dispatcher publishes outbox events of every tenant."),
        ["JobAttempt@JobLeaseService.CompleteAsync"] = (IdBound, "A leased job is completed by its own id (the lease holder got it from the queue)."),
        ["JobAttempt@JobLeaseService.ReapExpiredAsync"] = (AllTenants, "The lease reaper closes expired leases of every tenant."),
        ["JobAttempt@JobStateMachine.CloseRunningAttemptAsync"] = (IdBound, "The running attempt of a job already in hand, found by the job id."),
        ["MarketplaceComparisonRow@MarketplaceComparisonRetention.ApplyAsync"] = (AllTenants, "The retention pass removes finished comparison runs and their rows of every tenant, by run id."),
        ["MarketplaceComparisonRun@MarketplaceComparisonJob.RunAsync"] = (IdBound, "The run in hand, read by its own id (the run was found with the tenant a line earlier)."),
        ["MarketplaceComparisonRun@MarketplaceComparisonRetention.ApplyAsync"] = (AllTenants, "The retention pass removes finished comparison runs and their rows of every tenant, by run id."),
        ["MarketplaceComparisonSamePage@MarketplaceComparisonRetention.ApplyAsync"] = (AllTenants, "The retention pass removes finished comparison runs and their rows of every tenant, by run id."),
        ["MarketplaceVariantLink@ShopifyListingLinkBackfill.EnsureAsync"] = (AllTenants, "A worker backfill over every tenant's live Shopify listings; the link check inside it is correlated to the listing's own tenant."),
        ["OperationalIssue@ExternalEffectIssues.CloseSettledAsync"] = (AllTenants, "The effect sweep closes the problem records of every tenant whose reason is gone."),
        ["OperationalIssue@InstantNotificationService.ResolveQuietCallsRejectedAsync"] = (AllTenants, "A maintenance pass over every tenant's quiet webhook issues."),
        ["OperationalIssue@OperationalIssueAlerts.RaiseAsync"] = (IdBound, "Issues, connections and notices of the issues in hand, by their ids."),
        ["OperationalIssue@OperationalIssueRetentionService.DeleteResolvedAsync"] = (AllTenants, "Retention resolves and deletes issues of every tenant."),
        ["OperationalIssue@OperationalIssueRetentionService.RefreshOpenDifferencesAsync"] = (AllTenants, "The daily upkeep renews the summary of every tenant's open nightly differences."),
        ["OperationalIssue@OperationalIssueRetentionService.ResolveStaleAsync"] = (AllTenants, "Retention resolves and deletes issues of every tenant."),
        ["Order@OrderBuyerTypes.BackfillAsync"] = (AllTenants, "A maintenance backfill over every tenant's orders."),
        ["Order@OrderCustomerSearchNames.BackfillAsync"] = (AllTenants, "A maintenance backfill over every tenant's orders."),
        ["Order@ReturnIngestionService.ReturnStateAsync"] = (IdBound, "The order of a return claim found with the tenant, joined by the claim's order id."),
        ["OrderQuarantineEntry@OrderQuarantineActions.RereadAsync"] = (IdBound, "The row re-read by the id of the entry the same method found with the tenant."),
        ["PanelNotification@OperationalIssueAlerts.RaiseAsync"] = (IdBound, "Issues, connections and notices of the issues in hand, by their ids."),
        ["PlatformConnection@EfaturamConnectionTest.FindAsync"] = (BeforeTenant, "The worker's diagnostic command names an e-invoice connection by its public id before any tenant is known."),
        ["PlatformConnection@ExternalEffectSweep.SweepAsync"] = (AllTenants, "The sweep verifies unfinished external effects of every tenant."),
        ["PlatformConnection@InstantNotificationService.ReactivatePassiveAsync"] = (AllTenants, "The hourly webhook upkeep walks the active registrations of every tenant."),
        ["PlatformConnection@InstantNotificationService.StillOpenAsync"] = (IdBound, "The connection joined to the registration the same call found with the tenant, by id."),
        ["PlatformConnection@MarketplaceWebhookService.ReceivingConnectionAsync"] = (BeforeTenant, "A webhook address (public id and route token) names its connection before any tenant is known."),
        ["PlatformConnection@WebhookRouteLookup.ReceivingTenantAsync"] = (BeforeTenant, "A webhook address (public id and route token) names its connection before any tenant is known."),
        ["PlatformConnection@MarketplaceWebhookVerifier.VerifyAsync"] = (BeforeTenant, "A webhook delivery names its connection by id before any tenant is known."),
        ["PlatformConnection@OfferWriteStateSeeder.RunAsync"] = (AllTenants, "The worker start-up seeding walks the connections of every tenant."),
        ["PlatformConnection@OperationalIssueAlerts.RaiseAsync"] = (IdBound, "Issues, connections and notices of the issues in hand, by their ids."),
        ["PlatformConnection@ReadWarmupTenants.ListAsync"] = (AllTenants, "The API's start-up warm-up lists the first few tenants with a working store (ids only); each warmed read then runs with its tenant."),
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
        ["PriceStockSendLog@PriceStockSendLogRepair.RunAsync"] = (AllTenants, "The repair pass settles old submitted send log rows of every tenant."),
        ["Product@ProductModelLinks.DeleteModelsWithoutCardsAsync"] = (IdBound, "Models joined to cards by the family id (the cards or models carry the tenant condition)."),
        ["Product@ProductModelScan.TenantsAsync"] = (AllTenants, "The scan lists the tenants that have cards or models."),
        ["ProductModel@EffectiveCatalog.CardModelCodesAsync"] = (IdBound, "Models joined to the tenant's cards by the family id."),
        ["ProductModel@ProductModelLinks.KeysOfProductsAsync"] = (IdBound, "Models joined to cards by the family id (the cards or models carry the tenant condition)."),
        ["ProductModel@ProductModelSavedValues.RecomputeUnsavedAttributesAsync"] = (AllTenants, "A maintenance pass over every tenant's unsaved model attributes."),
        ["ProductModel@ProductModelScan.TenantsAsync"] = (AllTenants, "The scan lists the tenants that have cards or models."),
        ["ProductModel@ProductModelValues.AlignStaleAsync"] = (AllTenants, "A maintenance pass lists the tenants that have models, then reconciles each tenant on its own."),
        ["ProductModel@ProductModelValues.RefreshAllAsync"] = (AllTenants, "A maintenance pass over every tenant that has models."),
        ["PushDevice@PushDeviceStore.PurgeAsync"] = (AllTenants, "Retention removes the phones of every tenant that were not seen for 180 days."),
        ["PushDevice@PushDeviceStore.RemoveByTokenAsync"] = (BeforeTenant, "Signing out on a phone removes it by its own token, with or without a live session."),
        ["PushDevice@PushSender.RunPassAsync"] = (AllTenants, "The push sender lists the tenants that have a phone; every other read of a pass carries the tenant."),
        ["PushDevice@PushDeviceStore.RemoveForSessionsAsync"] = (BeforeTenant, "Ending a user's sessions, by the user or by an administrator, removes the phones those sessions registered (filtered by the user and the sessions)."),
        ["PushDevice@PushDeviceStore.RemoveForUserAsync"] = (BeforeTenant, "A changed password removes the user's own phones in every workspace (filtered by the user, not by a tenant); a disabled membership names its tenant."),
        ["ReturnClaim@ReturnCardColumns.RefreshAsync"] = (AllTenants, "A maintenance backfill over every tenant's return claims."),
        ["ReturnClaim@ReturnCardColumns.StaleTenantsAsync"] = (AllTenants, "A maintenance pass lists the tenants that have return claims, then reads each tenant's lines with its condition."),
        ["ReturnClaim@ReturnDecisionService.SettleInstantDecisionAsync"] = (IdBound, "Entry(claim).ReloadAsync in the retry: the claim this request read with the tenant (CheckInstantDecisionAsync), re-read by its key."),
        ["ReturnDecision@ReturnDecisionService.SettleInstantDecisionAsync"] = (IdBound, "Entry(decision).ReloadAsync in the retry: the decision this request created with the tenant, re-read by its key."),
        ["SyncCursor@FailedJobSweep.PagesAsync"] = (AllTenants, "The sweep reads the cursors of the connections it just listed (any tenant when the sweep is not scoped), keyed by tenant and connection."),
        ["SyncCursor@SyncCursorWrites.MarkSuccessAsync"] = (IdBound, "The success time of the cursor rows the caller selected by id."),
        ["TenantInvitation@UserManagementEndpoints.WithdrawInvitationAsync"] = (IdBound, "The invitation the same method found with the tenant, deleted by its id."),
        ["TenantInvitation@WorkspaceInvitationEndpoints.AcceptAsync"] = (BeforeTenant, "The invited user's own invitation (filtered by the user: the invitee belongs to no workspace of the inviting tenant yet)."),
        ["TenantInvitation@WorkspaceInvitationEndpoints.DeclineAsync"] = (BeforeTenant, "The invited user's own invitation (filtered by the user: the invitee belongs to no workspace of the inviting tenant yet)."),
        ["TenantMembership@TenantSecurityPolicy.RequiresMfaOfUserAsync"] = (BeforeTenant, "The workspaces a person is an owner or administrator of: the authenticator belongs to the account, so each of them can require it (filtered by the person)."),
        ["UserSession@AuthEndpoints.ChangePasswordAsync"] = (BeforeTenant, "A user's own sessions across workspaces (filtered by the user, not by a tenant)."),
        ["UserSession@AuthEndpoints.DeleteClosedSessionAsync"] = (BeforeTenant, "A user's own sessions across workspaces (filtered by the user, not by a tenant)."),
        ["UserSession@AuthEndpoints.DeleteClosedSessionsAsync"] = (BeforeTenant, "A user's own sessions across workspaces (filtered by the user, not by a tenant)."),
        ["UserSession@AuthEndpoints.RevokeSessionAsync"] = (BeforeTenant, "A user's own sessions across workspaces (filtered by the user, not by a tenant)."),
        ["UserSession@AuthEndpoints.SessionsAsync"] = (BeforeTenant, "A user's own sessions across workspaces (filtered by the user, not by a tenant)."),
        ["UserSession@BreakGlassService.ResetMfaAsync"] = (BeforeTenant, "The host's break-glass command ends a user's sessions in every workspace (filtered by the user, not by a tenant)."),
        ["UserSession@BreakGlassService.ResetPasswordAsync"] = (BeforeTenant, "The host's break-glass command ends a user's sessions in every workspace (filtered by the user, not by a tenant)."),
        ["UserSession@SessionAuthMiddleware.InvokeAsync"] = (BeforeTenant, "The session is found by its token hash before any tenant is known."),
        ["UserSession@UserSessionStore.EndOthersAsync"] = (BeforeTenant, "A user's own other sessions across workspaces (filtered by the user, not by a tenant)."),
        ["UserSession@UserManagementEndpoints.RevokeAllSessionsAsync"] = (BeforeTenant, "A user's own sessions across workspaces (filtered by the user, not by a tenant)."),
        ["WebhookSubscription@HepsiburadaWebhookVerifier.VerifyAsync"] = (BeforeTenant, "A webhook delivery is verified by its connection and subscription ids (from the route token match) before any tenant is known."),
        ["WebhookSubscription@InstantNotificationService.ReactivatePassiveAsync"] = (AllTenants, "The hourly webhook upkeep walks the active registrations of every tenant."),
        ["WebhookSubscription@ScheduledJobProducer.HealthyWebhookConnectionsAsync"] = (AllTenants, "The scheduler walks every tenant's connections, policies and jobs to enqueue due work."),
        ["WebhookSubscription@ShopifyWebhookVerifier.VerifyAsync"] = (BeforeTenant, "A webhook delivery is verified by its connection and subscription ids before any tenant is known."),
        ["WebhookSubscription@TrendyolWebhookVerifier.VerifyAsync"] = (BeforeTenant, "A webhook delivery is verified by its connection and subscription ids before any tenant is known."),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    internal static string Key(string entity, string caller) => string.Concat(entity, "@", caller);

    internal static bool Contains(string entity, string caller) => Paths.ContainsKey(Key(entity, caller));
}
