namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// Tenant plan, task 1.5: the raw SQL texts and the bulk writes whose tenant the scan of RawSqlTenantInventoryTests cannot read from
// the text itself, per file and class (the classes are explained there). Count is how many of the file's texts or calls the entry
// answers for. A new one goes here only when it cannot name its tenant, with the reason; an "all" says why it serves every tenant.
internal static class RawSqlTenantInventory
{
    internal sealed record Entry(string File, string Class, int Count, string Why);

    private const string Api = "src/MarketplaceHub.Api/";
    private const string Files = "src/MarketplaceHub.Infrastructure/Files/";
    private const string P = "src/MarketplaceHub.Infrastructure/Persistence/";

    public static readonly IReadOnlyList<Entry> Sql =
    [
        new(Api + "Security/AuthEndpoints.cs", "id", 1, "Locks the signed-in person's own session row before the password change; the id is the request's session."),
        new(Files + "FileAssetReferences.cs", "tenant", 2,
            "Conditions on the file f of the statement around them: a row that points at the file by its id. Whose files are asked about is said by that statement."),
        new(Files + "FileAssetReferences.cs", "all", 1, "The hourly safety net marks unused files of every tenant by age; only a test names a tenant."),
        new(Files + "PurgedFileRetention.cs", "all", 1, "Removes the rows of files already deleted from the disk that nothing points at, for every tenant."),
        new(Files + "PurgedFileRetention.cs", "id", 2, "Takes back the files the same sweep picked by id; a file is compared only with its own tenant's (the twin of the same content)."),
        new(P + "BackgroundRunService.RunningSends.cs", "tenant", 1, "The SELECT part; both WHERE parts added to it begin with the tenant (OpenWhere and JobsWhere)."),
        new(P + "ConnectionLeftovers.cs", "all", 1, "Upkeep: the deleted connections of every tenant, a few at a time; each is then cleaned with its own tenant."),
        new(P + "DashboardIntegrationMatrix.cs", "tenant", 1, "The tenant is the first condition of SuccessFilter, which both of its reads of jobs carry."),
        new(P + "JobFailureAlerts.cs", "all", 1, "One pass reads the failed jobs of every tenant; each job is matched with its own tenant's rows and its alert is written to that tenant."),
        new(P + "JobFleetSlots.cs", "all", 1, "How many slots of the installation's workers are busy: a count per lane, no row of a tenant."),
        new(P + "JobLeaseService.cs", "all", 3, "The lease's two repairs serve one queue for every tenant. So does the lease, which names tenants only to leave their jobs waiting (TenantJobShare); a leased job then runs in its own tenant's scope."),
        new(P + "JobRetentionService.cs", "all", 15, "Upkeep by age: old rows leave for every tenant by the same rule, and a row is kept or dropped by its own tenant's rows only."),
        new(P + "LaneWaitMonitor.cs", "all", 2, "The worker's lane alert measures every tenant and writes each one's alert to it; the Admin Paneli reads every tenant's waits, the health check of one tenant its own."),
        new(P + "TenantJobShare.cs", "all", 1, "How many jobs of each workspace beside the installation's own run now: a count per lane, no row of a tenant."),
        new(P + "OfferWriteCodeScan.cs", "all", 1, "An hourly count per marketplace of the offers without a code, for the log; it reads no row of a tenant out."),
        new(P + "OfferWriteModel.cs", "id", 6,
            "Jobs, send lines and offers named by the ids of one send, read before with its tenant; the two inserts carry the tenant in their column list, built from the model."),
        new(P + "OperationalIssueRetentionService.cs", "all", 1, "Closes the settled return warnings of every tenant; a warning is compared with its own tenant's return."),
        new(P + "OrphanedOperationalIssues.cs", "tenant", 23, "The rules' conditions on the warning i: each looks for rows of i's own tenant."),
        new(P + "OrphanedOperationalIssues.cs", "all", 3, "The pass itself, over every tenant's warnings with each compared with its own tenant's rows, and the two read-only reports a person runs by hand."),
        new(P + "PanelFactoryResetService.cs", "tenant", 3, "The table's name is filled in; the filter beside it begins with the tenant, and the file check compares with the file's own tenant."),
        new(P + "PlatformBlocks.cs", "all", 4, "A marketplace that blocks the server's address blocks every workspace: a refusal puts a wait on the others' stores (ids and times, no row of theirs is read out), unless the marketplace answers any workspace's jobs meanwhile (a yes or no), and the installation's own workspace is told which marketplace does it."),
        new(P + "ProductActivityService.cs", "tenant", 4, "The FROM parts of the activity list; the Where of the same branch begins with the tenant and every join stays inside it."),
        new(P + "JobMetricsReader.cs", "all", 2,
            "Admin Paneli › Kuyruk ve Kota: attempts and waits per job type, of every tenant for the installation's administrator alone, else of the tenant given."),
        new(P + "QueueHealthService.cs", "all", 6,
            "The free job kinds the lanes wake for and the age of the oldest waiting job: the one queue of the installation, no row of a tenant. The other four (Admin Paneli › Kuyruk ve Kota: "
            + "waits, depth, quota, order arrival) read every tenant for the installation's administrator alone (PlatformQueueEndpoints), else the tenant given."),
        new(P + "ReferenceEntries.cs", "tenant", 1, "The entity's own query: its readers start from ReferenceEntriesOf(tenantId), and both of its parts stay inside the snapshot's tenant."),
        new(P + "RunningSendNotices.cs", "all", 1, "One pass over the finished sends of every tenant, grouped by tenant; each notice is written to its own."),
        new(P + "JobProcessing/SharedBrandFollowers.cs", "all", 4, "One read of a public brand list for every workspace: the connections that take their list from the store follow its new version, found by their snapshots' ids, each with its own mappings."),
        new(P + "SharedReferenceBackfill.cs", "all", 1, "Copies the marketplaces' public lists into the store every tenant shares; only a test names a tenant."),
        new(P + "SharedReferenceHolders.cs", "all", 1, "Whether any other connection, of any tenant, still reads this version of a shared list: that is what keeps one tenant's read from moving another's list."),
        new(P + "TenantDeletionService.cs", "tenant", 2, "The condition RowsOf gives: the row's TenantId, or its store's or its job's, is the closed tenant that is deleted for good."),
        new("src/MarketplaceHub.Worker/LaneWakeLoops.cs", "all", 2, "When the next job of the one queue falls due and of which kinds: it only wakes the lanes, the lease then picks."),
    ];

    private const string AccountCodes = "Recovery codes belong to a person's account, which has no tenant; they are named by the person.";
    private const string AccountSessions = "The person's own sessions in every workspace: a changed password or a lost authenticator ends them all. Named by the person.";
    private const string ByAge = "Upkeep by age: the same rule for every tenant, and no row of one tenant decides about another's.";
    private const string Callers = "The rows are given by the caller; every caller's query begins with its tenant.";

    public static readonly IReadOnlyList<Entry> Bulk =
    [
        new(Api + "Catalog/IdempotencyMiddleware.cs", "tenant", 4, "RecordOf takes the request's tenant and compares the record with it."),
        new(Api + "Security/AuthEndpoints.cs", "shared", 5, AccountCodes + " The fifth is the authenticator's own row."),
        new(Api + "Security/AuthEndpoints.cs", "all", 3, AccountSessions + " The other two delete the person's own closed sessions."),
        new(Api + "Settings/UserManagementEndpoints.cs", "id", 1, "The invitation was read with the owner's tenant just before."),
        new(Api + "Settings/UserManagementEndpoints.cs", "tenant", 1, "A removed member's sessions of this workspace and those of no workspace yet: the query above names the tenant and the person."),
        new(Api + "Settings/WorkspaceInvitationEndpoints.cs", "all", 3, "The invited person answers from another workspace; the invitation is named by its id and, for its two uses, by the invited person."),
        new("src/MarketplaceHub.Infrastructure/Ai/ClaudeService.cs", "tenant", 1, "UsageLogOf begins with the tenant."),
        new("src/MarketplaceHub.Infrastructure/Identity/OneTimePassword.cs", "all", 1, AccountSessions),
        new("src/MarketplaceHub.Infrastructure/Identity/SecondFactorReset.cs", "shared", 1, AccountCodes),
        new("src/MarketplaceHub.Infrastructure/Identity/SecondFactorReset.cs", "all", 1, AccountSessions),
        new("src/MarketplaceHub.Infrastructure/Jobs/JobStateMachine.cs", "tenant", 3, Callers),
        new(P + "ApiIdempotencyRetention.cs", "all", 3, ByAge),
        new(P + "BackgroundRunSweep.cs", "all", 1, ByAge),
        new(P + "ConnectionLeftovers.cs", "all", 1, ByAge + " The credentials are revoked ones."),
        new(P + "ExternalEffectGuard.cs", "id", 1, "The records of the send that has just been answered, written by this same guard for its tenant."),
        new(P + "FullStockReconcileRuns.cs", "all", 1, "The schedule that could not start notes why, by its id; the pass reads the due schedules of every tenant."),
        new(P + "InstantNotificationService.cs", "all", 1, ByAge + " Closes the warnings of rejected calls that have been quiet for a day."),
        new(P + "JobProcessing/CatalogImportService.ProductImport.cs", "tenant", 2, "The query two lines above begins with the tenant and names one job."),
        new(P + "JobProcessing/ListingVerificationService.cs", "tenant", 2, "VerifiableVariantLinks begins with the tenant and the connection."),
        new(P + "JobProcessing/MarketplaceComparisonJob.cs", "tenant", 1, "NotSeenRows begins with the tenant."),
        new(P + "JobProcessing/PriceStockService.PttAvmPartialVariants.cs", "tenant", 1, "Row begins with the tenant and the connection."),
        new(P + "JobProcessing/PriceStockService.cs", "tenant", 2, "The target above both begins with the tenant and the connection."),
        new(P + "JobProcessing/VariantLinkBookkeeping.cs", "tenant", 5, "The links seen and not seen both start from a query that begins with the tenant and the connection."),
        new(P + "MarketplaceComparisonRetention.cs", "all", 7, ByAge + " A run's rows go with the run."),
        new(P + "MarketplaceComparisonService.cs", "tenant", 1, "NotSeenRows begins with the tenant of the comparison read for the request."),
        new(P + "OperationalIssueAlerts.cs", "id", 1, "The warning the pass read, inside its own tenant's scope."),
        new(P + "OperationalIssueRetentionService.cs", "all", 1, ByAge),
        new(P + "OperationsRealtimeOutboxRetention.cs", "all", 1, ByAge),
        new(P + "OrderBuyerTypes.cs", "all", 1, "Fills an empty derived column from the same order's own data, for every tenant."),
        new(P + "OrderCustomerSearchNames.cs", "all", 1, "Fills an empty derived column from the same order's own data, for every tenant."),
        new(P + "OrderQuarantineActions.cs", "id", 1, "The waiting order was read with the request's tenant just before."),
        new(P + "PanelNotificationService.cs", "tenant", 5, "Visible and the marks begin with the tenant and the person."),
        new(P + "ProductModelLinks.cs", "tenant", 3, Callers),
        new(P + "PushDeviceStore.cs", "all", 5, "One phone serves one person in one workspace: registering it takes it from any other, a dead token or an ended session drops it everywhere, an old one leaves by age."),
        new(P + "PushDeviceStore.cs", "tenant", 1, "OfEndedSessions begins with the tenant."),
        new(P + "ScheduledJobProducer.cs", "all", 1, "Notes when each connection's schedule last queued its job, by the ids of the schedules this pass queued for."),
        new(P + "StockDecreaseFirst.cs", "tenant", 1, Callers),
        new(P + "SupportSessionService.cs", "all", 4, "The platform administrator's own sessions, named by the person: those he opened in firms, and the one he opened them from."),
        new(P + "SupportSessionService.cs", "id", 1, "The support session read by its token just before, inside its firm's scope."),
        new(P + "SyncCursorWrites.cs", "tenant", 1, "TrySetCursorAtVersionAsync: its caller's row begins with the tenant and the connection."),
        new(P + "SyncCursorWrites.cs", "id", 1, "MarkSuccessAsync: its caller names the cursor it has just read for the tenant."),
        new(P + "TenantLifecycleService.cs", "shared", 1, "The workspace's own row, by its id."),
        new(P + "TenantReopening.cs", "shared", 1, "The workspace's own row, by its id."),
        new(P + "UserSessionStore.cs", "all", 1, AccountSessions),
        new("src/MarketplaceHub.Infrastructure/Push/PushSender.cs", "tenant", 4, "Sending and the device both begin with the tenant."),
    ];
}
