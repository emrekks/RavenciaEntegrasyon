using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-002 (big job 7 phase F2): the three fields a job row stores to say what it works on and how it started (ResourceType,
// OperationType, TriggerType), pinned as a literal table. They were filled by a SaveChanges hook from the job type; they are
// now filled where the job is built (IntegrationJobFactory.New: JobEnqueuer.Add, JobLeaseService.AddLeased and every site of
// JobEnqueueSites go through it). The table must read the same before and after that move:
//   - no resource type asked for ("jobs" is the entity's unset value): the type's resource and operation, and the type's
//     trigger unless the caller said "user" or "webhook";
//   - a resource type asked for: the request's three values as given, nothing from the type.
[Collection("postgres-integration")]
public sealed class IntegrationJobMetadataCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // The job types IntegrationJobMetadataPolicy names, with what each gives (resource, operation, trigger).
    private static readonly (string Resource, string Operation, string Trigger, string[] Types)[] Mapped =
    [
        ("orders", "sync", "scheduled", ["TRENDYOL_ORDER_SYNC", "TRENDYOL_ORDER_RECOVERY_SYNC", "ORDER_STATUS_SYNC", "ORDER_RECONCILIATION", "ORDER_INVOICE_RECONCILIATION", "TRENDYOL_WEBHOOK_INGEST", "HEPSIBURADA_ORDER_SYNC", "HEPSIBURADA_ORDER_RECOVERY_SYNC"]),
        ("orders", "shipment_action", "manual", ["SHIPMENT_ACTION", "TRENDYOL_COMMON_LABEL"]),
        ("returns", "sync", "scheduled", ["RETURN_SYNC", "RETURN_STATUS_SYNC", "RETURN_RECONCILIATION", "RETURN_ACTION", "RETURN_BULK_ACTION"]),
        ("products", "sync", "scheduled", ["PRODUCT_SYNC", "PRODUCT_CREATE", "PRODUCT_APPROVAL_RECONCILE", "PRODUCT_UPDATE", "PRODUCT_ARCHIVE", "HEPSIBURADA_PRODUCT_SYNC"]),
        ("inventory", "sync", "scheduled", ["PRICE_INVENTORY_SYNC", "STOCK_PROJECTION_DISPATCH", "STOCK_RECONCILIATION"]),
        ("invoices", "sync", "scheduled", ["INVOICE_SUBMIT", "INVOICE_RECONCILE", "INVOICE_DOCUMENT_FETCH", "INVOICE_MARKETPLACE_DELIVERY", "INVOICE_CANCELLATION", "INVOICE_DUE_SCAN"]),
        ("invoices", "delivery", "manual", ["MANUAL_ORDER_INVOICE_DELIVERY"]),
        ("connections", "sync", "scheduled", ["TRENDYOL_CONNECTION_TEST", "SHOPIFY_CONNECTION_TEST", "HEPSIBURADA_CONNECTION_TEST", "EFATURAM_CONNECTION_TEST", "TRENDYOL_CAPABILITY_PROBE", "EFATURAM_STAGE_CAPABILITY_PROBE",
            "TRENDYOL_REFERENCE_SYNC", "HEPSIBURADA_REFERENCE_SYNC", "N11_REFERENCE_SYNC", "PAZARAMA_REFERENCE_SYNC", "PTTAVM_REFERENCE_SYNC"]),
        ("products", "import", "manual", ["IMPORT_PREVIEW", "IMPORT_APPLY"]),
        ("products", "verify", "scheduled", ["LISTING_VERIFY", "LISTING_LOOKUP"]),
        ("connections", "reset", "manual", ["CONNECTION_FULL_RESET"]),
        ("products", "compare", "manual", ["MARKETPLACE_COMPARISON"]),
        // Every other type: the entity's own values, with the trigger "system" (the job types of JobEnqueueSites that no rule names are here too).
        ("jobs", "execute", "system", ["EXTERNAL_EFFECT_RECONCILE", "PANEL_FACTORY_RESET", "PRODUCT_MEDIA_ARCHIVE", "TRENDYOL_STAGE_TEST_ORDER", "MARKETPLACE_QUESTION_SYNC", "N11_ORDER_SYNC", "SHOPIFY_ORDER_SYNC", "THIRD_PARTY_ORDERLY_TASK"]),
    ];

    private static readonly string?[] Triggers = [null, "user", "webhook", "manual", "system", "scheduled"];

    private Tenant NewTenant() => new()
    {
        Id = Guid.CreateVersion7(),
        Code = $"job-meta-{Guid.NewGuid():N}",
        DisplayName = "job meta",
        Status = RecordStatus.Active,
        Timezone = "Europe/Istanbul",
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    };

    private IntegrationJobRequest Request(Guid tenantId, string jobType, string? trigger, string? resource = null, string? operation = null) =>
        new(tenantId, null, jobType, "{}", $"meta:{Guid.NewGuid():N}", "meta", fixture.Now) { TriggerType = trigger, ResourceType = resource, OperationType = operation };

    private static string Expected(string? trigger, string typeTrigger) => trigger is "user" or "webhook" ? trigger : typeTrigger;

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.JobAttempts.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
    }

    [Fact]
    public void EverySiteOfTheTableBuildsAJobTypeThisTestPins()
    {
        var pinned = Mapped.SelectMany(x => x.Types).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(Mapped.Sum(x => x.Types.Length), pinned.Count);
        Assert.All(JobEnqueueSites.All, site => Assert.Contains(site.SampleJobType, pinned));
    }

    // The factory's job and the enqueuer's job, for every job type and every trigger a caller can ask for, as the database stores them.
    [PostgreSqlFact]
    public async Task EveryJobTypeAndTrigger_IsStoredWithTheTableOfThisTest()
    {
        var tenant = NewTenant();
        var expected = new Dictionary<string, (string Resource, string Operation, string Trigger)>(StringComparer.Ordinal);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                db.Tenants.Add(tenant);
                await db.SaveChangesAsync();
                var enqueued = 0;
                foreach (var (resource, operation, typeTrigger, types) in Mapped)
                    foreach (var type in types)
                        foreach (var trigger in Triggers)
                        {
                            var request = Request(tenant.Id, type, trigger);
                            // Alternate the two ways in: the factory's job added by hand, and the enqueuer's.
                            var job = enqueued++ % 2 == 0 ? JobEnqueuer.Add(db, request) : AddByHand(db, request);
                            expected[job.JobDedupKey] = (resource, operation, Expected(trigger, typeTrigger));
                        }
                await db.SaveChangesAsync();
            }

            await using var verification = fixture.CreateContext();
            var stored = await verification.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
            Assert.Equal(expected.Count, stored.Count);
            var wrong = stored.Where(x => expected[x.JobDedupKey] != (x.ResourceType, x.OperationType, x.TriggerType))
                .Select(x => $"{x.JobType}: stored {x.ResourceType}/{x.OperationType}/{x.TriggerType}, pinned {expected[x.JobDedupKey]}").ToList();
            Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    private static string? ResourceOf(IntegrationOutboxEvent item)
    {
        using var document = System.Text.Json.JsonDocument.Parse(item.PayloadJson);
        return document.RootElement.GetProperty("resource").GetString();
    }

    private static IntegrationJob AddByHand(AppDbContext db, IntegrationJobRequest request)
    {
        var job = IntegrationJobFactory.New(request);
        db.IntegrationJobs.Add(job);
        return job;
    }

    // A request that names its resource type is stored as asked, whatever the job type says (the owner's one-time invoice delivery).
    [PostgreSqlFact]
    public async Task ARequestThatNamesItsResourceType_IsStoredAsAsked()
    {
        var tenant = NewTenant();
        try
        {
            await using var db = fixture.CreateContext();
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();
            var delivery = JobEnqueuer.Add(db, Request(tenant.Id, "INVOICE_MARKETPLACE_DELIVERY", "manual", "invoices", "marketplace-delivery-once"));
            var resourceOnly = JobEnqueuer.Add(db, Request(tenant.Id, "PRICE_INVENTORY_SYNC", null, "custom"));
            var resourceAndUser = JobEnqueuer.Add(db, Request(tenant.Id, "PRODUCT_UPDATE", "user", "products", "custom-op"));
            await db.SaveChangesAsync();

            await using var verification = fixture.CreateContext();
            async Task<(string, string, string)> Stored(Guid id)
            {
                var row = await verification.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == id);
                return (row.ResourceType, row.OperationType, row.TriggerType);
            }
            Assert.Equal(("invoices", "marketplace-delivery-once", "manual"), await Stored(delivery.Id));
            Assert.Equal(("custom", "execute", "system"), await Stored(resourceOnly.Id));
            Assert.Equal(("products", "custom-op", "user"), await Stored(resourceAndUser.Id));
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    // The jobs the panel leases to its own request from the first moment (the connection test, the instant order refresh).
    [PostgreSqlFact]
    public async Task AJobAddedAlreadyLeased_IsStoredWithTheTableOfThisTest()
    {
        var tenant = NewTenant();
        try
        {
            await using var db = fixture.CreateContext();
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();
            var leases = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);
            var test = leases.AddLeased(Request(tenant.Id, "TRENDYOL_CONNECTION_TEST", "user"), TimeSpan.FromMinutes(2));
            var refresh = leases.AddLeased(Request(tenant.Id, "TRENDYOL_ORDER_SYNC", "user"), TimeSpan.FromMinutes(2));
            await db.SaveChangesAsync();

            await using var verification = fixture.CreateContext();
            var rows = await verification.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id);
            Assert.Equal(("connections", "sync", "user"), (rows[test.Id].ResourceType, rows[test.Id].OperationType, rows[test.Id].TriggerType));
            Assert.Equal(("orders", "sync", "user"), (rows[refresh.Id].ResourceType, rows[refresh.Id].OperationType, rows[refresh.Id].TriggerType));
            // The "started" event of each job names the job's resource type's domain in its payload (JobStateMachine.NewJobEvent).
            var events = await verification.IntegrationOutboxEvents.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
            Assert.Contains(events, x => x.AggregateId == test.Id && ResourceOf(x) == "connections");
            Assert.Contains(events, x => x.AggregateId == refresh.Id && ResourceOf(x) == "orders");
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }
}
