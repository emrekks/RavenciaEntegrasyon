using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Draft creation, the detail read and validation (CreateDraftAsync, GetAsync, ValidateAsync), written before they left the
// InvoicingBillingService facade (B7). One scenario, run through whatever owns the three calls: it drafts, reads and validates
// an invoice and pins the refusals on the way. Nothing here submits: a draft or a validated invoice queues no job and the
// provider is never asked for a status or a submission.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    private sealed record DraftCalls(
        Func<Guid, CreateInvoiceCommand, string, CancellationToken, Task<ServiceResult<InvoiceDetailView>>> Create,
        Func<Guid, Guid, CancellationToken, Task<ServiceResult<InvoiceDetailView>>> Get,
        Func<Guid, Guid, long, CancellationToken, Task<ServiceResult<InvoiceDetailView>>> Validate);

    [PostgreSqlFact]
    public async Task Drafts_ThroughTheFacade_DraftReadAndValidateOneSaleInvoice_AndQueueNothing()
    {
        var world = NewWorld("drafts-facade");
        await WithWorldAsync(world, async () =>
        {
            await using var db = fixture.CreateContext();
            var provider = new FakeProvider();
            var billing = Service(db, world, provider);
            await AssertDraftScenarioAsync(world, provider, new DraftCalls(billing.CreateDraftAsync, billing.GetAsync, billing.ValidateAsync));
        });
    }

    // The same scenario on InvoiceDraftService built on its own, wired the way the facade wires it.
    [PostgreSqlFact]
    public async Task InvoiceDraftService_BuiltOnItsOwn_DraftsReadsAndValidatesOneSaleInvoice_AndQueuesNothing()
    {
        var world = NewWorld("drafts-direct");
        await WithWorldAsync(world, async () =>
        {
            await using var db = fixture.CreateContext();
            var provider = new FakeProvider();
            var drafts = Drafts(db, world, provider);
            await AssertDraftScenarioAsync(world, provider, new DraftCalls((tenantId, command, key, token) => drafts.CreateDraftAsync(tenantId, command, key, token), drafts.GetAsync, drafts.ValidateAsync));
        });
    }

    private InvoiceDraftService Drafts(AppDbContext db, World world, IInvoiceProviderPort provider)
    {
        var lineResolver = LineResolver(db, world, provider);
        var jobCommands = new InvoiceJobCommands(db, null!, new ConfigurationBuilder().AddInMemoryCollection(OpenWrites).Build(), fixture.TimeProvider, lineResolver);
        return new(db, fixture.TimeProvider, provider, world.Protection.CreateProtector("MarketplaceHub.InvoicePartySnapshot.v1"), lineResolver, jobCommands,
            new InvoiceLinkRevocationService(db, fixture.TimeProvider, marketplace: null, jobCommands), new InvoiceWorkspaceReader(db, fixture.TimeProvider));
    }

    private async Task AssertDraftScenarioAsync(World world, FakeProvider provider, DraftCalls calls)
    {
        var tenantId = world.Tenant.Id;
        var none = CancellationToken.None;
        CreateInvoiceCommand Sale(Guid? packageId = null) => new(world.Order.Id, packageId ?? world.Package.Id, world.Provider.Id, null);

        // The panel issues no adjustment; an unknown order and a package of another order are refused before anything is read.
        Assert.Equal((InvoiceIssuePolicy.AdjustmentFlowUnavailableCode, 422),
            RefusalOf(await calls.Create(tenantId, new CreateInvoiceCommand(world.Order.Id, world.Package.Id, world.Provider.Id, Guid.CreateVersion7()), "drafts-adjustment", none)));
        Assert.Equal(("ORDER_NOT_FOUND", 404),
            RefusalOf(await calls.Create(tenantId, new CreateInvoiceCommand(Guid.CreateVersion7(), null, world.Provider.Id, null), "drafts-no-order", none)));
        Assert.Equal(("VALIDATION_FAILED", 422), RefusalOf(await calls.Create(tenantId, Sale(Guid.CreateVersion7()), "drafts-foreign-package", none)));
        Assert.False(await ReadAsync(read => read.Invoices.AnyAsync(x => x.TenantId == tenantId)));

        // The sale draft: order-level (no package on the invoice), the order's amounts, one line, the receiver frozen.
        var created = await calls.Create(tenantId, Sale(), "drafts-sale", none);
        Assert.True(created.Succeeded, created.Error?.Message);
        var draft = created.Value!;
        Assert.Equal((world.Order.Id, world.Order.OrderNumber, (Guid?)null, world.Provider.Id, "EARSIVFATURA", "SALE", "DRAFT", "TRY"),
            (draft.OrderId, draft.OrderNumber, draft.PackageId, draft.ProviderConnectionId, draft.InvoiceType, draft.SequencePurpose, draft.Status, draft.Currency));
        Assert.Equal((100m, 0m, 20m, 120m, 1L), (draft.TaxExclusiveTotal, draft.DiscountTotal, draft.TaxTotal, draft.PayableTotal, draft.Version));
        Assert.Equal(InvoiceAmounts.TurkishInvoiceNote(120m), draft.Note);
        var line = Assert.Single(draft.Lines);
        Assert.Equal((1, "Karakterizasyon ürünü", "ADET", 1m, 100m, 20m, 20m, 120m),
            (line.LineSequence, line.Description, line.Unit, line.Quantity, line.UnitPrice, line.VatRate, line.VatAmount, line.LineTotal));
        Assert.Empty(draft.Documents);
        Assert.Empty(draft.Attempts);
        Assert.Empty(draft.Deliveries);
        Assert.False(draft.IssuedAtProvider);
        var stored = await ReadAsync(read => read.Invoices.AsNoTracking().SingleAsync(x => x.TenantId == tenantId));
        Assert.Equal((draft.Id, true, "drafts-sale", (DateTimeOffset?)null), (stored.Id, stored.OrderFiscalGuarded, stored.IdempotencyKey, stored.NoInvoiceDueAcknowledgedAt));
        Assert.Equal(["RECEIVER"], await ReadAsync(read => read.InvoicePartySnapshots.Where(x => x.InvoiceId == draft.Id).Select(x => x.Role).ToListAsync()));

        // The same key answers with the same draft; another key for the same order is the second invoice the guard refuses.
        var replay = await calls.Create(tenantId, Sale(), "drafts-sale", none);
        Assert.True(replay.Succeeded, replay.Error?.Message);
        Assert.Equal((draft.Id, 1L), (replay.Value!.Id, replay.Value.Version));
        Assert.Equal(("INVOICE_ALREADY_EXISTS", 409), RefusalOf(await calls.Create(tenantId, Sale(), "drafts-second", none)));
        Assert.Equal(1, await ReadAsync(read => read.Invoices.CountAsync(x => x.TenantId == tenantId)));

        // The detail read: an unknown invoice and another tenant's are not found.
        var detail = await calls.Get(tenantId, draft.Id, none);
        Assert.True(detail.Succeeded, detail.Error?.Message);
        Assert.Equal((draft.Id, "DRAFT", 1L), (detail.Value!.Id, detail.Value.Status, detail.Value.Version));
        Assert.Equal(("RESOURCE_NOT_FOUND", 404), RefusalOf(await calls.Get(tenantId, Guid.CreateVersion7(), none)));
        Assert.Equal(("RESOURCE_NOT_FOUND", 404), RefusalOf(await calls.Get(Guid.CreateVersion7(), draft.Id, none)));

        // Validation: a stale version is refused untouched; the current one makes the draft Ready (two version steps).
        Assert.Equal(("CONCURRENCY_CONFLICT", 412), RefusalOf(await calls.Validate(tenantId, draft.Id, draft.Version + 1, none)));
        Assert.Equal(("RESOURCE_NOT_FOUND", 404), RefusalOf(await calls.Validate(tenantId, Guid.CreateVersion7(), 1, none)));
        var validated = await calls.Validate(tenantId, draft.Id, draft.Version, none);
        Assert.True(validated.Succeeded, validated.Error?.Message);
        Assert.Equal(("READY", 3L, (string?)null), (validated.Value!.Status, validated.Value.Version, validated.Value.LastErrorCode));
        // A Ready invoice is validated no further.
        Assert.Equal(("INVOICE_STATE_INVALID", 409), RefusalOf(await calls.Validate(tenantId, draft.Id, validated.Value.Version, none)));

        // Nothing was submitted or queued, and the provider was not asked for a status.
        var after = await ReadAsync(read => read.Invoices.AsNoTracking().SingleAsync(x => x.Id == draft.Id));
        Assert.Equal((InvoiceStatus.Ready, (DateTimeOffset?)null, (string?)null), (after.Status, after.IssuedAt, after.ExternalReference));
        Assert.False(await ReadAsync(read => read.IntegrationJobs.AnyAsync(x => x.TenantId == tenantId)));
        Assert.False(await ReadAsync(read => read.InvoiceSubmissionAttempts.AnyAsync(x => x.TenantId == tenantId)));
        Assert.Equal(0, provider.Reads);
    }
}
