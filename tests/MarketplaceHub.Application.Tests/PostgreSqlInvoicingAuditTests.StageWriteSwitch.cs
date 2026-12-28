using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner decision, 10 Dec 2026: no environment skips the write switches. The E-Faturam test account's capability probe submits
// a test invoice to the provider, so it is refused while either switch (the server's flag, the connection's own) is off:
// the invoice stays Ready and no job is queued. With both on it is queued as before (the invoice moves to Submitting).
public sealed partial class PostgreSqlInvoicingAuditTests
{
    [PostgreSqlTheory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public async Task TheStageInvoiceProbeNeedsBothWriteSwitches(bool global, bool connectionSwitch, bool queued)
    {
        var seed = NewSeed("audit-stage-probe-switches");
        var stage = NewConnection(seed.Tenant.Id, "TRENDYOL_EFATURAM", "Ravencia - Ravencia");
        stage.Environment = "STAGE";
        stage.SettingsJson = connectionSwitch ? """{"ExternalWritesEnabled":true}""" : """{"ExternalWritesEnabled":false}""";
        var ready = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Ready);
        ready.ProviderConnectionId = stage.Id;
        ready.ExternalReference = null;
        await SeedAsync(seed, db => { db.PlatformConnections.Add(stage); db.Invoices.Add(ready); });
        // The test account is the installation's own (HostWorkspace): no other workspace may ask for it.
        await using (var db = fixture.CreateContext()) await HostMarker.SetAsync(db, seed.Tenant.Id);
        try
        {
            var configuration = new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = global ? "true" : "false" };
            ServiceResult<Guid> result;
            await using (var db = fixture.CreateContext())
                result = await NewBillingService(db, null, configuration).EnqueueStageCapabilityProbeAsync(seed.Tenant.Id, ready.Id, ready.Version, $"probe-{Guid.NewGuid():N}", "audit-stage-probe", CancellationToken.None);

            await using var check = fixture.CreateContext();
            var after = await check.Invoices.AsNoTracking().SingleAsync(x => x.Id == ready.Id);
            var jobs = await check.IntegrationJobs.AsNoTracking().CountAsync(x => x.TenantId == seed.Tenant.Id && x.JobType == InvoicingJobTypes.StageCapabilityProbe);
            if (queued)
            {
                Assert.True(result.Succeeded, result.Error?.Message);
                Assert.Equal((InvoiceStatus.Submitting, 1), (after.Status, jobs));
            }
            else
            {
                Assert.Equal("EXTERNAL_WRITES_DISABLED", result.Error?.Code);
                Assert.Equal((InvoiceStatus.Ready, 0), (after.Status, jobs));
            }
        }
        finally
        {
            await using (var db = fixture.CreateContext()) await HostMarker.ForgetAsync(db, seed.Tenant.Id);
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }
}
