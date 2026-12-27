using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-002 (IntegrationJobMetadataCheck): what a save does with a job row that was not built by IntegrationJobFactory.New, pinned as the
// rows the database holds afterwards and the exact refusal. The three fields are filled where the job is built (pinned by
// IntegrationJobMetadataCharacterizationPostgreSqlTests); the save only checks, and this must read the same wherever the check lives:
//   - a NEW job whose resource type is still the entity's unset "jobs" and whose job type (or trigger) says otherwise is refused, with
//     the message below, and nothing of that save is written;
//   - a new job of a type no rule names is stored as built when its trigger is "system", "user" or "webhook";
//   - a new job that names its resource type is stored as built, whatever its job type says;
//   - a job already stored is never looked at again;
//   - the three writers production has (JobEnqueuer.Add, JobEnqueuer.EnqueueAsync, JobLeaseService.AddLeased: all through the factory)
//     pass it, and the check runs once per save, second, before anything is added to the tracker.
[Collection("postgres-integration")]
public sealed class IntegrationJobMetadataCheckRowsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // One job type of every arm of IntegrationJobMetadataPolicy.FromJobType that names a resource.
    private static readonly string[] NamedTypes =
    [
        "TRENDYOL_ORDER_SYNC", "SHIPMENT_ACTION", "RETURN_SYNC", "PRODUCT_UPDATE", "PRICE_INVENTORY_SYNC", "INVOICE_DUE_SCAN", "MANUAL_ORDER_INVOICE_DELIVERY",
        "TRENDYOL_REFERENCE_SYNC", "LISTING_VERIFY", "CONNECTION_FULL_RESET", "MARKETPLACE_COMPARISON",
    ];

    private const string UnnamedType = "MARKETPLACE_QUESTION_SYNC";

    private Tenant NewTenant() => new()
    {
        Id = Guid.CreateVersion7(),
        Code = $"job-check-{Guid.NewGuid():N}",
        DisplayName = "job check",
        Status = RecordStatus.Active,
        Timezone = "Europe/Istanbul",
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    };

    // A job as a writer would build it by hand: the entity's own ResourceType "jobs", OperationType "execute", TriggerType "system".
    private IntegrationJob ByHand(Guid tenantId, string jobType) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        JobType = jobType,
        PayloadJson = "{}",
        PayloadVersion = 1,
        PayloadHash = "",
        JobDedupKey = $"hand:{Guid.NewGuid():N}",
        EffectIdempotencyKey = $"hand:{Guid.NewGuid():N}",
        CorrelationId = "hand",
        AvailableAt = fixture.Now,
        CreatedAt = fixture.Now,
        Version = 1
    };

    private static string Refusal(IntegrationJob job) =>
        $"Job {job.Id} ({job.JobType}) was added without its resource, operation and trigger type: build it with IntegrationJobFactory.New (JobEnqueuer.Add).";

    private async Task<Tenant> SeedTenantAsync()
    {
        var tenant = NewTenant();
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        return tenant;
    }

    private async Task<List<(string JobType, string Resource, string Operation, string Trigger)>> StoredAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return [.. (await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.JobType).ThenBy(x => x.TriggerType).ToListAsync())
            .Select(x => (x.JobType, x.ResourceType, x.OperationType, x.TriggerType))];
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.JobAttempts.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.TenantSettings.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
    }

    [PostgreSqlFact]
    public async Task ANewJobOfANamedType_BuiltByHand_IsRefusedWithThisMessage_WhateverItsTrigger()
    {
        var tenant = await SeedTenantAsync();
        try
        {
            foreach (var type in NamedTypes)
                foreach (var trigger in new[] { "system", "user", "webhook", "manual", "scheduled" })
                {
                    await using var db = fixture.CreateContext();
                    var job = ByHand(tenant.Id, type);
                    job.TriggerType = trigger;
                    db.IntegrationJobs.Add(job);

                    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

                    Assert.Equal(Refusal(job), error.Message);
                    // Nothing is filled in, and the job is still waiting in the tracker as it was added.
                    Assert.Equal(("jobs", "execute", trigger), (job.ResourceType, job.OperationType, job.TriggerType));
                    Assert.Equal(EntityState.Added, db.Entry(job).State);
                }
            Assert.Empty(await StoredAsync(tenant.Id));
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    // A type no rule names gives "jobs", "execute", "system": the entity's own values, so only a trigger other than those the
    // stamp keeps ("user", "webhook") or gives ("system") is a difference.
    [PostgreSqlFact]
    public async Task ANewJobOfATypeNoRuleNames_IsStoredAsBuilt_UnlessItsTriggerIsOneTheStampWouldChange()
    {
        var tenant = await SeedTenantAsync();
        try
        {
            foreach (var trigger in new[] { "system", "user", "webhook" })
            {
                await using var db = fixture.CreateContext();
                var job = ByHand(tenant.Id, UnnamedType);
                job.TriggerType = trigger;
                db.IntegrationJobs.Add(job);
                await db.SaveChangesAsync();
            }
            foreach (var trigger in new[] { "manual", "scheduled" })
            {
                await using var db = fixture.CreateContext();
                var job = ByHand(tenant.Id, UnnamedType);
                job.TriggerType = trigger;
                db.IntegrationJobs.Add(job);
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
                Assert.Equal(Refusal(job), error.Message);
            }

            Assert.Equal(
                [(UnnamedType, "jobs", "execute", "system"), (UnnamedType, "jobs", "execute", "user"), (UnnamedType, "jobs", "execute", "webhook")],
                await StoredAsync(tenant.Id));
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ANewJobThatNamesItsResourceType_IsStoredAsBuilt_WhateverItsJobTypeSays()
    {
        var tenant = await SeedTenantAsync();
        try
        {
            await using (var db = fixture.CreateContext())
            {
                // PRICE_INVENTORY_SYNC gives inventory / sync / scheduled; this job says otherwise and keeps what it says.
                var job = ByHand(tenant.Id, "PRICE_INVENTORY_SYNC");
                job.ResourceType = "invoices";
                db.IntegrationJobs.Add(job);
                var other = ByHand(tenant.Id, "RETURN_SYNC");
                other.ResourceType = "orders";
                other.OperationType = "delivery";
                other.TriggerType = "manual";
                db.IntegrationJobs.Add(other);
                await db.SaveChangesAsync();
            }

            Assert.Equal(
                [("PRICE_INVENTORY_SYNC", "invoices", "execute", "system"), ("RETURN_SYNC", "orders", "delivery", "manual")],
                await StoredAsync(tenant.Id));
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    // The refusal is the whole save's: the rows saved with the job are not written either, and the same unit of work saves once the
    // job carries its fields (the policy's stamp, as the factory gives them).
    [PostgreSqlFact]
    public async Task ARefusedSave_WritesNothingOfThatSave_AndTheSameContextSavesOnceTheJobIsStamped()
    {
        var tenant = await SeedTenantAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var built = JobEnqueuer.Add(db, new IntegrationJobRequest(tenant.Id, null, "RETURN_SYNC", "{}", $"built:{Guid.NewGuid():N}", "built", fixture.Now));
            db.TenantSettings.Add(new TenantSetting { TenantId = tenant.Id, Key = "job-check", ValueJson = "{}", UpdatedAt = fixture.Now, Version = 1 });
            var byHand = ByHand(tenant.Id, "PRODUCT_UPDATE");
            db.IntegrationJobs.Add(byHand);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

            Assert.Equal(Refusal(byHand), error.Message);
            Assert.Empty(await StoredAsync(tenant.Id));
            await using (var check = fixture.CreateContext())
                Assert.False(await check.TenantSettings.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id));
            Assert.Equal(EntityState.Added, db.Entry(built).State);

            IntegrationJobMetadataPolicy.Stamp(byHand);
            await db.SaveChangesAsync();

            Assert.Equal(
                [("PRODUCT_UPDATE", "products", "sync", "scheduled"), ("RETURN_SYNC", "returns", "sync", "scheduled")],
                await StoredAsync(tenant.Id));
            await using (var check = fixture.CreateContext())
                Assert.True(await check.TenantSettings.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id));
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    // Only a new row is checked: a stored job whose fields are changed back to the unset values is saved as changed.
    [PostgreSqlFact]
    public async Task AStoredJob_IsNotCheckedAgain_WhenItIsChanged()
    {
        var tenant = await SeedTenantAsync();
        try
        {
            Guid id;
            await using (var db = fixture.CreateContext())
            {
                id = JobEnqueuer.Add(db, new IntegrationJobRequest(tenant.Id, null, "PRICE_INVENTORY_SYNC", "{}", $"stored:{Guid.NewGuid():N}", "stored", fixture.Now)).Id;
                await db.SaveChangesAsync();
            }
            Assert.Equal([("PRICE_INVENTORY_SYNC", "inventory", "sync", "scheduled")], await StoredAsync(tenant.Id));

            await using (var db = fixture.CreateContext())
            {
                var job = await db.IntegrationJobs.SingleAsync(x => x.Id == id);
                job.ResourceType = "jobs";
                job.OperationType = "execute";
                job.TriggerType = "manual";
                await db.SaveChangesAsync();
            }

            Assert.Equal([("PRICE_INVENTORY_SYNC", "jobs", "execute", "manual")], await StoredAsync(tenant.Id));
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    // Every job production saves is built by the factory, by one of three writers. Each passes the check; the check is the fourth step
    // of the save and runs once, and a refusal stops the save there: no later step has run and nothing was added to the tracker.
    [PostgreSqlFact]
    public async Task TheThreeWritersOfAJob_PassTheCheck_WhichRunsOnceAndFourth_AndARefusalStopsTheSaveThere()
    {
        var tenant = await SeedTenantAsync();
        try
        {
            await using (var db = fixture.CreateContext())
            {
                JobEnqueuer.Add(db, new IntegrationJobRequest(tenant.Id, null, "RETURN_SYNC", "{}", $"add:{Guid.NewGuid():N}", "add", fixture.Now));
                var enqueued = await JobEnqueuer.EnqueueAsync(db, new IntegrationJobRequest(tenant.Id, null, "PRODUCT_UPDATE", "{}", $"enqueue:{Guid.NewGuid():N}", "enqueue", fixture.Now) { TriggerType = "user" },
                    JobDedupPolicy.ReuseAnyWithKey, CancellationToken.None);
                Assert.True(enqueued.Created);
                new JobLeaseService(db, fixture.TokenHasher, fixture.TimeProvider, JobLeases.Mask())
                    .AddLeased(new IntegrationJobRequest(tenant.Id, null, "TRENDYOL_CONNECTION_TEST", "{}", $"leased:{Guid.NewGuid():N}", "leased", fixture.Now) { TriggerType = "user" }, TimeSpan.FromMinutes(2));
                // A request that names its resource type, and one of a type no rule names.
                JobEnqueuer.Add(db, new IntegrationJobRequest(tenant.Id, null, "INVOICE_SUBMIT", "{}", $"named:{Guid.NewGuid():N}", "named", fixture.Now) { ResourceType = "orders", OperationType = "probe" });
                JobEnqueuer.Add(db, new IntegrationJobRequest(tenant.Id, null, UnnamedType, "{}", $"unnamed:{Guid.NewGuid():N}", "unnamed", fixture.Now));
                db.SaveHookTrace = [];
                await db.SaveChangesAsync();

                Assert.Equal(["ChangeDetection", "AppendOnlyGuard", "TenantWriteGuard", "IntegrationJobMetadataCheck"], db.SaveHookTrace.Take(4));
                Assert.Equal(1, db.SaveHookTrace.Count(x => x == "IntegrationJobMetadataCheck"));
            }

            (string, string, string, string)[] stored =
            [
                ("INVOICE_SUBMIT", "orders", "probe", "system"), (UnnamedType, "jobs", "execute", "system"), ("PRODUCT_UPDATE", "products", "sync", "user"),
                ("RETURN_SYNC", "returns", "sync", "scheduled"), ("TRENDYOL_CONNECTION_TEST", "connections", "sync", "user"),
            ];
            Assert.Equal(stored, await StoredAsync(tenant.Id));

            await using (var db = fixture.CreateContext())
            {
                var byHand = ByHand(tenant.Id, "INVOICE_SUBMIT");
                db.IntegrationJobs.Add(byHand);
                JobEnqueuer.Add(db, new IntegrationJobRequest(tenant.Id, null, "LISTING_VERIFY", "{}", $"after:{Guid.NewGuid():N}", "after", fixture.Now));
                db.SaveHookTrace = [];

                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

                Assert.Equal(Refusal(byHand), error.Message);
                Assert.Equal(["ChangeDetection", "AppendOnlyGuard", "TenantWriteGuard", "IntegrationJobMetadataCheck"], db.SaveHookTrace);
                Assert.Empty(db.ChangeTracker.Entries<IntegrationOutboxEvent>());
                Assert.Equal(2, db.ChangeTracker.Entries().Count());
            }
            // The factory's own job is refused too when its request names the unset resource type for a type a rule names: the webhook
            // job is built so (MarketplaceWebhookService) and is stored only because its insert is raw and never passes a save.
            await using (var db = fixture.CreateContext())
            {
                var unset = JobEnqueuer.Add(db, new IntegrationJobRequest(tenant.Id, null, "TRENDYOL_WEBHOOK_INGEST", "{}", $"unset:{Guid.NewGuid():N}", "unset", fixture.Now)
                { TriggerType = "webhook", ResourceType = IntegrationJobMetadataPolicy.UnsetResourceType });

                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

                Assert.Equal(Refusal(unset), error.Message);
            }
            Assert.Equal(stored, await StoredAsync(tenant.Id));
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    // The synchronous save runs the same path.
    [PostgreSqlFact]
    public async Task TheSynchronousSave_RefusesTheSameJob()
    {
        var tenant = await SeedTenantAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var job = ByHand(tenant.Id, "SHIPMENT_ACTION");
            db.IntegrationJobs.Add(job);

            var error = Assert.Throws<InvalidOperationException>(() => db.SaveChanges());

            Assert.Equal(Refusal(job), error.Message);
            Assert.Empty(await StoredAsync(tenant.Id));
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }
}
