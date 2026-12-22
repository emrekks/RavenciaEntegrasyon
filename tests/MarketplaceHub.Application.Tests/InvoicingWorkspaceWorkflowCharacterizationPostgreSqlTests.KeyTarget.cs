using MarketplaceHub.Api.Invoicing;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The invoice side of "a key belongs to what it was issued for" (B28, B01 of the review of 22 Dec 2026): a draft's key answers only
// for its own order, a confirmation never queues another order's invoice, and "Onayla ve Faturayı Kes" sent again answers with its result.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    private (Order Order, ShipmentPackage Package, OrderLine Line) SecondOrder(World world, string code, decimal gross)
    {
        var order = NewOrder(world.Tenant.Id, world.Marketplace.Id, $"{code}-b", gross);
        return (order, NewPackage(world.Tenant.Id, world.Marketplace.Id, order.Id, $"{code}-b-package", gross), NewLine(world, "İkinci siparişin ürünü", 1m, gross, order.Id));
    }

    private async Task<ServiceResult<InvoiceDetailView>> DraftAsync(World world, Order order, ShipmentPackage package, string key)
    {
        await using var db = fixture.CreateContext();
        return await Service(db, world).CreateDraftAsync(world.Tenant.Id, new CreateInvoiceCommand(order.Id, package.Id, world.Provider.Id, null), key, CancellationToken.None);
    }

    private Task<List<string>> SubmitsAsync(World world) =>
        ReadAsync(db => db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == world.Tenant.Id && x.JobType == InvoicingJobTypes.InvoiceSubmit).Select(x => x.PayloadJson).ToListAsync());

    [PostgreSqlFact]
    public async Task Draft_UnderAnotherOrdersKey_IsRefusedAndNeverAnsweredWithItsInvoice()
    {
        var world = NewWorld("b28");
        var (order, package, line) = SecondOrder(world, "b28", 240m);
        await WithWorldAsync(world, async () =>
        {
            var a = await DraftAsync(world, world.Order, world.Package, "ESKI-ANAHTAR");
            Assert.True(a.Succeeded, a.Error?.Message);
            Assert.Equal(a.Value!.Id, (await DraftAsync(world, world.Order, world.Package, "ESKI-ANAHTAR")).Value?.Id);

            var b = await DraftAsync(world, order, package, "ESKI-ANAHTAR");
            Assert.Equal((409, "IDEMPOTENCY_KEY_REUSED"), (b.Error!.Status, b.Error.Code));
            // The panel's own confirmation key of an order cannot be taken by another order's draft.
            var squatting = await DraftAsync(world, order, package, $"invoice-workspace-order:{world.Order.Id:N}");
            Assert.Equal((409, "IDEMPOTENCY_KEY_REUSED"), (squatting.Error!.Status, squatting.Error.Code));
            Assert.Equal([a.Value.Id], await ReadAsync(db => db.Invoices.Where(x => x.TenantId == world.Tenant.Id).Select(x => x.Id).ToListAsync()));

            var own = await DraftAsync(world, order, package, "YENI-ANAHTAR");
            Assert.Equal((order.Id, 240m), (own.Value!.OrderId, own.Value.PayableTotal));
        }, db => db.AddRange(order, package, line));
    }

    // The same order with another choice under the key: another provider, the internet sale information, or without the "Yine de Kes" the
    // invoice was cut on. An acknowledgement the order did not need leaves no trace, so it does not refuse the repeat.
    [PostgreSqlFact]
    public async Task Draft_WithAnotherChoiceUnderItsKey_IsRefused()
    {
        var world = NewWorld("b28f");
        await WithWorldAsync(world, async () =>
        {
            var asked = new CreateInvoiceCommand(world.Order.Id, world.Package.Id, world.Provider.Id, null);
            async Task<(Guid? Id, string? Code)> Draft(CreateInvoiceCommand command)
            {
                await using var db = fixture.CreateContext();
                var answer = await Service(db, world).CreateDraftAsync(world.Tenant.Id, command, "SECIM", CancellationToken.None);
                return (answer.Value?.Id, answer.Error?.Code);
            }
            var made = await Draft(asked);
            Assert.NotNull(made.Id);
            Assert.Equal((null, "IDEMPOTENCY_KEY_REUSED"), await Draft(asked with { ProviderConnectionId = Guid.CreateVersion7() }));
            Assert.Equal((null, "IDEMPOTENCY_KEY_REUSED"), await Draft(asked with { IncludeInternetSalesInfo = true }));
            // An adjustment is refused before its key is read, and never answered with the sale invoice.
            Assert.Equal((null, InvoiceIssuePolicy.AdjustmentFlowUnavailable.Code), await Draft(asked with { OriginalInvoiceId = made.Id }));
            Assert.Equal(made, await Draft(asked with { AcknowledgeNoInvoiceDue = true }));
            await ReadAsync(db => db.Invoices.Where(x => x.Id == made.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.NoInvoiceDueAcknowledgedAt, DateTimeOffset.UtcNow)));
            Assert.Equal((null, "IDEMPOTENCY_KEY_REUSED"), await Draft(asked));
            Assert.Equal(made, await Draft(asked with { AcknowledgeNoInvoiceDue = true }));
        });
    }

    // Two orders' drafts under one key at the same moment: one invoice, and a clean refusal for the other.
    [PostgreSqlFact]
    public async Task Draft_OfTwoOrdersWithOneKeyAtTheSameMoment_IsOneInvoiceAndOneRefusal()
    {
        var world = NewWorld("b28r");
        var (order, package, line) = SecondOrder(world, "b28r", 120m);
        await WithWorldAsync(world, async () =>
        {
            var both = new IdempotencyTargetKit.SaveBarrier(context => context.ChangeTracker.Entries<Invoice>().Any(x => x.State == EntityState.Added));
            var answers = await Task.WhenAll(new[] { (world.Order, world.Package), (order, package) }.Select(target => Task.Run(async () =>
            {
                await using var db = fixture.CreateContextWith(both);
                return await Service(db, world).CreateDraftAsync(world.Tenant.Id, new CreateInvoiceCommand(target.Item1.Id, target.Item2.Id, world.Provider.Id, null), "TEK-ANAHTAR", CancellationToken.None);
            })));
            Assert.True(both.Met);
            var made = Assert.Single(answers, answer => answer.Succeeded);
            Assert.Equal((409, "IDEMPOTENCY_KEY_REUSED"), answers.Single(answer => !answer.Succeeded).Error is { } refused ? (refused.Status, refused.Code) : default);
            Assert.Equal([made.Value!.Id], await ReadAsync(db => db.Invoices.Where(x => x.TenantId == world.Tenant.Id).Select(x => x.Id).ToListAsync()));
        }, db => db.AddRange(order, package, line));
    }

    // A draft from before the check may already sit under another order's panel key: with equal totals the confirmation of B queued A's
    // invoice (B28). The order is compared now, whatever the amounts say.
    [PostgreSqlTheory]
    [InlineData(120)]
    [InlineData(240)]
    public async Task Confirm_WhoseDraftKeyHoldsAnotherOrdersInvoice_QueuesNothing(int amountOfB)
    {
        var world = NewWorld($"b28c{amountOfB}");
        var (order, package, line) = SecondOrder(world, $"b28c{amountOfB}", amountOfB);
        await WithWorldAsync(world, async () =>
        {
            var drafted = (await DraftAsync(world, world.Order, world.Package, "A-ANAHTARI")).Value!.Id;
            await ReadAsync(db => db.Invoices.Where(x => x.Id == drafted).ExecuteUpdateAsync(set => set.SetProperty(x => x.IdempotencyKey, $"invoice-workspace-order:{order.Id:N}")));

            var row = Assert.Single((await PreviewAsync(world, [new(order.Id, package.Id, world.Provider.Id)])).Value!);
            Assert.True(row.CanConfirm, row.BlockedReason);
            var confirmed = await ConfirmOneAsync(world, row, "b-onay");
            Assert.Equal(("BLOCKED", (Guid?)null, (Guid?)null), (confirmed.Status, confirmed.InvoiceId, confirmed.JobId));
            Assert.Contains("fatura", confirmed.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(await SubmitsAsync(world));
            var untouched = Assert.Single(await ReadAsync(db => db.Invoices.AsNoTracking().Where(x => x.TenantId == world.Tenant.Id).ToListAsync()));
            Assert.Equal((drafted, world.Order.Id, InvoiceStatus.Draft), (untouched.Id, untouched.OrderId, untouched.Status));
        }, db => db.AddRange(order, package, line));
    }

    private sealed class CountingProcessor : IInvoicingJobProcessor
    {
        public int Runs;
        public Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken) { Runs++; return Task.FromResult(JobExecutionResult.Success()); }
    }

    // The job is left to the worker: nothing runs in the request.
    private sealed class IdleRunner : IInvoiceInlineRunner
    {
        public Task<InlineInvoiceOutcome> RunAsync(Guid tenantId, Guid invoiceId, Guid firstJobId, DateTimeOffset deadline, CancellationToken cancellationToken) => Task.FromResult(new InlineInvoiceOutcome("IN_PROGRESS", "sırada", null));
    }

    // InvoiceInlineRunner clears the change tracker on purpose; the request's own record was tracked there and was lost with it (B01).
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Confirm_SentAgainWithItsKey_AnswersWithItsResultAndIssuesNothingMore(bool runInline)
    {
        const string path = "/api/v1/invoice-workspace/confirm";
        var world = NewWorld($"b01c{runInline}");
        await WithWorldAsync(world, async () =>
        {
            var processor = new CountingProcessor();
            var row = await RowAsync(world);
            Assert.True(row.CanConfirm, row.BlockedReason);
            async Task<IdempotencyTargetKit.Answer> SendAsync()
            {
                await using var db = fixture.CreateContext();
                IInvoiceInlineRunner runner = runInline ? new InvoiceInlineRunner(db, JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider), processor, fixture.TimeProvider) : new IdleRunner();
                var request = new InvoiceWorkspacePreviewConfirmRequest([new InvoiceWorkspacePreviewConfirmation(row.OrderId, row.PackageId, row.ProviderConnectionId, row.PreviewDigest, false)], true);
                return await IdempotencyTargetKit.SendAsync(db, world.Tenant.Id, path, "K1", async http =>
                    await (await InvoicingEndpoints.ConfirmWorkspaceAsync(request, http, Service(db, world), runner)).ExecuteAsync(http), $"{{\"digest\":\"{row.PreviewDigest}\"}}");
            }
            async Task<(int, int, int)> CountsAsync() => (await ReadAsync(db => db.Invoices.CountAsync(x => x.TenantId == world.Tenant.Id)), (await SubmitsAsync(world)).Count, processor.Runs);

            var first = await SendAsync();
            Assert.Equal((200, (string?)null), (first.Status, first.Thrown));
            Assert.Equal(("COMPLETED", 200, true), await IdempotencyTargetKit.RecordAsync(world.Tenant.Id, path));
            Assert.Equal((1, 1, runInline ? 1 : 0), await CountsAsync());
            var again = await SendAsync();
            Assert.Equal((200, first.Body), (again.Status, again.Body));
            Assert.Equal((1, 1, runInline ? 1 : 0), await CountsAsync());
            await ReadAsync(db => db.ApiIdempotencyRecords.Where(x => x.TenantId == world.Tenant.Id).ExecuteDeleteAsync());
        });
    }
}
