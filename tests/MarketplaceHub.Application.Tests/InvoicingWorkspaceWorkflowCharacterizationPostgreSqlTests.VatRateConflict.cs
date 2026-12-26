using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "KDV Oranı Uyuşmuyor" (owner, 26 Dec 2026: "Dursun, bana sor"): the marketplace reported another VAT rate than the panel holds.
// Every way to an invoice stops until the owner picks one of the rates, and a pick stands only between the rates it was made between.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    // The order line's product card, matched by its SKU.
    private void AddCard(AppDbContext db, World world, decimal vatRate, int line = 0)
    {
        var (product, variant) = CatalogVariant(world, world.Lines[line].Sku, vatRate);
        db.Products.Add(product);
        db.ProductVariants.Add(variant);
    }

    private async Task SetCardAsync(World world, decimal vatRate)
    {
        await using var db = fixture.CreateContext();
        Assert.Equal(1, await db.ProductModels.Where(x => x.TenantId == world.Tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(model => model.VatRate, vatRate)));
    }

    private static InvoiceVatRateChoice Pick(InvoiceWorkspacePreviewItem row, decimal rate)
    {
        var asked = Assert.Single(row.VatRateConflicts!);
        return new(asked.OrderLineId, rate, asked.ReportedRate, asked.StoredRate, asked.CardRate);
    }

    private async Task<InvoiceWorkspacePreviewItem> RowWithAsync(World world, params InvoiceVatRateChoice[] picks) =>
        Assert.Single((await PreviewAsync(world, [new(world.Order.Id, world.Package.Id, world.Provider.Id, false, picks)])).Value!);

    private async Task<InvoiceWorkspaceConfirmItemResult> ConfirmWithAsync(World world, InvoiceWorkspacePreviewItem row, string key, params InvoiceVatRateChoice[] picks)
    {
        await using var db = fixture.CreateContext();
        var confirmed = await Service(db, world).ConfirmWorkspaceInvoicesAsync(world.Tenant.Id, new InvoiceWorkspacePreviewConfirmRequest(
            [new(row.OrderId, row.PackageId, row.ProviderConnectionId, row.PreviewDigest, false, picks)], true), key, $"corr-{key}", CancellationToken.None);
        return Assert.Single(confirmed.Value!.Items);
    }

    private async Task<int> InvoiceCountAsync(World world) => await ReadAsync(db => db.Invoices.CountAsync(x => x.TenantId == world.Tenant.Id));

    [PostgreSqlTheory]
    [InlineData(10, 109.09, 10.91)]
    [InlineData(20, 100, 20)]
    public async Task AConflictStopsThePreviewAndThePickedRateIsWhatIsInvoiced(int picked, double net, double vat)
    {
        var world = NewWorld($"vat-pick-{picked}");
        await WithWorldAsync(world, async () =>
        {
            var asked = await RowAsync(world);
            Assert.Equal((false, InvoiceIssuePolicy.LineVatRateChoiceNeeded), (asked.CanConfirm, asked.BlockedReason));
            var line = world.Lines[0];
            Assert.Equal(new InvoiceVatRateConflict(line.Id, line.TitleSnapshot, line.Sku, 20m, 20m, 10m), Assert.Single(asked.VatRateConflicts!));
            // No draft is shown at a rate he did not pick.
            Assert.Empty(asked.Lines);
            Assert.Null(asked.Totals);
            Assert.Equal(("BLOCKED", InvoiceIssuePolicy.LineVatRateChoiceNeeded), (await ConfirmWithAsync(world, asked, "open") is var open ? (open.Status, open.Message) : default));

            var pick = Pick(asked, picked);
            var answered = await RowWithAsync(world, pick);
            Assert.True(answered.CanConfirm, answered.BlockedReason);
            Assert.Equal((decimal)picked, Assert.Single(answered.VatRateConflicts!).ChosenRate);
            Assert.Equal((picked, (decimal)net, (decimal)vat, 120m), ((int)Assert.Single(answered.Lines).VatRate, answered.TaxExclusiveTotal, answered.TaxTotal, answered.PayableTotal));
            // The digest is the answered preview's: the approval without the pick, or with the other one, is stale.
            Assert.Equal("PREVIEW_STALE", (await ConfirmWithAsync(world, answered, "without")).Status);
            Assert.Equal("PREVIEW_STALE", (await ConfirmWithAsync(world, answered, "other", pick with { VatRate = 30 - picked })).Status);
            Assert.Equal(0, await InvoiceCountAsync(world));

            var confirmed = await ConfirmWithAsync(world, answered, "picked", pick);
            Assert.True(confirmed.Status == "QUEUED", confirmed.Message);
            var ports = new SubmissionPorts();
            var result = await SubmitQueuedAsync(world, confirmed.InvoiceId!.Value, ports);
            Assert.True(result.Succeeded, $"{result.ErrorCode}: {result.ErrorSummary}");
            Assert.Single(ports.Sent);
            var stored = await StoredInvoiceAsync(confirmed.InvoiceId.Value);
            Assert.Equal([pick], InvoiceVatRateConflictPolicy.Read(stored.VatRateChoicesJson));
            var invoiced = Assert.Single(await ReadAsync(db => db.InvoiceLines.AsNoTracking().Where(x => x.InvoiceId == stored.Id).ToListAsync()));
            Assert.Equal(((decimal)picked, (decimal)vat, 120m, (decimal)net), (invoiced.VatRate, invoiced.VatAmount, invoiced.LineTotal, stored.TaxExclusiveTotal));
            // Neither the card nor the order line takes the pick.
            Assert.Equal((10m, 20m), (await ReadAsync(db => db.ProductModels.Where(x => x.TenantId == world.Tenant.Id).Select(x => x.VatRate).SingleAsync()) ?? -1m,
                await ReadAsync(db => db.OrderLines.Where(x => x.Id == line.Id).Select(x => x.VatRate).SingleAsync())));
        }, db => AddCard(db, world, 10m));
    }

    // The line's own stored rate is one of the panel's rates, as for the Hepsiburada line a return claim left at 0.
    [PostgreSqlFact]
    public async Task AStoredRateThatIsNotTheReportedOneIsAskedToo()
    {
        var world = NewWorld("vat-stored", PlatformCodes.Hepsiburada);
        world.Lines[0].VatRate = 0m;
        world.Lines[0].SourceSnapshotJson = """{"lineItemId":"1","vatRate":10}""";
        await WithWorldAsync(world, async () =>
        {
            var asked = await RowAsync(world);
            Assert.False(asked.CanConfirm);
            Assert.Equal((10m, 0m, (decimal?)null, (decimal?)null), Assert.Single(asked.VatRateConflicts!) is var conflict ? (conflict.ReportedRate, conflict.StoredRate, conflict.CardRate, conflict.ChosenRate) : default);
            // The 0 is what a claim without a rate left: neither offered nor taken.
            Assert.Equal([10m], asked.VatRateConflicts![0].OfferedRates);
            Assert.False((await RowWithAsync(world, Pick(asked, 0m))).CanConfirm);
            var answered = await RowWithAsync(world, Pick(asked, 10m));
            Assert.True(answered.CanConfirm, answered.BlockedReason);
            Assert.Equal(10.91m, answered.TaxTotal);
        });
    }

    [PostgreSqlFact]
    public async Task ARateThatIsNotOfferedIsRefusedOnEveryPath()
    {
        var world = NewWorld("vat-not-offered");
        await WithWorldAsync(world, async () =>
        {
            var asked = await RowAsync(world);
            var wrong = Pick(asked, 8m);
            var shown = await RowWithAsync(world, wrong);
            Assert.Equal((false, (decimal?)null), (shown.CanConfirm, Assert.Single(shown.VatRateConflicts!).ChosenRate));
            // Two different picks for one line are no pick.
            Assert.False((await RowWithAsync(world, Pick(asked, 10m), Pick(asked, 20m))).CanConfirm);
            Assert.Equal("BLOCKED", (await ConfirmWithAsync(world, shown, "not-offered", wrong)).Status);

            foreach (var picks in new InvoiceVatRateChoice[]?[] { null, [wrong], [Pick(asked, 10m), new(Guid.CreateVersion7(), 10m, 20m, 20m, 10m)] })
            {
                await using var db = fixture.CreateContext();
                var draft = await Service(db, world).CreateDraftAsync(world.Tenant.Id,
                    new CreateInvoiceCommand(world.Order.Id, world.Package.Id, world.Provider.Id, null, true, false, picks), $"vat-draft-{picks?.Length}", CancellationToken.None);
                Assert.Equal((InvoiceIssuePolicy.LineVatRateConflictCode, InvoiceIssuePolicy.LineVatRateConflictFor("TRENDYOL").Message), (draft.Error?.Code, draft.Error?.Message));
            }
            Assert.Equal(0, await InvoiceCountAsync(world));
        }, db => AddCard(db, world, 10m));
    }

    // The card is changed after the approval: the last check stops, nothing is sent, and the invoice waits for the pick. The same
    // rate as the draft's sends that draft; the other one drafts it again.
    [PostgreSqlTheory]
    [InlineData(20)]
    [InlineData(10)]
    public async Task ACardChangedAfterTheApprovalStopsTheIssueAndAsks(int picked)
    {
        var world = NewWorld($"vat-after-{picked}");
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            Assert.True(row.CanConfirm, row.BlockedReason);
            Assert.Null(row.VatRateConflicts);
            var invoiceId = (await ConfirmOneAsync(world, row, "ordinary")).InvoiceId!.Value;
            Assert.Null((await StoredInvoiceAsync(invoiceId)).VatRateChoicesJson);
            await SetCardAsync(world, 10m);

            var ports = new SubmissionPorts();
            var stopped = await SubmitQueuedAsync(world, invoiceId, ports);
            Assert.Equal((false, InvoiceIssuePolicy.LineVatRateConflictCode), (stopped.Succeeded, stopped.ErrorCode));
            Assert.Empty(ports.Sent);
            var waiting = await StoredInvoiceAsync(invoiceId);
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceIssuePolicy.LineVatRateConflictCode), (waiting.Status, waiting.LastErrorCode));

            var asked = await RowAsync(world);
            Assert.Equal((false, InvoiceIssuePolicy.LineVatRateChoiceNeeded, "SUBMIT_RETRY"), (asked.CanConfirm, asked.BlockedReason, asked.NextAction));
            var pick = Pick(asked, picked);
            var again = await ConfirmWithAsync(world, await RowWithAsync(world, pick), "asked", pick);
            Assert.True(again.Status == "QUEUED", again.Message);
            Assert.Equal(picked == 20, again.InvoiceId == invoiceId);
            await using var check = fixture.CreateContext();
            var invoice = await check.Invoices.SingleAsync(x => x.Id == again.InvoiceId);
            Assert.Null(await InvoicePreIssueCheck.CheckAsync(check, invoice, CancellationToken.None));
            Assert.Equal((decimal)picked, await check.InvoiceLines.Where(x => x.InvoiceId == invoice.Id).Select(x => x.VatRate).SingleAsync());
        }, db => AddCard(db, world, 20m));
    }

    // Picked 20 between 20 and 10; the card says 1 now. The pick does not stand any more, though 20 is offered still.
    [PostgreSqlFact]
    public async Task APickMadeBetweenOtherRatesDoesNotStand()
    {
        var world = NewWorld("vat-stale-pick");
        await WithWorldAsync(world, async () =>
        {
            var pick = Pick(await RowAsync(world), 20m);
            var invoiceId = (await ConfirmWithAsync(world, await RowWithAsync(world, pick), "first", pick)).InvoiceId!.Value;
            await SetCardAsync(world, 1m);

            Assert.Null(Assert.Single((await RowWithAsync(world, pick)).VatRateConflicts ?? [new(default, "", null, 0, 0, null)]).ChosenRate);
            var ports = new SubmissionPorts();
            Assert.Equal(InvoiceIssuePolicy.LineVatRateConflictCode, (await SubmitQueuedAsync(world, invoiceId, ports)).ErrorCode);
            Assert.Empty(ports.Sent);
            var asked = await RowWithAsync(world, pick);
            Assert.Equal((false, 1m, (decimal?)null), (asked.CanConfirm, asked.VatRateConflicts![0].CardRate ?? -1m, asked.VatRateConflicts[0].ChosenRate));

            // The card put back: the pick kept on the invoice stands again.
            await SetCardAsync(world, 10m);
            await using var check = fixture.CreateContext();
            Assert.Null(await InvoicePreIssueCheck.CheckAsync(check, await check.Invoices.SingleAsync(x => x.Id == invoiceId), CancellationToken.None));
        }, db => AddCard(db, world, 10m));
    }

    // The draft's own check, for a draft made before the rates parted.
    [PostgreSqlTheory]
    [InlineData(20, null)]
    [InlineData(10, InvoiceIssuePolicy.LineVatRateConflictCode)]
    public async Task TheDraftsOwnCheckAsksToo(int card, string? expected)
    {
        var world = NewWorld($"vat-validate-{card}");
        await WithWorldAsync(world, async () =>
        {
            await using var db = fixture.CreateContext();
            var service = Service(db, world);
            var draft = await service.CreateDraftAsync(world.Tenant.Id, new CreateInvoiceCommand(world.Order.Id, world.Package.Id, world.Provider.Id, null, true), $"validate-{card}", CancellationToken.None);
            Assert.True(draft.Succeeded, draft.Error?.Message);
            await SetCardAsync(world, card);
            var validated = await service.ValidateAsync(world.Tenant.Id, draft.Value!.Id, draft.Value.Version, CancellationToken.None);
            Assert.Equal(expected, validated.Value!.LastErrorCode);
        }, db => AddCard(db, world, 20m));
    }

    // Stopped for another reason a pick does not lift: that reason is said and no rate is asked; a pick sent all the same opens nothing.
    [PostgreSqlTheory]
    [InlineData("marketplace-invoice", "Pazaryeri siparişinde fatura bulundu")]
    [InlineData("creation-off", MarketplaceInvoiceCreationPolicy.DisabledMessage)]
    [InlineData("currency", "")]
    [InlineData("unreadable-line", "")]
    [InlineData("no-credential", "Seçilen E-Faturam bağlantısında etkin kimlik bilgisi yok.")]
    public async Task AnOrderStoppedForAnotherReasonIsNotAsked(string stop, string reason)
    {
        var world = NewWorld($"vat-stop-{stop}");
        if (stop == "marketplace-invoice") world.Package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Invoiced;
        if (stop == "creation-off") world.Marketplace.SettingsJson = """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":false}""";
        if (stop == "currency") world.Order.Currency = "EUR";
        if (stop == "unreadable-line") world.Package.UnreadableLineCount = 1;
        await WithWorldAsync(world, async () =>
        {
            if (stop == "no-credential")
            {
                await using var db = fixture.CreateContext();
                await db.PlatformCredentials.Where(x => x.ConnectionId == world.Provider.Id).ExecuteUpdateAsync(x => x.SetProperty(row => row.RevokedAt, DateTimeOffset.UtcNow));
            }
            var row = await RowAsync(world);
            Assert.False(row.CanConfirm);
            Assert.StartsWith(reason, row.BlockedReason, StringComparison.Ordinal);
            Assert.NotEqual(InvoiceIssuePolicy.LineVatRateChoiceNeeded, row.BlockedReason);
            Assert.Null(row.VatRateConflicts);
            Assert.Single(row.Lines);

            var line = world.Lines[0];
            var pick = new InvoiceVatRateChoice(line.Id, 10m, 20m, 20m, 10m);
            var picked = await RowWithAsync(world, pick);
            Assert.Equal((false, row.BlockedReason), (picked.CanConfirm, picked.BlockedReason));
            var confirmed = await ConfirmWithAsync(world, picked, "stopped", pick);
            Assert.Equal(("BLOCKED", row.BlockedReason), (confirmed.Status, confirmed.Message));
            Assert.Equal(0, await InvoiceCountAsync(world));
        }, db => AddCard(db, world, 10m));
    }

    // A line returned in full is not on the invoice, so nothing is asked about it.
    [PostgreSqlFact]
    public async Task AConflictOnALineTheInvoiceLeavesOutIsNotAsked()
    {
        var world = NewWorld("vat-cancelled-line");
        var cancelled = NewLine(world, "İptal edilen ürün", 1m, 50m);
        cancelled.CancelledQuantity = 1m;
        world.Lines.Add(cancelled);
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            Assert.True(row.CanConfirm, row.BlockedReason);
            Assert.Null(row.VatRateConflicts);
        }, db => AddCard(db, world, 10m, line: 1));
    }

    // Bulk: the order with the open question stays out with its reason, the other goes.
    [PostgreSqlFact]
    public async Task InABulkIssueOnlyTheConflictingOrderIsLeftOut()
    {
        var world = NewWorld("vat-bulk");
        var other = NewOrder(world.Tenant.Id, world.Marketplace.Id, "vat-bulk-other", 120m);
        var otherPackage = NewPackage(world.Tenant.Id, world.Marketplace.Id, other.Id, "vat-bulk-other-package", 120m);
        await WithWorldAsync(world, async () =>
        {
            var rows = (await PreviewAsync(world, [new(world.Order.Id, world.Package.Id, world.Provider.Id), new(other.Id, otherPackage.Id, world.Provider.Id)])).Value!;
            Assert.Equal([false, true], rows.Select(row => row.CanConfirm));
            var confirmed = (await ConfirmAsync(world, rows, "bulk")).Value!.Items;
            Assert.Equal([("BLOCKED", InvoiceIssuePolicy.LineVatRateChoiceNeeded), ("QUEUED", confirmed[1].Message)], confirmed.Select(item => (item.Status, item.Message)));
            Assert.Equal(other.Id, await ReadAsync(db => db.Invoices.Where(x => x.TenantId == world.Tenant.Id).Select(x => x.OrderId).SingleAsync()));
        }, db =>
        {
            AddCard(db, world, 10m);
            db.Orders.Add(other);
            db.ShipmentPackages.Add(otherPackage);
            db.OrderLines.Add(NewLine(world, "Uyuşan ürün", 1m, 120m, other.Id));
        });
    }
}
