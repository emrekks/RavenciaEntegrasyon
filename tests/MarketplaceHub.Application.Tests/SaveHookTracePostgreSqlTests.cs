using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-002 (big job 7 phase F0): the steps a real save runs, in the order it runs them (the context's SaveHookTrace), for the
// three shapes that matter: a save no hook has work for, a card save (the model steps and the commit of the transaction the
// save opens), and a save that fails (the failure steps; a guard that throws stops before the try block, so none run).
// SaveHooksArchitectureTests pins the list; this pins that the running code agrees with it.
[Collection("postgres-integration")]
public sealed class SaveHookTracePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    internal static readonly string[] BeforeSave =
    [
        "ChangeDetection", "AppendOnlyGuard", "TenantWriteGuard", "IntegrationJobMetadataCheck", "OrderBuyerTypeCheck", "OrderCustomerSearchNameCheck", "ReaddressedOfferMarksCheck", "SyncCursorProgress",
        "DataChangeOutbox", "ReturnCardColumnsBefore", "ProductModelLinkCapture", "CatalogListGenerationBump", "InvoiceProblemCapture",
    ];

    // A save of several statements has EF open and commit its own transaction inside EntityFrameworkWrite: the commit steps run there.
    internal static readonly string[] EfCommit = ["CommitDeferredModelValuesRefresh", "CommitInvoiceProblemFlush"];

    // What follows the pre-save steps in a save no hook has model or notice work for.
    internal static readonly string[] PlainWrite = ["EntityFrameworkWrite", "CatalogListGenerationBumpAfter", "ReturnCardColumnsAfter", "DeferredModelValuesRefresh", "GivenModelFieldsForget"];

    private Tenant NewTenant() => new()
    {
        Id = Guid.CreateVersion7(),
        Code = $"hooks-{Guid.NewGuid():N}",
        DisplayName = "hooks",
        Status = RecordStatus.Active,
        Timezone = "Europe/Istanbul",
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    };

    private Product NewCard(Guid tenantId) => new() { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = "Trace Card", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };

    [PostgreSqlFact]
    public async Task ASaveNoHookHasWorkFor_RunsTheTrackerSteps_InThePipelineOrder()
    {
        await using var db = fixture.CreateContext();
        db.SaveHookTrace = [];
        db.Tenants.Add(NewTenant());
        await db.SaveChangesAsync();

        Assert.Equal([.. BeforeSave, "EntityFrameworkWrite", "CatalogListGenerationBumpAfter", "ReturnCardColumnsAfter", "DeferredModelValuesRefresh", "GivenModelFieldsForget"], db.SaveHookTrace);
    }

    [PostgreSqlFact]
    public async Task ACardSave_AddsTheModelSteps_AndTheCommitOfItsOwnTransaction()
    {
        var tenant = NewTenant();
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            await setup.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        db.SaveHookTrace = [];
        db.Products.Add(NewCard(tenant.Id));
        await db.SaveChangesAsync();

        // The outbox, the counters and the model links all have work here; the transaction the save opened commits between the links and the settling.
        Assert.Equal(
            [.. BeforeSave, "ProductModelLock", "ProductModelGiveNewCards", "EntityFrameworkWrite", "CatalogListGenerationBumpAfter", "ReturnCardColumnsAfter",
                "ProductModelLinkAfterSave", "CommitDeferredModelValuesRefresh", "CommitInvoiceProblemFlush", "ProductModelSettleFresh", "DeferredModelValuesRefresh", "GivenModelFieldsForget"],
            db.SaveHookTrace);
        await using var check = fixture.CreateContext();
        Assert.Equal(1, check.IntegrationOutboxEvents.Count(x => x.TenantId == tenant.Id && x.ResourceType == "products"));
    }

    // Inside the caller's transaction the save opens none and commits none: the settling steps follow the links at once, and
    // the commit steps (deferred model values, deferred invoice notices) run when the caller commits.
    [PostgreSqlFact]
    public async Task ACardSaveInACallersTransaction_OpensNoTransaction_AndTheCommitStepsRunAtTheCallersCommit()
    {
        var tenant = NewTenant();
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            await setup.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.SaveHookTrace = [];
        db.Products.Add(NewCard(tenant.Id));
        await db.SaveChangesAsync();
        string[] insideSave =
        [
            .. BeforeSave, "ProductModelLock", "ProductModelGiveNewCards", "EntityFrameworkWrite", "CatalogListGenerationBumpAfter", "ReturnCardColumnsAfter",
            "ProductModelLinkAfterSave", "ProductModelSettleFresh", "DeferredModelValuesRefresh", "GivenModelFieldsForget",
        ];
        Assert.Equal(insideSave, db.SaveHookTrace);

        await transaction.CommitAsync();
        Assert.Equal([.. insideSave, "CommitDeferredModelValuesRefresh", "CommitInvoiceProblemFlush"], db.SaveHookTrace);
    }

    [PostgreSqlFact]
    public async Task AFailedWrite_RunsTheFailureSteps_AndAThrowingGuardRunsNone()
    {
        await using var failing = fixture.CreateContext();
        failing.SaveHookTrace = [];
        failing.Products.Add(NewCard(Guid.CreateVersion7()));
        await Assert.ThrowsAnyAsync<Exception>(() => failing.SaveChangesAsync());
        Assert.Equal(
            [.. BeforeSave, "ProductModelLock", "ProductModelGiveNewCards", "EntityFrameworkWrite", "ProductModelFreshForget", "ModelMirrorReportForget"],
            failing.SaveHookTrace);

        await using var db = fixture.CreateContext();
        var entry = new AuditLog { Action = "trace", TargetType = "test", Reason = "trace", CorrelationId = Guid.NewGuid().ToString("N"), CreatedAt = fixture.Now };
        db.AuditLogs.Add(entry);
        await db.SaveChangesAsync();
        db.SaveHookTrace = [];
        entry.Reason = "changed";
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        // The guard is the first step: it throws before any other has run.
        Assert.Equal(["ChangeDetection", "AppendOnlyGuard"], db.SaveHookTrace);
    }

    // The guard runs before every step that adds or changes something: a save it refuses leaves no outbox event in the tracker,
    // no order column changed and no sent mark cleared (it ran after the outbox and the order columns before ARC-002 F2).
    [PostgreSqlFact]
    public async Task AThrowingGuard_LeavesNoOutboxEventAndNoOrderColumnInTheTracker()
    {
        await using var db = fixture.CreateContext();
        var entry = new AuditLog { Action = "trace", TargetType = "test", Reason = "trace", CorrelationId = Guid.NewGuid().ToString("N"), CreatedAt = fixture.Now };
        db.AuditLogs.Add(entry);
        await db.SaveChangesAsync();
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = Guid.CreateVersion7(),
            ConnectionId = Guid.CreateVersion7(),
            ExternalOrderId = "guard-1",
            OrderNumber = "guard-1",
            Currency = "TRY",
            CustomerSnapshotJson = """{"firstName":"Guard","lastName":"Test"}""",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "Created",
            OrderedAt = fixture.Now,
            LastRemoteModifiedAt = fixture.Now,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        db.Orders.Add(order);
        entry.Reason = "changed";

        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

        Assert.Empty(db.ChangeTracker.Entries<IntegrationOutboxEvent>());
        Assert.Null(order.BuyerType);
        Assert.Null(order.CustomerSearchName);
        Assert.Null(order.CustomerSearchStamp);
    }

    // A job added without its resource, operation and trigger type (built by hand, not by IntegrationJobFactory.New) is refused, not filled in,
    // and the refusal comes before every step that adds or changes something.
    [PostgreSqlFact]
    public async Task AJobBuiltByHand_IsRefusedBeforeAnyStepHasRun_AndTheFactorysJobIsNot()
    {
        await using var db = fixture.CreateContext();
        var tenant = NewTenant();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        db.SaveHookTrace = [];
        var byHand = new IntegrationJob { Id = Guid.CreateVersion7(), TenantId = tenant.Id, JobType = "PRICE_INVENTORY_SYNC", PayloadJson = "{}", PayloadHash = "", JobDedupKey = "hand", EffectIdempotencyKey = "hand", CorrelationId = "hand" };
        db.IntegrationJobs.Add(byHand);
        db.Orders.Add(new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = Guid.CreateVersion7(),
            ExternalOrderId = "hand-1",
            OrderNumber = "hand-1",
            Currency = "TRY",
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "Created",
            OrderedAt = fixture.Now,
            LastRemoteModifiedAt = fixture.Now,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

        Assert.Contains("PRICE_INVENTORY_SYNC", error.Message, StringComparison.Ordinal);
        Assert.Equal(["ChangeDetection", "AppendOnlyGuard", "TenantWriteGuard", "IntegrationJobMetadataCheck"], db.SaveHookTrace);
        Assert.Empty(db.ChangeTracker.Entries<IntegrationOutboxEvent>());
        Assert.Equal("jobs", byHand.ResourceType);
        // The same job from the factory carries the three fields and saves.
        db.ChangeTracker.Clear();
        var built = MarketplaceHub.Infrastructure.Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenant.Id, null, "PRICE_INVENTORY_SYNC", "{}", "built", "built", fixture.Now));
        await db.SaveChangesAsync();
        Assert.Equal(("inventory", "sync", "scheduled"), (built.ResourceType, built.OperationType, built.TriggerType));
    }
}
