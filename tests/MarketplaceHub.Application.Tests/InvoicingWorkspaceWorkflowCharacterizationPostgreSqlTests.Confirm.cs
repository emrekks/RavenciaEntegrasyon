using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ConfirmWorkspaceInvoicesAsync: "Onayla ve Faturayı Kes". Each package is built again from the order as it is now,
// compared with the digest the owner saw, and only then drafted, validated and queued for E-Faturam.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task Confirm_RefusesAnEmptyOrOversizedSelectionAndARepeatedOrder()
    {
        var world = NewWorld("wf-confirm-input");
        await WithWorldAsync(world, async () =>
        {
            await using var db = fixture.CreateContext();
            var service = Service(db, world);
            var empty = await service.ConfirmWorkspaceInvoicesAsync(world.Tenant.Id, new InvoiceWorkspacePreviewConfirmRequest([], true), "k", "c", CancellationToken.None);
            Assert.Equal(("INVOICE_CONFIRM_ITEMS_INVALID", 422, "Onay için 1 ile 200 paket seçilmelidir."), (empty.Error!.Code, empty.Error.Status, empty.Error.Message));
            var tooMany = Enumerable.Range(0, 201).Select(_ => new InvoiceWorkspacePreviewConfirmation(Guid.CreateVersion7(), Guid.CreateVersion7(), world.Provider.Id, "00")).ToArray();
            Assert.Equal("INVOICE_CONFIRM_ITEMS_INVALID", (await service.ConfirmWorkspaceInvoicesAsync(world.Tenant.Id, new(tooMany, true), "k", "c", CancellationToken.None)).Error!.Code);
            var twice = new InvoiceWorkspacePreviewConfirmation(world.Order.Id, world.Package.Id, world.Provider.Id, "00");
            var repeated = await service.ConfirmWorkspaceInvoicesAsync(world.Tenant.Id, new([twice, twice], true), "k", "c", CancellationToken.None);
            Assert.Equal(("INVOICE_CONFIRM_DUPLICATE_ORDER", 422), (repeated.Error!.Code, repeated.Error.Status));
        });
    }

    // The happy path of one package: a draft with the previewed amounts, validated, and one submission job in the user
    // lane (single request: -3) whose key names the confirmation, the order and the step. Nothing reaches E-Faturam here.
    [PostgreSqlFact]
    public async Task Confirm_OfOnePackageDraftsValidatesAndQueuesOneSubmission()
    {
        var world = NewWorld("wf-confirm-happy");
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            var result = await ConfirmOneAsync(world, row, "wf-confirm-happy");
            Assert.Equal(("QUEUED", "CREATE_AND_SUBMIT", "Fatura sağlayıcıya güvenli kuyruğa alındı. Kabul ve PDF hazır olduğunda platform iletimi başlayacak."), (result.Status, result.Action, result.Message));
            Assert.Equal(world.Package.Id, result.PackageId);

            await using var db = fixture.CreateContext();
            var invoice = await db.Invoices.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id);
            Assert.Equal((result.InvoiceId, InvoiceStatus.Submitting, "SALE", "EARSIVFATURA"), ((Guid?)invoice.Id, invoice.Status, invoice.SequencePurpose, invoice.InvoiceType));
            Assert.Equal((100m, 0m, 20m, 120m), (invoice.TaxExclusiveTotal, invoice.DiscountTotal, invoice.TaxTotal, invoice.PayableTotal));
            Assert.Equal($"invoice-workspace-order:{world.Order.Id:N}", invoice.IdempotencyKey);
            Assert.NotNull(invoice.IssuedAt);
            Assert.Null(invoice.NoInvoiceDueAcknowledgedAt);
            var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id);
            var key = $"wf-confirm-happy:order:{world.Order.Id:N}:submit";
            Assert.Equal((result.JobId, InvoicingJobTypes.InvoiceSubmit, -3, world.Provider.Id),
                ((Guid?)job.Id, job.JobType, job.Priority, job.ConnectionId));
            Assert.Equal(($"{InvoicingJobTypes.InvoiceSubmit}:{invoice.Id}:{key}", $"{InvoicingJobTypes.InvoiceSubmit}:{invoice.Id}:{key}", "corr-wf-confirm-happy"),
                (job.JobDedupKey, job.EffectIdempotencyKey, job.CorrelationId));
            Assert.Contains(invoice.Id.ToString(), job.PayloadJson);
            Assert.Equal(1, await db.InvoiceLines.CountAsync(x => x.InvoiceId == invoice.Id));
            Assert.True(await db.InvoicePartySnapshots.AnyAsync(x => x.InvoiceId == invoice.Id && x.Role == "RECEIVER"));
            // A new draft is no pre-provider retry: no retry audit.
            Assert.False(await db.AuditLogs.AnyAsync(x => x.TenantId == world.Tenant.Id && x.Action == "EFATURAM_PRE_PROVIDER_RETRY_ENQUEUED"));
        });
    }

    // Several packages are bulk work (-2) and may span marketplaces; each order gets its own draft and job.
    [PostgreSqlFact]
    public async Task Confirm_OfSeveralOrdersOnTwoMarketplacesQueuesEachAsBulkWork()
    {
        var world = NewWorld("wf-confirm-bulk");
        var hepsiburada = NewConnection(world.Tenant.Id, "HEPSIBURADA", "wf-bulk-hb");
        var secondOrder = NewOrder(world.Tenant.Id, hepsiburada.Id, "wf-bulk-hb-order", 120m);
        var secondPackage = NewPackage(world.Tenant.Id, hepsiburada.Id, secondOrder.Id, "wf-bulk-hb-package", 120m);
        var secondLine = NewLine(world, "Hepsiburada ürünü", 1m, 120m, secondOrder.Id);
        await WithWorldAsync(world, async () =>
        {
            var preview = await PreviewAsync(world, [new(world.Order.Id, world.Package.Id, world.Provider.Id), new(secondOrder.Id, secondPackage.Id, world.Provider.Id)]);
            Assert.True(preview.Succeeded, preview.Error?.Message);
            Assert.Equal(["TRENDYOL", "HEPSIBURADA"], preview.Value!.Select(x => x.PlatformCode));
            Assert.All(preview.Value!, row => Assert.True(row.CanConfirm, row.BlockedReason));
            var confirmed = await ConfirmAsync(world, preview.Value!, "wf-confirm-bulk");
            Assert.Equal(["QUEUED", "QUEUED"], confirmed.Value!.Items.Select(x => x.Status));
            var jobs = await ReadAsync(db => db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == world.Tenant.Id).ToListAsync());
            Assert.Equal(2, jobs.Count);
            Assert.All(jobs, job => Assert.Equal((InvoicingJobTypes.InvoiceSubmit, -2), (job.JobType, job.Priority)));
            Assert.Equal(2, await ReadAsync(db => db.Invoices.CountAsync(x => x.TenantId == world.Tenant.Id && x.Status == InvoiceStatus.Submitting)));
        }, db => { db.PlatformConnections.Add(hepsiburada); db.Orders.Add(secondOrder); db.ShipmentPackages.Add(secondPackage); db.OrderLines.Add(secondLine); });
    }

    // The order changed after the owner looked: nothing is drafted, the owner opens the preview again.
    [PostgreSqlFact]
    public async Task Confirm_RefusesAPreviewTheOrderNoLongerMatches()
    {
        var world = NewWorld("wf-confirm-stale");
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            await using (var db = fixture.CreateContext())
                await db.Orders.Where(x => x.Id == world.Order.Id).ExecuteUpdateAsync(x => x.SetProperty(o => o.ShipmentAddressSnapshotJson, """{"city":"İzmir"}"""));
            var result = await ConfirmOneAsync(world, row, "wf-confirm-stale");
            Assert.Equal(("PREVIEW_STALE", "REFRESH_PREVIEW", "Sipariş veya fatura verileri önizlemeden sonra değişti. Güncel bilgileri yeniden açıp kontrol edin.", (Guid?)null),
                (result.Status, result.Action, result.Message, result.JobId));
            // A digest that is not even hexadecimal is stale too.
            var garbled = await ConfirmOneAsync(world, row with { PreviewDigest = "not-a-digest" }, "wf-confirm-garbled");
            Assert.Equal("PREVIEW_STALE", garbled.Status);
            Assert.False(await ReadAsync(db => db.Invoices.AnyAsync(x => x.TenantId == world.Tenant.Id)));
            Assert.False(await ReadAsync(db => db.IntegrationJobs.AnyAsync(x => x.TenantId == world.Tenant.Id)));
        });
    }

    [PostgreSqlFact]
    public async Task Confirm_BlocksAMissingOrderARefusedPreviewAndABlockedRow()
    {
        var world = NewWorld("wf-confirm-blocked");
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            // The order lock finds no order.
            var missing = await ConfirmOneAsync(world, row with { OrderId = Guid.CreateVersion7() }, "wf-confirm-missing");
            Assert.Equal(("BLOCKED", "NONE", "Sipariş bulunamadı."), (missing.Status, missing.Action, missing.Message));
            // The fresh preview refuses (another order's package).
            var foreign = await ConfirmOneAsync(world, row with { PackageId = Guid.CreateVersion7() }, "wf-confirm-foreign");
            Assert.Equal(("BLOCKED", "NONE", "Seçilen paket bu siparişe ait değil."), (foreign.Status, foreign.Action, foreign.Message));
            // The preview cannot be confirmed: its reason, under the digest of the blocked preview.
            await SetPackageAsync(world, p => p.SetProperty(x => x.ManualInvoiceStatus, "UPLOADED"));
            var blockedRow = await RowAsync(world);
            var blocked = await ConfirmOneAsync(world, blockedRow, "wf-confirm-blocked-row");
            Assert.Equal(("BLOCKED", "NONE", blockedRow.BlockedReason), (blocked.Status, blocked.Action, blocked.Message));
            Assert.False(await ReadAsync(db => db.Invoices.AnyAsync(x => x.TenantId == world.Tenant.Id)));
        });
    }

    // The write switch closed between the preview and the confirmation: the fresh preview is blocked, nothing is queued.
    [PostgreSqlFact]
    public async Task Confirm_WithTheWriteSwitchClosedQueuesNothing()
    {
        var world = NewWorld("wf-confirm-closed");
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            var closed = new Dictionary<string, string?> { ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = "true" };
            var result = await ConfirmOneAsync(world, row, "wf-confirm-closed", configuration: closed);
            // The blocked preview's digest differs from the open one only if the data differ; the gate is no data, so the
            // fresh preview matches and is refused for its reason.
            Assert.Equal(("BLOCKED", "NONE", "E-Faturam fatura oluşturma izni kapalı veya doğrulanmamış."), (result.Status, result.Action, result.Message));
            Assert.False(await ReadAsync(db => db.Invoices.AnyAsync(x => x.TenantId == world.Tenant.Id)));
            Assert.False(await ReadAsync(db => db.IntegrationJobs.AnyAsync(x => x.TenantId == world.Tenant.Id)));
        });
    }

    // Owner, 1 Dec 2026: his "Yine de Kes" stays on the invoice for the last check before issuing.
    [PostgreSqlFact]
    public async Task Confirm_OfAnAcknowledgedCancelledOrderKeepsTheAcknowledgementOnTheInvoice()
    {
        var world = NewWorld("wf-confirm-ack");
        world.Lines[0].CancelledQuantity = 1m;
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world, acknowledge: true);
            var withoutAck = await ConfirmOneAsync(world, row, "wf-confirm-noack");
            Assert.Equal(("BLOCKED", InvoiceNoInvoiceDuePolicy.CancelledMessage), (withoutAck.Status, withoutAck.Message));

            var result = await ConfirmOneAsync(world, row, "wf-confirm-ack", acknowledge: true);
            Assert.Equal(("QUEUED", "CREATE_AND_SUBMIT"), (result.Status, result.Action));
            var invoice = await ReadAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id));
            Assert.NotNull(invoice.NoInvoiceDueAcknowledgedAt);
            Assert.Equal(120m, invoice.PayableTotal);
        });
    }

    // A draft that fails validation stays (ValidationFailed) with the owner's review as the way on; nothing is queued.
    [PostgreSqlFact]
    public async Task Confirm_OfADraftThatFailsValidationLeavesItForReview()
    {
        var world = NewWorld("wf-confirm-validation");
        var workingRule = world.Policy.DueRule;
        world.Policy.DueRule = "UNKNOWN";
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            Assert.True(row.CanConfirm, row.BlockedReason);
            var result = await ConfirmOneAsync(world, row, "wf-confirm-validation");
            var invoice = await ReadAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id));
            Assert.Equal(("VALIDATION_FAILED", "REVIEW", (Guid?)invoice.Id, (Guid?)null), (result.Status, result.Action, result.InvoiceId, result.JobId));
            Assert.Equal(InvoiceIssuePolicy.DescribeValidationCode(invoice.LastErrorCode), result.Message);
            Assert.Equal(InvoiceStatus.ValidationFailed, invoice.Status);
            Assert.False(await ReadAsync(db => db.IntegrationJobs.AnyAsync(x => x.TenantId == world.Tenant.Id)));

            // L15-5: still broken, a new approval changes nothing; the cause gone, it drafts the invoice again from the order and sends that.
            var again = await RowAsync(world);
            Assert.Equal((true, "SUBMIT_RETRY"), (again.CanConfirm, again.NextAction));
            Assert.Equal(("VALIDATION_FAILED", (Guid?)invoice.Id), await ConfirmedAsync(again, "wf-confirm-validation-2"));
            Assert.Equal(InvoiceStatus.ValidationFailed, (await ReadAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id))).Status);
            await using (var db = fixture.CreateContext())
                await db.InvoicePolicies.Where(x => x.TenantId == world.Tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(policy => policy.DueRule, workingRule));
            var sent = await ConfirmedAsync(await RowAsync(world), "wf-confirm-validation-3");
            Assert.Equal("QUEUED", sent.Status);
            var stored = await ReadAsync(db => db.Invoices.AsNoTracking().Where(x => x.TenantId == world.Tenant.Id).ToDictionaryAsync(x => x.Id));
            Assert.Equal((2, "REPLACED", InvoiceStatus.CancelledLocal), (stored.Count, stored[invoice.Id].SequencePurpose, stored[invoice.Id].Status));
            Assert.Equal("SALE", stored[sent.InvoiceId!.Value].SequencePurpose);
        });

        async Task<(string Status, Guid? InvoiceId)> ConfirmedAsync(InvoiceWorkspacePreviewItem row, string key)
        {
            var answer = await ConfirmOneAsync(world, row, key);
            return (answer.Status, answer.InvoiceId);
        }
    }

    // Owner, 23 Dec 2026: a gift line (price 0) stays on the invoice at 0 TL, without VAT whatever its rate, and the invoice is issued.
    [PostgreSqlFact]
    public async Task Confirm_OfAFreeLineAtAVatRateIsQueuedWithTheLineAtZero()
    {
        var world = NewWorld("wf-confirm-free-line");
        world.Lines.Add(NewLine(world, "Hediye", 1m, 0m));
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            Assert.True(row.CanConfirm, row.BlockedReason);
            var result = await ConfirmOneAsync(world, row, "wf-confirm-free-line");
            var invoice = await ReadAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id));
            var free = await ReadAsync(db => db.InvoiceLines.AsNoTracking().SingleAsync(x => x.InvoiceId == invoice.Id && x.DescriptionSnapshot == "Hediye"));
            Assert.Equal((20m, 0m, 0m), (free.VatRate, free.VatAmount, free.LineTotal));
            Assert.Equal(("QUEUED", (string?)null), (result.Status, invoice.LastErrorCode));
            Assert.NotNull(result.JobId);
        });
    }

    // An issued invoice waiting for its marketplace delivery: only the delivery is queued (no second fiscal document).
    [PostgreSqlFact]
    public async Task Confirm_OfAnAcceptedInvoiceQueuesOnlyItsDelivery()
    {
        var world = NewWorld("wf-confirm-delivery");
        var invoice = NewInvoice(world, InvoiceStatus.Accepted);
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            Assert.Equal(("DELIVERY_ONLY", true), (row.NextAction, row.CanConfirm));
            // Without the provider's permanent document link the delivery cannot be queued.
            var noLink = await ConfirmOneAsync(world, row, "wf-confirm-nolink");
            Assert.Equal(("BLOCKED", "DELIVERY", "Pazaryerine iletim için kalıcı HTTPS fatura bağlantısı henüz hazır değil.", (Guid?)invoice.Id), (noLink.Status, noLink.Action, noLink.Message, noLink.InvoiceId));

            await using (var db = fixture.CreateContext())
            {
                var asset = new FileAsset { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, Classification = "INVOICE_DOCUMENT", RelativePath = "wf/invoice.pdf", MimeType = "application/pdf", SizeBytes = 10, Sha256 = new string('A', 64), Status = "ACTIVE", CreatedAt = fixture.Now };
                db.FileAssets.Add(asset);
                db.InvoiceDocuments.Add(new InvoiceDocument { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, InvoiceId = invoice.Id, DocumentType = "PDF", FileAssetId = asset.Id, Sha256 = new string('A', 64), PermanentUrl = "https://efaturam.example.test/doc/1", CreatedAt = fixture.Now });
                await db.SaveChangesAsync();
            }
            var result = await ConfirmOneAsync(world, row, "wf-confirm-delivery");
            Assert.Equal(("QUEUED", "DELIVERY_ONLY", "Mali fatura mevcut. Yalnızca pazaryeri iletimi kuyruğa alındı.", (Guid?)invoice.Id), (result.Status, result.Action, result.Message, result.InvoiceId));
            var job = await ReadAsync(db => db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id));
            var key = $"wf-confirm-delivery:order:{world.Order.Id:N}:delivery";
            Assert.Equal((result.JobId, InvoicingJobTypes.MarketplaceDelivery, world.Marketplace.Id, -3, $"{InvoicingJobTypes.MarketplaceDelivery}:{invoice.Id}:{key}"),
                ((Guid?)job.Id, job.JobType, job.ConnectionId, job.Priority, job.JobDedupKey));
            Assert.Equal(InvoiceStatus.MarketplacePending, await ReadAsync(db => db.Invoices.Where(x => x.Id == invoice.Id).Select(x => x.Status).SingleAsync()));
            Assert.Equal(1, await ReadAsync(db => db.Invoices.CountAsync(x => x.TenantId == world.Tenant.Id)));
        }, db => db.Invoices.Add(invoice));
    }

    // A submission E-Faturam refused before creating anything is resent under the same draft when the draft still says
    // what the order says; the retry is audited.
    [PostgreSqlFact]
    public async Task Confirm_OfAProviderRefusedUnchangedDraftQueuesItsRetry()
    {
        var world = NewWorld("wf-confirm-retry");
        await WithWorldAsync(world, async () =>
        {
            var invoiceId = await RefusedDraftAsync(world);
            var row = await RowAsync(world);
            Assert.Equal(("SUBMIT_RETRY", true, (Guid?)invoiceId), (row.NextAction, row.CanConfirm, row.ExistingInvoiceId));
            var result = await ConfirmOneAsync(world, row, "wf-confirm-retry");
            Assert.Equal(("QUEUED", "SUBMIT_RETRY", "Sağlayıcıdan kesin ret alınmış mevcut fatura güvenli biçimde tekrar sıraya alındı.", (Guid?)invoiceId), (result.Status, result.Action, result.Message, result.InvoiceId));
            var job = await ReadAsync(db => db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id));
            Assert.Equal($"{InvoicingJobTypes.InvoiceSubmit}:{invoiceId}:wf-confirm-retry:order:{world.Order.Id:N}:submit-retry", job.JobDedupKey);
            var audit = await ReadAsync(db => db.AuditLogs.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id && x.Action == "EFATURAM_PRE_PROVIDER_RETRY_ENQUEUED"));
            Assert.Equal("no-external-reference:EFATURAM_FISCAL_PAYLOAD_INVALID", audit.Reason);
            var invoice = await ReadAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoiceId));
            Assert.Equal((InvoiceStatus.Submitting, (string?)null), (invoice.Status, invoice.LastErrorCode));
        });
    }

    // The guide (§ Entegrasyonlar, "Faturalama"): while the connection's switch is off the invoice buttons are passive and
    // waiting submissions stop; issued invoices are not affected. A refused draft sent again is a submission, so its
    // preview is blocked like a new invoice's (until 12 Dec 2026 it was offered and only the submission refused it).
    [PostgreSqlFact]
    public async Task Confirm_OfARefusedDraftWithAProviderNumberOrAClosedCreationSwitchIsBlocked()
    {
        var world = NewWorld("wf-confirm-retry-number");
        await WithWorldAsync(world, async () =>
        {
            var invoiceId = await RefusedDraftAsync(world);
            await using (var db = fixture.CreateContext())
                await db.Invoices.Where(x => x.Id == invoiceId).ExecuteUpdateAsync(x => x.SetProperty(i => i.InvoiceNumber, NextInvoiceNumber()));
            var numbered = await ConfirmOneAsync(world, await RowAsync(world), "wf-confirm-retry-number");
            Assert.Equal(("BLOCKED", "REVIEW", "Faturanın sağlayıcıda numarası veya ETTN'si var; yeniden gönderilmedi. Durumu uzlaştırın."), (numbered.Status, numbered.Action, numbered.Message));
        });

        // The marketplace's invoice switch closed after the draft: the preview of the retry is blocked with the switch's own
        // message and the confirmation refuses it before anything is queued.
        var closed = NewWorld("wf-confirm-retry-switch");
        await WithWorldAsync(closed, async () =>
        {
            var invoiceId = await RefusedDraftAsync(closed);
            await using (var db = fixture.CreateContext())
                await db.PlatformConnections.Where(x => x.Id == closed.Marketplace.Id).ExecuteUpdateAsync(x => x.SetProperty(c => c.SettingsJson, """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":false}"""));
            var row = await RowAsync(closed);
            Assert.Equal(("SUBMIT_RETRY", false, MarketplaceInvoiceCreationPolicy.DisabledMessage), (row.NextAction, row.CanConfirm, row.BlockedReason));
            var result = await ConfirmOneAsync(closed, row, "wf-confirm-retry-switch");
            Assert.Equal(("BLOCKED", "NONE", MarketplaceInvoiceCreationPolicy.DisabledMessage, (Guid?)invoiceId), (result.Status, result.Action, result.Message, result.InvoiceId));
            Assert.False(await ReadAsync(db => db.IntegrationJobs.AnyAsync(x => x.TenantId == closed.Tenant.Id)));
            Assert.Equal(InvoiceStatus.Rejected, await ReadAsync(db => db.Invoices.Where(x => x.Id == invoiceId).Select(x => x.Status).SingleAsync()));
        });
    }

    // The switch on (stated, not only by default): the retry of a refused draft is offered and queued as before. Off: an
    // issued invoice's delivery is no submission and stays offered ("mevcut faturalar etkilenmez").
    [PostgreSqlFact]
    public async Task Confirm_TheInvoiceSwitchGatesRetriesButNotTheDeliveryOfAnIssuedInvoice()
    {
        var open = NewWorld("wf-confirm-switch-on");
        open.Marketplace.SettingsJson = """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":true,"PanelInvoices":true}""";
        await WithWorldAsync(open, async () =>
        {
            var invoiceId = await RefusedDraftAsync(open);
            var row = await RowAsync(open);
            Assert.Equal(("SUBMIT_RETRY", true, (string?)null), (row.NextAction, row.CanConfirm, row.BlockedReason));
            var result = await ConfirmOneAsync(open, row, "wf-confirm-switch-on");
            Assert.Equal(("QUEUED", "SUBMIT_RETRY", (Guid?)invoiceId), (result.Status, result.Action, result.InvoiceId));
        });

        var issued = NewWorld("wf-confirm-switch-off-delivery");
        issued.Marketplace.SettingsJson = """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":false}""";
        var invoice = NewInvoice(issued, InvoiceStatus.Accepted);
        await WithWorldAsync(issued, async () =>
        {
            var row = await RowAsync(issued);
            Assert.Equal(("DELIVERY_ONLY", true), (row.NextAction, row.CanConfirm));
        }, db => db.Invoices.Add(invoice));
    }

    // A refused draft the order no longer matches: never created at the provider, it is set aside (CancelledLocal,
    // REPLACED, audited) and drafted again from the order; created there perhaps (an attempt without a result), it is held.
    [PostgreSqlFact]
    public async Task Confirm_OfARefusedDraftTheOrderOutgrewIsRedraftedOnlyWhenNoAttemptMayHaveIssuedIt()
    {
        var world = NewWorld("wf-confirm-redraft");
        await WithWorldAsync(world, async () =>
        {
            var oldId = await RefusedDraftAsync(world);
            await using (var db = fixture.CreateContext())
                await db.InvoiceLines.Where(x => x.InvoiceId == oldId).ExecuteUpdateAsync(x => x.SetProperty(l => l.DescriptionSnapshot, "Eski açıklama"));
            var result = await ConfirmOneAsync(world, await RowAsync(world), "wf-confirm-redraft");
            Assert.Equal(("QUEUED", "SUBMIT_RETRY", "Sağlayıcıya ulaşmamış fatura güncel siparişten yeniden kuruldu ve önizlemedeki tutarla tekrar sıraya alındı."), (result.Status, result.Action, result.Message));
            Assert.NotEqual(oldId, result.InvoiceId);
            var old = await ReadAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.Id == oldId));
            Assert.Equal((InvoiceStatus.CancelledLocal, "REPLACED", InvoiceWorkspaceWorkflow.RedraftedFromOrderCode, $"replaced:{oldId:N}", false),
                (old.Status, old.SequencePurpose, old.LastErrorCode, old.IdempotencyKey, old.OrderFiscalGuarded));
            var audit = await ReadAsync(db => db.AuditLogs.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id && x.Action == "INVOICE_UNSENT_DRAFT_REDRAFTED"));
            Assert.Equal((oldId.ToString("D"), "pre-provider:EFATURAM_FISCAL_PAYLOAD_INVALID:payable:120.00->120.00"), (audit.TargetId, audit.Reason));
            var fresh = await ReadAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.Id == result.InvoiceId));
            Assert.Equal((InvoiceStatus.Submitting, "SALE"), (fresh.Status, fresh.SequencePurpose));
        });

        var held = NewWorld("wf-confirm-redraft-held");
        await WithWorldAsync(held, async () =>
        {
            var oldId = await RefusedDraftAsync(held);
            await using (var db = fixture.CreateContext())
            {
                await db.InvoiceLines.Where(x => x.InvoiceId == oldId).ExecuteUpdateAsync(x => x.SetProperty(l => l.LineTotal, 119m));
                db.InvoiceSubmissionAttempts.Add(new InvoiceSubmissionAttempt { Id = Guid.CreateVersion7(), TenantId = held.Tenant.Id, InvoiceId = oldId, AttemptNumber = 1, RequestHash = "h", Outcome = "STARTED", StartedAt = fixture.Now.AddDays(-1) });
                await db.SaveChangesAsync();
            }
            var result = await ConfirmOneAsync(held, await RowAsync(held), "wf-confirm-redraft-held");
            Assert.Equal(("BLOCKED", "REVIEW", (Guid?)oldId), (result.Status, result.Action, result.InvoiceId));
            Assert.StartsWith("Kayıtlı fatura tutarları güncel önizlemeyle eşleşmiyor", result.Message);
            Assert.Equal(1, await ReadAsync(db => db.Invoices.CountAsync(x => x.TenantId == held.Tenant.Id)));
        });
    }

    // A redraft that fails validation is undone: the refused draft stays as it was (retryable) instead of a new draft stuck
    // in review, and the answer names the refused draft.
    [PostgreSqlFact]
    public async Task Confirm_UndoesARedraftThatFailsValidation()
    {
        var world = NewWorld("wf-confirm-redraft-invalid");
        await WithWorldAsync(world, async () =>
        {
            var oldId = await RefusedDraftAsync(world);
            await using (var db = fixture.CreateContext())
            {
                await db.InvoiceLines.Where(x => x.InvoiceId == oldId).ExecuteUpdateAsync(x => x.SetProperty(l => l.DescriptionSnapshot, "Eski açıklama"));
                await db.InvoicePolicies.Where(x => x.TenantId == world.Tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.DueRule, "UNKNOWN"));
            }
            var result = await ConfirmOneAsync(world, await RowAsync(world), "wf-confirm-redraft-invalid");
            Assert.Equal(("VALIDATION_FAILED", "REVIEW", (Guid?)oldId), (result.Status, result.Action, result.InvoiceId));
            var invoices = await ReadAsync(db => db.Invoices.AsNoTracking().Where(x => x.TenantId == world.Tenant.Id).ToListAsync());
            var old = Assert.Single(invoices);
            Assert.Equal((oldId, InvoiceStatus.Rejected, "SALE"), (old.Id, old.Status, old.SequencePurpose));
            Assert.False(await ReadAsync(db => db.AuditLogs.AnyAsync(x => x.TenantId == world.Tenant.Id && x.Action == "INVOICE_UNSENT_DRAFT_REDRAFTED")));
        });
    }

    // A concurrent fiscal write: the item is a conflict and nothing of it stays tracked for the next item.
    [PostgreSqlFact]
    public async Task Confirm_ReportsAConcurrentWriteAsAConflict()
    {
        var world = NewWorld("wf-confirm-conflict");
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            // The save that inserts the invoice fails as a concurrent fiscal write would (unique violation of the slot).
            await using var db = fixture.CreateContextWith(new FailFirstInvoiceInsert());
            var confirmed = await Service(db, world).ConfirmWorkspaceInvoicesAsync(world.Tenant.Id,
                new InvoiceWorkspacePreviewConfirmRequest([new(row.OrderId, row.PackageId, row.ProviderConnectionId, row.PreviewDigest)], true), "wf-confirm-conflict", "corr", CancellationToken.None);
            var result = Assert.Single(confirmed.Value!.Items);
            Assert.Equal(("CONFLICT", "REFRESH_PREVIEW", "Bu paket için eşzamanlı bir fatura işlemi oluştu. Güncel durumu yenileyin; tekrar mali fatura oluşturulmadı.", (Guid?)null),
                (result.Status, result.Action, result.Message, result.InvoiceId));
            Assert.False(await ReadAsync(read => read.IntegrationJobs.AnyAsync(x => x.TenantId == world.Tenant.Id)));
            Assert.False(await ReadAsync(read => read.Invoices.AnyAsync(x => x.TenantId == world.Tenant.Id)));
        });
    }

    private sealed class FailFirstInvoiceInsert : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private bool fired;

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!fired && eventData.Context!.ChangeTracker.Entries<Invoice>().Any(entry => entry.State == EntityState.Added))
            {
                fired = true;
                throw new DbUpdateException("Simulated concurrent fiscal write.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    // A draft refused by the provider before it created anything (a local payload refusal), with the lines and receiver of
    // today's order, as the confirmation itself would have drafted it.
    private async Task<Guid> RefusedDraftAsync(World world)
    {
        Guid id;
        await using (var db = fixture.CreateContext())
        {
            var created = await Service(db, world).CreateDraftAsync(world.Tenant.Id,
                new CreateInvoiceCommand(world.Order.Id, world.Package.Id, world.Provider.Id, null, true), $"invoice-workspace-order:{world.Order.Id:N}", CancellationToken.None);
            Assert.True(created.Succeeded, created.Error?.Message);
            id = created.Value!.Id;
        }
        await using (var db = fixture.CreateContext())
            await db.Invoices.Where(x => x.Id == id).ExecuteUpdateAsync(x => x
                .SetProperty(i => i.Status, InvoiceStatus.Rejected)
                .SetProperty(i => i.LastErrorCode, "EFATURAM_FISCAL_PAYLOAD_INVALID")
                .SetProperty(i => i.UpdatedAt, fixture.Now.AddDays(-1)));
        return id;
    }
}
