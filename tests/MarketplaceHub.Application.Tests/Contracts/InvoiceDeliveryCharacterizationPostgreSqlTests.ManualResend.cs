using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The manual delivery's runs one after the other, on the same document: ManualOrder.cs pins a failed read and a send each on
// its own order, here the second run finds what the first one left.
public sealed partial class InvoiceDeliveryCharacterizationPostgreSqlTests
{
    // The read before the send failed, so nothing left the panel: the next run sends the document, once.
    [PostgreSqlFact]
    public async Task AManualDeliveryWhoseFirstReadFailedIsSentByTheNextRunOnce()
    {
        var w = await ManualWorld.CreateAsync(fixture, "TRENDYOL", [new ManualSpec("m1")]);
        var sends = 0;

        await w.StepAsync("read-fails", w.Payload("m1"), Counting(Ports([ReadFails(AdapterErrorClass.TransientNetwork, "GOLDEN_MANUAL_READ_DOWN")]), () => sends++));
        Assert.Equal(0, sends);
        Assert.NotEqual("CONFIRMED", (await ManualStateAsync(w, "m1"))?.Status);

        await w.StepAsync("sent", w.Payload("m1"), Counting(SendOnce(), () => sends++));
        Assert.Equal((1, "CONFIRMED"), (sends, (await ManualStateAsync(w, "m1"))!.Status));

        await w.StepAsync("again", w.Payload("m1"), Counting(Ports([Proof()]), () => sends++));
        Assert.Equal((1, "CONFIRMED"), (sends, (await ManualStateAsync(w, "m1"))!.Status));
    }

    // The send was accepted and the read after it failed: the owner's "Yeniden Gönder" queues a run that only looks. It
    // confirms the delivery when the marketplace shows the document and stays in review when it does not; neither sends it again.
    [PostgreSqlTheory]
    [InlineData(true, "CONFIRMED")]
    [InlineData(false, "MANUAL_REVIEW")]
    public async Task AManualDeliveryWhoseReadBackFailedIsOnlyLookedAtWhenItIsSentAgain(bool shown, string status)
    {
        var w = await ManualWorld.CreateAsync(fixture, "TRENDYOL", [new ManualSpec("m1")]);
        var sends = 0;
        await w.StepAsync("read-back-fails", w.Payload("m1"), Counting(Ports([Fresh, ReadFails(AdapterErrorClass.TransientNetwork, "GOLDEN_MANUAL_READ_DOWN")], [Accept()]), () => sends++));
        Assert.Equal(1, sends);
        Assert.NotEqual("CONFIRMED", (await ManualStateAsync(w, "m1"))!.Status);

        string payload;
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var queued = await new ManualOrderInvoiceDocumentService(db, null!, new FrozenClock(Start), null!)
                .QueueDeliveryAsync(w.TenantId, Guid.CreateVersion7(), w.Cases["m1"].DocumentId, "manual-again", "corr", CancellationToken.None);
            Assert.True(queued.Succeeded, queued.Error?.Message);
            Assert.Equal(1, queued.Value!.InspectionOnlyCount);
            var jobId = Assert.Single(queued.Value.JobIds);
            payload = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == jobId).Select(x => x.PayloadJson).SingleAsync();
        }

        await w.StepAsync("sent-again", payload, Counting(Ports([shown ? Proof() : Fresh], [Accept()]), () => sends++));
        Assert.Equal((1, status), (sends, (await ManualStateAsync(w, "m1"))!.Status));
    }

    private static GoldenInvoicePorts Counting(GoldenInvoicePorts ports, Action sent)
    {
        ports.WhileSending = () => { sent(); return Task.CompletedTask; };
        return ports;
    }

    private async Task<ManualOrderInvoiceDeliveryState?> ManualStateAsync(ManualWorld w, string code)
    {
        await using var db = fixture.CreateContext();
        var documentId = w.Cases[code].DocumentId;
        return await db.ManualOrderInvoiceDeliveryStates.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == w.TenantId && x.DocumentId == documentId);
    }
}
