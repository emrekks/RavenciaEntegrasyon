using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The safety nets for splitting InvoiceWorkspaceReader.MaterializeWorkspacePageAsync and
// InvoiceWorkspaceWorkflow.ConfirmWorkspaceInvoicesAsync (method split round 10, 15 Dec 2026), written by the code before
// the split. The page: one tenant with an order for every source a row reads (invoice documents and links, delivery states
// and attempts, a manual document and its delivery, read issues shown and hidden, earlier marketplace references, cancelled
// and returned lines, two packages), each row whole, and every statement the three reads ran. The confirmation: one story
// per outcome, with the items' answers, the invoices, jobs and audit rows left behind, and every statement and transaction
// step in order (StatementTrace). Rewrite a golden only on purpose:
//   MARKETPLACEHUB_UPDATE_GOLDENS=InvoiceWorkspacePage/page-rows.golden.json or InvoiceWorkspaceConfirm/confirm-stories.golden.json
// (GoldenUpdatePolicy), then read the diff.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    private sealed record PageOrder(Order Order, ShipmentPackage Package, List<OrderLine> Lines);

    [PostgreSqlFact]
    public async Task WorkspacePage_RowsAndStatementsOfAFixedTenantMatchTheirGolden()
    {
        using var culture = JobGolden.InvariantCulture();
        const int s = 200;
        var world = Pinned(NewWorld("wf-page"), s);
        var next = 100;
        Guid Id() => GoldenId(s, next++);
        var seeds = new List<Action<AppDbContext>>();
        var orderCount = 0;

        // An order of the tenant with one delivered package; each later order was delivered an hour before the one before.
        PageOrder AddOrder(string name, params (string Title, decimal Price)[] lines)
        {
            var hours = ++orderCount;
            var gross = lines.Sum(line => line.Price);
            var order = NewOrder(world.Tenant.Id, world.Marketplace.Id, $"wf-page-{name}", gross);
            order.Id = Id();
            order.OrderedAt = order.LastRemoteModifiedAt = GoldenNow.AddDays(-3).AddHours(-hours);
            order.CreatedAt = order.UpdatedAt = GoldenNow;
            order.Derived();
            var package = NewPackage(world.Tenant.Id, world.Marketplace.Id, order.Id, $"wf-page-{name}-package", gross);
            package.Id = Id();
            package.StatusOccurredAt = GoldenNow.AddDays(-1).AddHours(-hours);
            package.CreatedAt = package.UpdatedAt = GoldenNow;
            var orderLines = lines.Select((line, index) =>
            {
                var orderLine = NewLine(world, line.Title, 1m, line.Price, order.Id);
                orderLine.Id = Id();
                orderLine.ExternalLineId = $"wf-page-{name}-{index}";
                orderLine.Sku = $"PAGE-{name}-{index}";
                return orderLine;
            }).ToList();
            seeds.Add(db => { db.Orders.Add(order); db.ShipmentPackages.Add(package); db.OrderLines.AddRange(orderLines); });
            return new(order, package, orderLines);
        }

        Invoice AddInvoice(PageOrder target, InvoiceStatus status, string? lastErrorCode = null)
        {
            var invoice = GoldenInvoice(world, s, next++, status);
            invoice.OrderId = target.Order.Id;
            invoice.LastErrorCode = lastErrorCode;
            seeds.Add(db => db.Invoices.Add(invoice));
            return invoice;
        }

        void AddDocument(Invoice invoice, string? permanentUrl, int minutes)
        {
            var asset = new FileAsset { Id = Id(), TenantId = world.Tenant.Id, Classification = "INVOICE_DOCUMENT", RelativePath = $"golden/page-{next}.pdf", MimeType = "application/pdf", SizeBytes = 10, Sha256 = next.ToString("D64"), Status = "ACTIVE", CreatedAt = GoldenNow };
            var document = new InvoiceDocument { Id = Id(), TenantId = world.Tenant.Id, InvoiceId = invoice.Id, DocumentType = "PDF", FileAssetId = asset.Id, Sha256 = asset.Sha256, PermanentUrl = permanentUrl, CreatedAt = GoldenNow.AddMinutes(minutes) };
            seeds.Add(db => { db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); });
        }

        void AddState(Invoice invoice, PageOrder target, string status, string? link, string? reference)
        {
            var state = new MarketplaceDeliveryState
            {
                Id = Id(),
                TenantId = world.Tenant.Id,
                InvoiceId = invoice.Id,
                ConnectionId = world.Marketplace.Id,
                PackageId = target.Package.Id,
                AttemptNumber = 1,
                ExternalIdempotencyKey = $"delivery:{invoice.Id:N}:{target.Package.Id:N}",
                RequestHash = "golden",
                DeliveryType = "LINK",
                Status = status,
                ExternalReference = reference,
                InvoiceLink = link,
                CreatedAt = GoldenNow.AddHours(-2),
                UpdatedAt = GoldenNow.AddHours(-1),
                Version = 1
            };
            seeds.Add(db => db.MarketplaceDeliveryStates.Add(state));
        }

        void AddAttempt(Invoice invoice, PageOrder target, int number, string status, string? reference)
        {
            var attempt = new MarketplaceDelivery
            {
                Id = Id(),
                TenantId = world.Tenant.Id,
                InvoiceId = invoice.Id,
                ConnectionId = world.Marketplace.Id,
                PackageId = target.Package.Id,
                AttemptNumber = number,
                IdempotencyKey = $"golden-page-attempt:{invoice.Id:N}:{number}",
                RequestHash = "golden",
                DeliveryType = "LINK",
                Status = status,
                ExternalReference = reference,
                CreatedAt = GoldenNow.AddHours(-3).AddMinutes(number)
            };
            seeds.Add(db => db.MarketplaceDeliveries.Add(attempt));
        }

        ManualOrderInvoiceDocument AddManualDocument(PageOrder target, string number)
        {
            var document = new ManualOrderInvoiceDocument
            {
                Id = Id(),
                TenantId = world.Tenant.Id,
                OrderId = target.Order.Id,
                ConnectionId = world.Marketplace.Id,
                IdempotencyKey = $"golden-page-manual-{number}",
                DocumentType = "LINK",
                DocumentUrl = $"https://example.test/{number}.pdf",
                InvoiceNumber = number,
                IssuedAt = GoldenNow.AddDays(-2),
                Status = "ACTIVE",
                CreatedAt = GoldenNow,
                UpdatedAt = GoldenNow
            };
            seeds.Add(db => db.ManualOrderInvoiceDocuments.Add(document));
            return document;
        }

        void AddIssue(string key, string code, IssueStatus status = IssueStatus.Open)
        {
            var issue = new OperationalIssue { Id = Id(), TenantId = world.Tenant.Id, DedupeKey = key, Code = code, Summary = $"golden: {code}", Status = status, FirstSeenAt = GoldenNow.AddDays(-1), LastSeenAt = GoldenNow, OccurrenceCount = 1 };
            seeds.Add(db => db.OperationalIssues.Add(issue));
        }

        // 1. No invoice anywhere: the row of a package waiting for its invoice (the world's own order is one more of these).
        AddOrder("plain", ("Düz ürün", 120m));

        // 2. Completed, its delivery confirmed without a recorded link: the platform's link is the invoice's latest document link.
        var linked = AddOrder("linked-by-document", ("Belgeli ürün", 120m));
        var linkedInvoice = AddInvoice(linked, InvoiceStatus.Completed);
        AddDocument(linkedInvoice, "https://efaturam.example.test/doc/older", 1);
        AddDocument(linkedInvoice, "https://efaturam.example.test/doc/newer", 2);
        AddDocument(linkedInvoice, null, 3);
        AddState(linkedInvoice, linked, "CONFIRMED", link: null, reference: "golden-state-reference");

        // 3. Completed, the delivery recorded its own link; an attempt stands beside the state.
        var stated = AddOrder("linked-by-state", ("Bağlantılı ürün", 120m));
        var statedInvoice = AddInvoice(stated, InvoiceStatus.Completed);
        AddDocument(statedInvoice, "https://efaturam.example.test/doc/stated", 1);
        AddState(statedInvoice, stated, "CONFIRMED", link: "https://efaturam.example.test/sent/stated", reference: null);
        AddAttempt(statedInvoice, stated, 1, "CONFIRMED", "golden-attempt-reference");

        // 4. The delivery failed: no state, two attempts (the later one speaks), no document.
        var failed = AddOrder("attempts-only", ("İletilemeyen ürün", 120m));
        var failedInvoice = AddInvoice(failed, InvoiceStatus.MarketplaceFailed, "HEPSIBURADA_REMOTE_ERROR");
        AddAttempt(failedInvoice, failed, 1, "FAILED", "golden-first-attempt");
        AddAttempt(failedInvoice, failed, 2, "UNKNOWN", "golden-second-attempt");

        // 5. A manual document delivered to the marketplace.
        var manual = AddOrder("manual-delivered", ("Elle faturalı ürün", 120m));
        var manualDocument = AddManualDocument(manual, "MAN2026000020005");
        seeds.Add(db => db.ManualOrderInvoiceDeliveryStates.Add(new ManualOrderInvoiceDeliveryState
        {
            Id = Id(),
            TenantId = world.Tenant.Id,
            DocumentId = manualDocument.Id,
            ConnectionId = world.Marketplace.Id,
            PackageId = manual.Package.Id,
            IdempotencyKey = "golden-page-manual-delivery",
            RequestHash = "golden",
            Status = "DELIVERED",
            ErrorCode = "GOLDEN_EARLIER_ERROR",
            AttemptCount = 1,
            CreatedAt = GoldenNow,
            UpdatedAt = GoldenNow
        }));

        // 6. A manual document not delivered, the marketplace showing an invoice of its own with two earlier references.
        var remote = AddOrder("manual-and-remote", ("Pazaryerinde faturalı ürün", 120m));
        remote.Package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Invoiced;
        remote.Package.MarketplaceInvoiceNumber = "TY2026000020006";
        remote.Package.MarketplaceInvoiceUrl = "https://marketplace.example.test/invoice/6.pdf";
        remote.Package.MarketplaceInvoiceObservedAt = GoldenNow.AddHours(-5);
        AddManualDocument(remote, "MAN2026000020006");
        foreach (var (number, hours) in new[] { ("TY2026000020004", 30), ("TY2026000020005", 20) })
            seeds.Add(db => db.MarketplaceInvoiceReferenceHistories.Add(new MarketplaceInvoiceReferenceHistory
            {
                Id = Id(),
                TenantId = world.Tenant.Id,
                OrderId = remote.Order.Id,
                PackageId = remote.Package.Id,
                ConnectionId = world.Marketplace.Id,
                InvoiceNumber = number,
                InvoiceUrl = $"https://marketplace.example.test/invoice/{number}.pdf",
                ChangeReason = "MARKETPLACE_REPORTED",
                ChangedAt = GoldenNow.AddHours(-hours)
            }));

        // 7-9. A read issue of the package, one of the order's reconciliation, one that is not shown, one already resolved.
        var packageIssue = AddOrder("package-read-issue", ("Okunamayan paket ürünü", 120m));
        AddIssue($"trendyol-invoice-package-read:{packageIssue.Package.ConnectionId}:{packageIssue.Package.Id}", "TRENDYOL_INVOICE_READ_FAILED");
        var orderIssue = AddOrder("order-reconciliation-issue", ("Uzlaşmayan sipariş ürünü", 120m));
        AddIssue($"order-invoice-reconciliation:{orderIssue.Order.ConnectionId}:{orderIssue.Order.ExternalOrderId}", "ORDER_INVOICE_RECONCILIATION_FAILED");
        var hiddenIssue = AddOrder("hidden-read-issue", ("Eski paket ürünü", 120m));
        AddIssue($"trendyol-invoice-package-read:{hiddenIssue.Package.ConnectionId}:{hiddenIssue.Package.Id}", "REMOTE_PACKAGE_NOT_FOUND");
        var resolvedIssue = AddOrder("resolved-read-issue", ("Düzelen paket ürünü", 120m));
        AddIssue($"trendyol-invoice-package-read:{resolvedIssue.Package.ConnectionId}:{resolvedIssue.Package.Id}", "TRENDYOL_INVOICE_READ_FAILED", IssueStatus.Resolved);

        // 10. One line cancelled whole: listed last with quantity 0, left out of the count and the amount.
        var cancelled = AddOrder("line-cancelled", ("İptal edilen ürün", 60m), ("Kalan ürün", 60m));
        cancelled.Lines[0].CancelledQuantity = 1m;

        // 11. One line returned, the other kept.
        var returned = AddOrder("line-returned", ("İade edilen ürün", 60m), ("Kalan ürün", 60m));
        var claim = GoldenClaim(world, s);
        claim.OrderId = returned.Order.Id;
        var returnLine = GoldenReturnLine(world, claim, returned.Lines[0], s, next++);
        seeds.Add(db => { db.ReturnClaims.Add(claim); db.ReturnLines.Add(returnLine); });

        // 12. Two packages of one order, each with its line.
        var split = AddOrder("two-packages", ("Birinci paket ürünü", 60m), ("İkinci paket ürünü", 60m));
        split.Package.GrossAmount = split.Package.NetAmount = 60m;
        var second = NewPackage(world.Tenant.Id, world.Marketplace.Id, split.Order.Id, "wf-page-two-packages-second", 60m);
        second.Id = Id();
        second.StatusOccurredAt = split.Package.StatusOccurredAt.AddMinutes(-10);
        second.CreatedAt = second.UpdatedAt = GoldenNow;
        var firstAllocation = GoldenAllocation(world, split.Package, split.Lines[0], s, next++);
        var secondAllocation = GoldenAllocation(world, second, split.Lines[1], s, next++);
        seeds.Add(db => { db.ShipmentPackages.Add(second); db.PackageLineAllocations.AddRange(firstAllocation, secondAllocation); });

        // 13. The marketplace shows an invoice the panel holds no record of.
        var unmatched = AddOrder("remote-only", ("Kaydı olmayan faturalı ürün", 120m));
        unmatched.Package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Invoiced;

        await GoldenCleanAsync(world.Tenant.Id);
        await SeedAsync(world, db => { foreach (var seed in seeds) seed(db); });
        try
        {
            var trace = new StatementTrace();
            await using var db = fixture.CreateContextWith(trace);
            var reader = new InvoiceWorkspaceReader(db, new GoldenClock(GoldenNow));
            var all = await reader.WorkspacePageAsync(world.Tenant.Id, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 50, Tab: "ALL"), CancellationToken.None);
            var invoiced = await reader.WorkspacePageAsync(world.Tenant.Id, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 20, Tab: "INVOICED"), CancellationToken.None);
            // Nothing matches: the page is materialized from no candidate.
            var none = await reader.WorkspacePageAsync(world.Tenant.Id, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 50, Tab: "ALL", Search: "no-such-order"), CancellationToken.None);
            Assert.Equal(16, all.Items.Count);
            Assert.Empty(none.Items);
            ContractFixture.MatchesGolden("InvoiceWorkspacePage/page-rows.golden.json", new { All = all, Invoiced = invoiced, None = none, Statements = trace.Lines() }, GoldenCaller());
        }
        finally { await GoldenCleanAsync(world.Tenant.Id); }
    }

    [PostgreSqlFact]
    public async Task Confirm_StoriesOfFixedWorldsMatchTheirGolden()
    {
        using var culture = JobGolden.InvariantCulture();
        var rows = new List<object>();
        var scenario = 300;

        async Task Story(string name, Action<World>? shape = null, Func<World, int, Action<AppDbContext>>? extra = null, Func<World, int, Task>? arrange = null,
            Func<World, int, IReadOnlyList<InvoiceWorkspacePreviewTarget>>? targets = null,
            Func<World, int, IReadOnlyList<InvoiceWorkspacePreviewConfirmation>, IReadOnlyList<InvoiceWorkspacePreviewConfirmation>>? items = null,
            Func<Exception>? fault = null, bool acknowledge = false, bool confirmAcknowledge = false)
        {
            var s = scenario++;
            var world = NewWorld($"wf-confirm-{s}");
            shape?.Invoke(world);
            Pinned(world, s);
            await GoldenCleanAsync(world.Tenant.Id);
            await SeedAsync(world, extra?.Invoke(world, s));
            try
            {
                if (arrange is not null) await arrange(world, s);
                var asked = targets?.Invoke(world, s) ?? [new InvoiceWorkspacePreviewTarget(world.Order.Id, world.Package.Id, world.Provider.Id, acknowledge)];
                var preview = await PreviewAsync(world, asked, new FakeProvider());
                IReadOnlyList<InvoiceWorkspacePreviewConfirmation> confirmations = preview.Succeeded
                    ? [.. preview.Value!.Select(row => new InvoiceWorkspacePreviewConfirmation(row.OrderId, row.PackageId, row.ProviderConnectionId, row.PreviewDigest, confirmAcknowledge || acknowledge))]
                    : [.. asked.Select(target => new InvoiceWorkspacePreviewConfirmation(target.OrderId, target.PackageId, target.ProviderConnectionId, "", confirmAcknowledge || acknowledge))];
                if (items is not null) confirmations = items(world, s, confirmations);

                var before = await ReadAsync(read => read.Invoices.AsNoTracking().Where(x => x.TenantId == world.Tenant.Id).OrderBy(x => x.CreatedAt).Select(x => x.Id).ToListAsync());
                var trace = new StatementTrace(fault?.Invoke());
                ServiceResult<InvoiceWorkspaceConfirmResult> confirmed;
                bool transactionLeftOpen;
                int tracked;
                await using (var db = fixture.CreateContextWith(trace))
                {
                    confirmed = await Service(db, world, new FakeProvider()).ConfirmWorkspaceInvoicesAsync(world.Tenant.Id,
                        new InvoiceWorkspacePreviewConfirmRequest(confirmations, true), $"golden-confirm-{s}", $"corr-golden-{s}", CancellationToken.None);
                    transactionLeftOpen = db.Database.CurrentTransaction is not null;
                    tracked = db.ChangeTracker.Entries().Count(entry => entry.State != EntityState.Unchanged);
                }

                // The invoices by age: those that stood before the confirmation are "earlier-n", those it drafted "drafted-n".
                var invoices = await ReadAsync(read => read.Invoices.AsNoTracking().Where(x => x.TenantId == world.Tenant.Id).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync());
                var names = new Dictionary<Guid, string>();
                foreach (var invoice in invoices)
                    names[invoice.Id] = before.Contains(invoice.Id) ? $"earlier-{before.IndexOf(invoice.Id) + 1}" : $"drafted-{names.Count(pair => pair.Value.StartsWith("drafted-", StringComparison.Ordinal)) + 1}";
                string? Named(string? text)
                {
                    if (text is null) return null;
                    foreach (var (id, label) in names) text = text.Replace(id.ToString("D"), label, StringComparison.Ordinal).Replace(id.ToString("N"), label, StringComparison.Ordinal);
                    return text;
                }
                var lineCounts = await ReadAsync(read => read.InvoiceLines.AsNoTracking().Where(x => x.TenantId == world.Tenant.Id).GroupBy(x => x.InvoiceId).Select(group => new { group.Key, Count = group.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count));
                // Ordered here by code point, the jobs by their key with the invoice named (a drafted invoice's id is new on every run):
                // the database would order text by its collation, which differs between a local cluster and CI.
                var jobs = (await ReadAsync(read => read.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == world.Tenant.Id).ToListAsync()))
                    .OrderBy(job => Named(job.JobDedupKey), StringComparer.Ordinal).ToList();
                var audits = (await ReadAsync(read => read.AuditLogs.AsNoTracking().Where(x => x.TenantId == world.Tenant.Id).ToListAsync()))
                    .OrderBy(audit => audit.Action, StringComparer.Ordinal).ThenBy(audit => audit.Reason, StringComparer.Ordinal).ToList();
                rows.Add(new
                {
                    Scenario = name,
                    Preview = preview.Succeeded
                        ? preview.Value!.Select(row => (object)new { row.NextAction, row.CanConfirm, row.BlockedReason, Existing = row.ExistingInvoiceId is { } existing ? names.GetValueOrDefault(existing) : null }).ToList()
                        : [new { Refused = preview.Error!.Code, Text = preview.Error.Message }],
                    Succeeded = confirmed.Succeeded,
                    Refused = confirmed.Error is null ? null : new { Refused = confirmed.Error.Code, Http = confirmed.Error.Status, Text = confirmed.Error.Message },
                    Items = confirmed.Value?.Items.Select(item => new
                    {
                        item.PackageId,
                        Invoice = item.InvoiceId is { } invoiceId ? names.GetValueOrDefault(invoiceId, "unknown") : null,
                        Queued = item.JobId is { } jobId ? jobs.Where(job => job.Id == jobId).Select(job => Named(job.JobDedupKey)).SingleOrDefault() ?? "unknown" : null,
                        item.Status,
                        item.Action,
                        Text = item.Message,
                        Error = item.ErrorCode
                    }),
                    TransactionLeftOpen = transactionLeftOpen,
                    TrackedChangesLeft = tracked,
                    Invoices = invoices.Select(invoice => new
                    {
                        Name = names[invoice.Id],
                        Status = invoice.Status.ToString(),
                        invoice.SequencePurpose,
                        invoice.LastErrorCode,
                        IdempotencyKey = Named(invoice.IdempotencyKey),
                        invoice.OrderId,
                        invoice.OrderFiscalGuarded,
                        invoice.IncludeInternetSalesInfo,
                        Acknowledged = invoice.NoInvoiceDueAcknowledgedAt is not null,
                        invoice.Version,
                        invoice.TaxExclusiveTotal,
                        invoice.DiscountTotal,
                        invoice.TaxTotal,
                        invoice.PayableTotal,
                        Lines = lineCounts.GetValueOrDefault(invoice.Id)
                    }),
                    Jobs = jobs.Select(job => new { job.JobType, job.ConnectionId, job.Priority, Status = job.Status.ToString(), DedupKey = Named(job.JobDedupKey), job.CorrelationId }),
                    Audit = audits.Select(audit => new { audit.Action, Target = Named(audit.TargetId), audit.Reason }),
                    Statements = trace.Lines()
                });
            }
            finally { await GoldenCleanAsync(world.Tenant.Id); }
        }

        // A second and third order of the world's tenant, each with its delivered package and one line.
        Action<AppDbContext> MoreOrders(World world, int s, int count) => db =>
        {
            for (var index = 0; index < count; index++)
            {
                var order = NewOrder(world.Tenant.Id, world.Marketplace.Id, $"wf-confirm-{s}-order-{index + 2}", 120m);
                order.Id = GoldenId(s, 110 + index * 10);
                order.OrderedAt = order.LastRemoteModifiedAt = GoldenNow.AddDays(-3);
                order.CreatedAt = order.UpdatedAt = GoldenNow;
                order.Derived();
                var package = NewPackage(world.Tenant.Id, world.Marketplace.Id, order.Id, $"wf-confirm-{s}-package-{index + 2}", 120m);
                package.Id = GoldenId(s, 111 + index * 10);
                package.StatusOccurredAt = GoldenNow.AddDays(-1);
                package.CreatedAt = package.UpdatedAt = GoldenNow;
                var line = NewLine(world, $"Karakterizasyon ürünü {index + 2}", 1m, 120m, order.Id);
                line.Id = GoldenId(s, 112 + index * 10);
                line.ExternalLineId = $"golden-line-{s}-order-{index + 2}";
                line.Sku = $"GOLD-{s}-O{index + 2}";
                db.Orders.Add(order);
                db.ShipmentPackages.Add(package);
                db.OrderLines.Add(line);
            }
        };
        IReadOnlyList<InvoiceWorkspacePreviewTarget> AllOrders(World world, int s, int more) =>
            [new(world.Order.Id, world.Package.Id, world.Provider.Id), .. Enumerable.Range(0, more).Select(index => new InvoiceWorkspacePreviewTarget(GoldenId(s, 110 + index * 10), GoldenId(s, 111 + index * 10), world.Provider.Id))];
        async Task Refused(World world, Func<AppDbContext, Guid, Task>? change = null)
        {
            var invoiceId = await RefusedDraftAsync(world);
            if (change is null) return;
            await using var db = fixture.CreateContext();
            await change(db, invoiceId);
            await db.SaveChangesAsync();
        }

        // Refused before any package is looked at.
        await Story("no-items", items: (_, _, _) => []);
        await Story("one-order-twice", items: (_, _, items) => [items[0], items[0]]);
        // One package: drafted, validated, one submission queued.
        await Story("new-draft");
        // Four items in one request (bulk): a stale digest, an order that does not exist, then two orders drafted and queued.
        await Story("bulk-stale-missing-and-two-drafts", extra: (world, s) => MoreOrders(world, s, 2), targets: (world, s) => AllOrders(world, s, 2),
            items: (world, s, items) => [items[0] with { PreviewDigest = "not-a-digest" }, new(GoldenId(s, 190), GoldenId(s, 191), world.Provider.Id, items[0].PreviewDigest), items[1], items[2]]);
        // The first item's save meets a concurrent write; the second item of the same request is drafted and queued.
        await Story("conflict-then-a-draft", extra: (world, s) => MoreOrders(world, s, 1), targets: (world, s) => AllOrders(world, s, 1),
            fault: () => new InvalidOperationException("golden: concurrent write"));
        // A row that cannot be confirmed (a carrier E-Faturam does not know), and a preview that refuses (another order's package).
        await Story("blocked-row", shape: world => world.Package.CargoProviderExternalId = "NO-SUCH-CARRIER");
        await Story("preview-refuses", targets: (world, s) => [new(world.Order.Id, GoldenId(s, 195), world.Provider.Id)]);
        // The owner's "Yine de Kes" of a cancelled order, and the same row confirmed without it.
        await Story("cancelled-acknowledged", shape: EveryLineCancelled, acknowledge: true);
        await Story("cancelled-previewed-with-confirmed-without-acknowledgement", shape: EveryLineCancelled, acknowledge: true,
            items: (_, _, items) => [items[0] with { AcknowledgeNoInvoiceDue = false }]);
        // A draft that fails validation stays for review.
        await Story("draft-fails-validation", shape: world => world.Policy.DueRule = "UNKNOWN");
        // An issued invoice: delivery only, with and without the provider's permanent link.
        await Story("accepted-delivery-queued", extra: (world, s) => db =>
        {
            var invoice = GoldenInvoice(world, s, 60, InvoiceStatus.Accepted);
            var asset = new FileAsset { Id = GoldenId(s, 61), TenantId = world.Tenant.Id, Classification = "INVOICE_DOCUMENT", RelativePath = $"golden/confirm-{s}.pdf", MimeType = "application/pdf", SizeBytes = 10, Sha256 = new string('A', 64), Status = "ACTIVE", CreatedAt = GoldenNow };
            db.Invoices.Add(invoice);
            db.FileAssets.Add(asset);
            db.InvoiceDocuments.Add(new InvoiceDocument { Id = GoldenId(s, 62), TenantId = world.Tenant.Id, InvoiceId = invoice.Id, DocumentType = "PDF", FileAssetId = asset.Id, Sha256 = asset.Sha256, PermanentUrl = "https://efaturam.example.test/doc/golden", CreatedAt = GoldenNow });
        });
        await Story("accepted-without-a-link", extra: (world, s) => db => db.Invoices.Add(GoldenInvoice(world, s, 60, InvoiceStatus.Accepted)));
        // Invoices the confirmation leaves alone.
        await Story("completed", extra: (world, s) => db => db.Invoices.Add(GoldenInvoice(world, s, 60, InvoiceStatus.Completed)));
        await Story("submitted", extra: (world, s) => db => db.Invoices.Add(GoldenInvoice(world, s, 60, InvoiceStatus.Submitted)));
        await Story("unknown-result", extra: (world, s) => db => db.Invoices.Add(GoldenInvoice(world, s, 60, InvoiceStatus.UnknownResult, issued: false)));
        await Story("marketplace-pending", extra: (world, s) => db => db.Invoices.Add(GoldenInvoice(world, s, 60, InvoiceStatus.MarketplacePending)));
        // A draft E-Faturam refused before creating anything: resent as it is; held when it carries a provider number.
        await Story("refused-draft-resent", arrange: (world, _) => Refused(world));
        await Story("refused-draft-with-a-number", arrange: (world, s) => Refused(world, (db, id) => db.Invoices.Where(x => x.Id == id).ExecuteUpdateAsync(x => x.SetProperty(i => i.InvoiceNumber, $"GIB2026{s:D5}0001"))));
        // The order outgrew the refused draft: set aside and drafted again when no attempt may have issued it, held otherwise.
        await Story("refused-draft-redrafted", arrange: (world, _) => Refused(world, (db, id) => db.InvoiceLines.Where(x => x.InvoiceId == id).ExecuteUpdateAsync(x => x.SetProperty(l => l.DescriptionSnapshot, "Eski açıklama"))));
        await Story("refused-draft-with-an-open-attempt-held", arrange: (world, s) => Refused(world, async (db, id) =>
        {
            await db.InvoiceLines.Where(x => x.InvoiceId == id).ExecuteUpdateAsync(x => x.SetProperty(l => l.LineTotal, 119m));
            db.InvoiceSubmissionAttempts.Add(new InvoiceSubmissionAttempt { Id = GoldenId(s, 70), TenantId = world.Tenant.Id, InvoiceId = id, AttemptNumber = 1, RequestHash = "h", Outcome = "STARTED", StartedAt = GoldenNow.AddDays(-1) });
        }));
        await Story("refused-draft-redraft-fails-validation", arrange: (world, _) => Refused(world, async (db, id) =>
        {
            await db.InvoiceLines.Where(x => x.InvoiceId == id).ExecuteUpdateAsync(x => x.SetProperty(l => l.DescriptionSnapshot, "Eski açıklama"));
            await db.InvoicePolicies.Where(x => x.TenantId == world.Tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.DueRule, "UNKNOWN"));
        }));

        ContractFixture.MatchesGolden("InvoiceWorkspaceConfirm/confirm-stories.golden.json", rows, GoldenCaller());
    }
}
