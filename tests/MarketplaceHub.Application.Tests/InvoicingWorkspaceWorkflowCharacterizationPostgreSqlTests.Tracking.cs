using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Fatura Takibi" of a store (MarketplaceInvoiceTrackingPolicy): off, its orders without an invoice are in no waiting count or list on
// any screen and read "Fatura Panel Dışında"; on, not chosen, or with Faturalama on, everything is as without the switch.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    private const string TrackingOff = """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":false,"InvoiceTrackingEnabled":false}""";
    private const string TrackingOffButCreating = """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":true,"InvoiceTrackingEnabled":false}""";
    private const string CreationOff = """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":false}""";

    private sealed record Seen(InvoiceWorkspaceSummaryView Summary, int Waiting, int DueSoon, int Invoiced, int Review, int All, string PageLabel, string ListLabel,
        string OrderLabel, string DetailLabel, int OrdersWaiting, string ReturnLabel, int ReturnsWaiting, int ReportNotInvoiced, int ReportOutside);

    // Every screen that shows or counts the world's one order.
    private async Task<Seen> SeenAsync(World world)
    {
        await using var db = fixture.CreateContext();
        var invoicing = Service(db, world);
        Task<InvoiceWorkspacePageView> TabAsync(string tab) => invoicing.WorkspacePageAsync(world.Tenant.Id, new InvoiceWorkspacePageQuery(Tab: tab), CancellationToken.None);
        var all = await TabAsync("ALL");
        async Task<int> ListedAsync(string tab, int badge)
        {
            var page = await TabAsync(tab);
            Assert.Equal(badge, page.Items.Count);
            return badge;
        }
        var sales = new MarketplaceSalesService(db, new CursorCodec(world.Protection, fixture.TimeProvider), new ConfigurationBuilder().AddInMemoryCollection(OpenWrites).Build(), null!, null!, null!, null!, fixture.TimeProvider);
        var orders = await sales.OrdersAsync(world.Tenant.Id, 50, 1, null, new OrderListQuery(), CancellationToken.None);
        var waiting = await sales.OrdersAsync(world.Tenant.Id, 50, 1, null, new OrderListQuery(Invoice: "FATURA_BEKLIYOR"), CancellationToken.None);
        var returns = Assert.Single((await sales.ReturnsAsync(world.Tenant.Id, 50, null, new ReturnListQuery(), false, CancellationToken.None)).Items);
        // The return filter finds the row under the label it shows.
        Assert.Single((await sales.ReturnsAsync(world.Tenant.Id, 50, null, new ReturnListQuery(InvoiceStatus: returns.InvoiceStatus), false, CancellationToken.None)).Items);
        var returnsWaiting = (await sales.ReturnsAsync(world.Tenant.Id, 50, null, new ReturnListQuery(InvoiceStatus: "FATURA_BEKLIYOR"), false, CancellationToken.None)).Items.Count;
        await sales.ReturnSummaryAsync(world.Tenant.Id, new ReturnListQuery(), CancellationToken.None);
        var day = DateOnly.FromDateTime(world.Order.OrderedAt.UtcDateTime);
        var report = await new ReportsService(db, fixture.TimeProvider).SalesAsync(world.Tenant.Id, new ReportSalesQuery(day.AddDays(-1), day.AddDays(1), null, null, null, false), CancellationToken.None);
        Assert.True(report.Succeeded, report.Error?.Message);
        int Bucket(string key) => report.Value!.Invoices.Buckets.SingleOrDefault(bucket => bucket.Key == key)?.Packages ?? 0;
        Assert.Equal((Bucket("NOT_INVOICED"), Bucket("OUTSIDE_PANEL")), (report.Value!.Invoices.Platforms.Sum(row => row.NotInvoiced), report.Value.Invoices.Platforms.Sum(row => row.OutsidePanel)));
        return new(await invoicing.WorkspaceSummaryAsync(world.Tenant.Id, CancellationToken.None),
            await ListedAsync("UNINVOICED", all.UninvoicedCount), await ListedAsync("DUE_SOON", all.DueSoonCount), await ListedAsync("INVOICED", all.InvoicedCount), await ListedAsync("REVIEW", all.ReviewCount),
            all.Items.Count, Assert.Single(all.Items).InvoiceStatus, Assert.Single(await ListAsync(world)).InvoiceStatus,
            Assert.Single(orders.Items).InvoiceStatus, (await sales.OrderAsync(world.Tenant.Id, world.Order.Id, CancellationToken.None)).Value!.InvoiceStatus, waiting.Items.Count,
            returns.InvoiceStatus, returnsWaiting, Bucket("NOT_INVOICED"), Bucket("OUTSIDE_PANEL"));
    }

    private World TrackingWorld(string platform, string settings)
    {
        var world = NewWorld($"track-{platform.ToLowerInvariant()}", platform);
        world.Marketplace.SettingsJson = settings;
        world.Package.StatusOccurredAt = fixture.Now.AddDays(-5);
        return world;
    }

    private void AddClaim(AppDbContext db, World world)
    {
        // Two units, one asked back: the order still needs its invoice.
        world.Lines[0].OrderedQuantity = 2m;
        var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, ConnectionId = world.Marketplace.Id, OrderId = world.Order.Id, ExternalClaimId = "track-claim", Status = ReturnClaimStatus.Requested, RawStatus = "Created", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        db.ReturnClaims.Add(claim);
        db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, ClaimId = claim.Id, OrderLineId = world.Lines[0].Id, ExternalLineId = "track-line", Quantity = 1m, RawStatus = "Created" });
    }

    private async Task<Seen> SeenWithAsync(string platform, string settings, Action<World>? change = null, Action<World, AppDbContext>? extra = null)
    {
        var world = TrackingWorld(platform, settings);
        change?.Invoke(world);
        Seen? seen = null;
        await WithWorldAsync(world, async () => seen = await SeenAsync(world), db =>
        {
            AddClaim(db, world);
            extra?.Invoke(world, db);
        });
        return seen!;
    }

    [PostgreSqlTheory]
    [InlineData("TRENDYOL", "FATURA_BEKLIYOR", 1, 0)]
    [InlineData("HEPSIBURADA", "FATURA_BEKLIYOR", 1, 0)]
    [InlineData("N11", "FATURA_BEKLIYOR", 1, 0)]
    [InlineData("PAZARAMA", "FATURA_BEKLIYOR", 1, 0)]
    [InlineData("PTTAVM", "FATURA_BEKLIYOR", 1, 0)]
    // Shopify's waiting order also stands in İncelenecekler; its return label is not under "Fatura Bekliyor".
    [InlineData("SHOPIFY", "FATURA_INCELENECEK", 0, 1)]
    public async Task Tracking_off_takes_an_uninvoiced_order_out_of_every_waiting_count(string platform, string waitingLabel, int returnsWaiting, int review)
    {
        // Not chosen, and off while Faturalama is on: as without the switch.
        var today = new Seen(new(1, 1), 1, 1, 0, review, 1, waitingLabel, waitingLabel, waitingLabel, waitingLabel, 1, waitingLabel, returnsWaiting, 1, 0);
        Assert.Equal(today, await SeenWithAsync(platform, CreationOff));
        Assert.Equal(today, await SeenWithAsync(platform, TrackingOffButCreating));

        const string outside = InvoiceLabelPolicy.OutsidePanelLabel;
        Assert.Equal(new Seen(new(0, 0), 0, 0, 0, 0, 1, outside, outside, outside, outside, 0, outside, 0, 0, 1), await SeenWithAsync(platform, TrackingOff));
        // A "Fatura Bekliyor" set by hand waits no more either.
        Assert.Equal(outside, (await SeenWithAsync(platform, TrackingOff, world => world.Package.ManualInvoiceStatus = "PENDING")).OrderLabel);
    }

    // An invoice that exists, and what is wrong with it, read the same with tracking on and off.
    [PostgreSqlTheory]
    [InlineData(InvoiceStatus.Completed)]
    [InlineData(InvoiceStatus.MarketplaceFailed)]
    [InlineData(InvoiceStatus.Rejected)]
    [InlineData(InvoiceStatus.UnknownResult)]
    [InlineData(InvoiceStatus.CancelledLocal)]
    public async Task Tracking_off_changes_nothing_about_an_invoice_the_panel_holds(InvoiceStatus status)
    {
        void Invoice(World world, AppDbContext db) => db.Invoices.Add(NewInvoice(world, status, issued: status != InvoiceStatus.CancelledLocal));
        var tracked = await SeenWithAsync("TRENDYOL", CreationOff, extra: Invoice);
        Assert.Equal(tracked, await SeenWithAsync("TRENDYOL", TrackingOff, extra: Invoice));
        Assert.NotEqual(InvoiceLabelPolicy.OutsidePanelLabel, tracked.OrderLabel);
    }

    // Set by hand to "Fatura Bekliyor", an order with an issued invoice reads as waiting: the one label the switch would take from it if
    // it did not see the invoice. On every screen it keeps it.
    [PostgreSqlFact]
    public async Task Tracking_off_keeps_the_label_of_an_order_with_an_issued_invoice_on_every_screen()
    {
        static void SetByHand(World world) => world.Package.ManualInvoiceStatus = "PENDING";
        void Invoice(World world, AppDbContext db) => db.Invoices.Add(NewInvoice(world, InvoiceStatus.Completed));
        var tracked = await SeenWithAsync("TRENDYOL", CreationOff, SetByHand, Invoice);
        Assert.All(new[] { tracked.PageLabel, tracked.ListLabel, tracked.OrderLabel, tracked.DetailLabel, tracked.ReturnLabel }, label => Assert.Equal("FATURA_BEKLIYOR", label));
        Assert.Equal(tracked, await SeenWithAsync("TRENDYOL", TrackingOff, SetByHand, Invoice));
    }

    // "Fatura Yükle": the shop handles that order's invoice in the panel, so it reads exactly as with tracking on, whatever became of
    // the delivery (null: uploaded, not sent).
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", null)]
    [InlineData("TRENDYOL", "FAILED")]
    [InlineData("TRENDYOL", "UNKNOWN")]
    [InlineData("TRENDYOL", "CONFIRMED")]
    [InlineData("SHOPIFY", "FAILED")]
    [InlineData("N11", "FAILED")]
    public async Task Tracking_off_changes_nothing_about_an_uploaded_invoice(string platform, string? delivery)
    {
        // A confirmed delivery marks the package invoiced (RecordConfirmedDelivery).
        void Confirmed(World world) { if (delivery == "CONFIRMED") world.Package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Invoiced; }
        void Upload(World world, AppDbContext db) => AddUploadedInvoice(db, world, delivery);
        var tracked = await SeenWithAsync(platform, CreationOff, Confirmed, Upload);
        Assert.Equal(tracked, await SeenWithAsync(platform, TrackingOff, Confirmed, Upload));
        Assert.Equal(delivery == "CONFIRMED" ? (0, 1) : (1, 0), (tracked.Waiting, tracked.Invoiced));
        Assert.Equal(delivery == "CONFIRMED" ? 0 : 1, tracked.Summary.UninvoicedCount);
        // A document that is no longer the order's (replaced, or removed) holds nothing.
        if (delivery == "FAILED")
            Assert.Equal(InvoiceLabelPolicy.OutsidePanelLabel, (await SeenWithAsync(platform, TrackingOff, extra: (world, db) => AddUploadedInvoice(db, world, delivery, "REPLACED"))).OrderLabel);
    }

    private void AddUploadedInvoice(AppDbContext db, World world, string? delivery, string status = "ACTIVE")
    {
        var document = new ManualOrderInvoiceDocument { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, OrderId = world.Order.Id, ConnectionId = world.Marketplace.Id, InvoiceNumber = "TRK2026000000001", IssuedAt = fixture.Now.AddDays(-1), IdempotencyKey = $"track-upload:{Guid.NewGuid():N}", DocumentType = "URL", DocumentUrl = "https://example.test/fatura.pdf", Status = status, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        db.ManualOrderInvoiceDocuments.Add(document);
        if (delivery is null) return;
        db.ManualOrderInvoiceDeliveryStates.Add(new ManualOrderInvoiceDeliveryState { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, DocumentId = document.Id, ConnectionId = world.Marketplace.Id, PackageId = world.Package.Id, IdempotencyKey = $"track-delivery:{document.Id:N}", RequestHash = "track", Status = delivery, AttemptCount = 1, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
    }

    // The marketplace's own word stays: invoiced there is Faturalandırılmışlar, refused there still wants the owner.
    [PostgreSqlFact]
    public async Task Tracking_off_keeps_what_the_marketplace_says()
    {
        foreach (var status in new[] { MarketplaceInvoiceStatus.Invoiced, MarketplaceInvoiceStatus.Rejected })
            Assert.Equal(await SeenWithAsync("TRENDYOL", CreationOff, world => world.Package.MarketplaceInvoiceStatus = status),
                await SeenWithAsync("TRENDYOL", TrackingOff, world => world.Package.MarketplaceInvoiceStatus = status));

        // n11 shows only the link of an invoice attached outside the panel: with tracking on it waits for a check, off it is invoiced.
        void Linked(World world)
        {
            world.Package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown;
            world.Order.CustomerSnapshotJson = """{"customerFirstName":"Test","customerLastName":"Müşteri","invoiceLink":"https://example.test/fatura.pdf"}""";
            OrderCustomerSearchNames.Apply(world.Order);
        }
        var tracked = await SeenWithAsync("N11", CreationOff, Linked);
        var untracked = await SeenWithAsync("N11", TrackingOff, Linked);
        Assert.Equal(("FATURA_KONTROLDE", 1, 0, 1), (tracked.PageLabel, tracked.Waiting, tracked.Invoiced, tracked.Summary.UninvoicedCount));
        Assert.Equal(("FATURA_KONTROLDE", 0, 1, 0), (untracked.PageLabel, untracked.Waiting, untracked.Invoiced, untracked.Summary.UninvoicedCount));
    }

    // The cargo label of an export order still waits for its invoice, and creating one is neither opened nor closed by the switch.
    [PostgreSqlFact]
    public async Task Tracking_off_leaves_the_export_label_rule_as_it_is()
    {
        var world = TrackingWorld("TRENDYOL", TrackingOff);
        world.Order.CustomerSnapshotJson = IndividualCustomer.Replace("\"micro\":false", "\"micro\":true", StringComparison.Ordinal);
        OrderCustomerSearchNames.Apply(world.Order);
        await WithWorldAsync(world, async () =>
        {
            await using var db = fixture.CreateContext();
            Assert.Equal(LabelInvoiceGatePolicy.MicroExportText, await LabelInvoiceGate.BlockReasonAsync(db, db.ShipmentPackages.AsNoTracking(), world.Tenant.Id, world.Order.Id, world.Package.Id, CancellationToken.None));
        });
    }

    // The counters follow the switch at once (their stamp holds the connection's version).
    [PostgreSqlFact]
    public async Task The_counters_follow_the_switch()
    {
        var world = TrackingWorld("TRENDYOL", CreationOff);
        await WithWorldAsync(world, async () =>
        {
            Assert.Equal(new InvoiceWorkspaceSummaryView(1, 1), await CountersAsync(world));
            foreach (var (settings, expected) in new[] { (TrackingOff, 0), (CreationOff, 1) })
            {
                await using (var db = fixture.CreateContext())
                {
                    var stored = await db.PlatformConnections.SingleAsync(x => x.Id == world.Marketplace.Id);
                    stored.SettingsJson = settings;
                    stored.BumpVersion();
                    await db.SaveChangesAsync();
                }
                Assert.Equal(new InvoiceWorkspaceSummaryView(expected, expected), await CountersAsync(world));
            }
        });
    }

    // And an upload, which with tracking off brings the order back into them.
    [PostgreSqlFact]
    public async Task The_counters_follow_an_uploaded_invoice_while_tracking_is_off()
    {
        var world = TrackingWorld("TRENDYOL", TrackingOff);
        await WithWorldAsync(world, async () =>
        {
            Assert.Equal(new InvoiceWorkspaceSummaryView(0, 0), await CountersAsync(world));
            await using (var db = fixture.CreateContext())
            {
                AddUploadedInvoice(db, world, "FAILED");
                await db.SaveChangesAsync();
            }
            Assert.Equal(new InvoiceWorkspaceSummaryView(1, 1), await CountersAsync(world));
        });
    }
}
