using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// A closed tenant's invoice jobs, on the same invented stores: neither the submission nor the delivery of the link leaves, and neither
// writes that it started, so nothing about the invoice is "unknown" afterwards. The job's runner puts the job back (JobLeaseService).
public sealed partial class InvoiceDeliveryCharacterizationPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task A_submission_of_a_closed_tenant_neither_leaves_nor_counts_as_started()
    {
        var w = await SubmitWorld("TRENDYOL", Unsent("a1"));
        await w.ReadyAsync("a1");
        await CloseAsync(w);
        var port = Answers(Issued(1));

        await w.SubmitAsync("submit", "a1", port, expectThrow: true);

        AssertStoppedByTheClosing(w);
        Assert.DoesNotContain(port.Events, x => x.StartsWith("provider.Submit", StringComparison.Ordinal));
        await w.EditAsync(async db =>
        {
            var invoice = await db.Invoices.AsNoTracking().SingleAsync(x => x.Id == w.Cases["a1"].InvoiceId);
            Assert.Equal((InvoiceStatus.Submitting, null), (invoice.Status, invoice.LastErrorCode));
            Assert.False(await db.InvoiceSubmissionAttempts.AnyAsync(x => x.InvoiceId == invoice.Id));
        });
    }

    [PostgreSqlFact]
    public async Task A_link_delivery_of_a_closed_tenant_neither_leaves_nor_counts_as_started()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [new Spec("t1")]);
        await CloseAsync(w);
        var ports = Ports([Fresh, Proof()], [_ => throw new InvalidOperationException("The link must not leave.")]);

        await w.StepAsync("deliver", w.Payload("t1"), ports, expectThrow: true);

        AssertStoppedByTheClosing(w);
        await w.EditAsync(async db =>
        {
            var id = w.Cases["t1"].InvoiceId;
            Assert.False(await db.MarketplaceDeliveries.AnyAsync(x => x.InvoiceId == id));
            Assert.False(await db.MarketplaceDeliveryStates.AnyAsync(x => x.InvoiceId == id));
            Assert.Null((await db.Invoices.AsNoTracking().SingleAsync(x => x.Id == id)).LastErrorCode);
        });
    }

    private static void AssertStoppedByTheClosing(World w) =>
        Assert.Contains(nameof(TenantClosedException), JsonSerializer.Serialize(w.Run.Runs[^1]), StringComparison.Ordinal);

    private static Task CloseAsync(World w) =>
        w.EditAsync(async db => (await db.Tenants.SingleAsync(x => x.Id == w.TenantId)).Status = RecordStatus.Disabled);
}
