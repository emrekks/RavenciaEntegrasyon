using System.Runtime.CompilerServices;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The whole preview row, PreviewDigest included, of nine worlds with fixed ids and times, kept as a golden before
// BuildWorkspacePreviewAsync was split into its stages (method split M1, 13 Dec 2026): a split that changes a query, a
// rounding, an order or one input of the digest changes this file. Rewrite it only on purpose:
//   MARKETPLACEHUB_UPDATE_GOLDENS=InvoiceWorkspacePreview/preview-rows.golden.json (GoldenUpdatePolicy), then read the diff.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    private static readonly DateTimeOffset GoldenNow = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);
    // The preview dates the draft on the day it would be sent (IssueDate, the clock's Istanbul day): the golden reads it on a
    // clock that stands still at the moment the draft fields were recorded, so the golden does not change with the calendar.
    private static readonly DateTimeOffset PreviewGoldenClockNow = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    [PostgreSqlFact]
    public async Task Preview_RowsOfFixedWorldsMatchTheirGolden()
    {
        var rows = new List<object>();
        async Task Add(string scenario, World world, Action<AppDbContext>? extra = null, bool acknowledge = false, IInvoiceProviderPort? provider = null)
        {
            await DeleteTenantAsync(world.Tenant.Id);
            await WithWorldAsync(world, async () =>
            {
                var preview = await PreviewAsync(world, [new(world.Order.Id, world.Package.Id, world.Provider.Id, acknowledge)], provider ?? new FakeProvider(), clock: new GoldenClock(PreviewGoldenClockNow));
                rows.Add(preview.Succeeded
                    ? new { Scenario = scenario, Row = (object)Assert.Single(preview.Value!) }
                    : new { Scenario = scenario, Row = (object)new { preview.Error!.Code, preview.Error.Status, preview.Error.Message } });
            }, extra);
        }

        // 1. The case every rule lets through: an individual buyer's e-Archive with carrier, sent date and internet sale info.
        await Add("individual-earchive", Pinned(NewWorld("wf-golden-1"), 1));

        // 2. A corporate buyer the taxpayer lookup finds registered: an e-Invoice to its alias.
        var corporate = NewWorld("wf-golden-2", platformCode: "HEPSIBURADA");
        corporate.Order.CustomerSnapshotJson = HepsiburadaCorporateBuyerTests.CorporateCustomer;
        corporate.Order.InvoiceAddressSnapshotJson = HepsiburadaCorporateBuyerTests.CorporateInvoiceAddress;
        corporate.Order.Derived();
        await Add("corporate-einvoice", Pinned(corporate, 2),
            provider: new FakeProvider(new EInvoiceTaxpayerLookup(EInvoiceTaxpayerState.Registered, "ÖRNEK TİCARET", [new("urn:mail:defaultpk@example.test", "PK")])));

        // 3. One line returned, the other kept: the kept units at their share, the returned line listed.
        var partial = NewWorld("wf-golden-3");
        partial.Lines.Clear();
        partial.Lines.AddRange([NewLine(partial, "İade edilen ürün", 1m, 60m), NewLine(partial, "Kalan ürün", 1m, 60m)]);
        Pinned(partial, 3);
        var claim = GoldenClaim(partial, 3);
        await Add("partial-return", partial, db =>
        {
            db.ReturnClaims.Add(claim);
            db.ReturnLines.Add(GoldenReturnLine(partial, claim, partial.Lines[0], 3, 40));
        });

        // 4. Every line cancelled, the package an unread split ("UnPacked"), the owner's "Yine de Kes": the whole sale.
        var cancelled = NewWorld("wf-golden-4");
        cancelled.Lines[0].CancelledQuantity = 1m;
        cancelled.Package.Status = ShipmentPackageStatus.Cancelled;
        cancelled.Package.RawStatus = "UnPacked";
        await Add("cancelled-acknowledged", Pinned(cancelled, 4), acknowledge: true);

        // 5. Two packages, each with its allocated line: one invoice for the whole order.
        var multi = NewWorld("wf-golden-5");
        multi.Lines.Clear();
        multi.Lines.AddRange([NewLine(multi, "Birinci paket ürünü", 1m, 60m), NewLine(multi, "İkinci paket ürünü", 1m, 60m)]);
        multi.Package.GrossAmount = multi.Package.NetAmount = 60m;
        Pinned(multi, 5);
        var second = NewPackage(multi.Tenant.Id, multi.Marketplace.Id, multi.Order.Id, "wf-golden-5-second", 60m);
        second.Id = GoldenId(5, 50);
        second.StatusOccurredAt = GoldenNow.AddDays(-1);
        second.CreatedAt = second.UpdatedAt = GoldenNow;
        var firstAllocation = NewAllocation(multi, multi.Package, multi.Lines[0], 1m);
        var secondAllocation = NewAllocation(multi, second, multi.Lines[1], 1m);
        firstAllocation.Id = GoldenId(5, 51);
        secondAllocation.Id = GoldenId(5, 52);
        await Add("multi-package", multi, db => { db.ShipmentPackages.Add(second); db.PackageLineAllocations.AddRange(firstAllocation, secondAllocation); });

        // 6. An accepted invoice already on the order: shown as it is, delivery only.
        var existing = Pinned(NewWorld("wf-golden-6"), 6);
        var invoice = NewInvoice(existing, InvoiceStatus.Accepted);
        invoice.Id = GoldenId(6, 60);
        invoice.IdempotencyKey = "golden-invoice-6";
        invoice.ExternalReference = "remote-golden-6";
        invoice.InvoiceNumber = "GIB2026000000006";
        invoice.IssuedAt = invoice.CreatedAt = invoice.UpdatedAt = GoldenNow.AddDays(-1);
        await Add("existing-accepted", existing, db => db.Invoices.Add(invoice));

        // 7. A carrier E-Faturam's catalogue does not know: blocked, internet sale info off with its reason.
        var carrier = NewWorld("wf-golden-7");
        carrier.Package.CargoProviderExternalId = "NO-SUCH-CARRIER";
        await Add("unknown-carrier", Pinned(carrier, 7));

        // 8. A line without a reported VAT rate and no product card: shown, not confirmable.
        var vat = NewWorld("wf-golden-8");
        vat.Lines[0].SourceSnapshotJson = "{}";
        await Add("vat-unknown", Pinned(vat, 8));

        // 9. A manual invoice document on the order: no second fiscal invoice; the document is part of the digest.
        var manual = Pinned(NewWorld("wf-golden-9"), 9);
        var document = new ManualOrderInvoiceDocument
        {
            Id = GoldenId(9, 90),
            TenantId = manual.Tenant.Id,
            OrderId = manual.Order.Id,
            ConnectionId = manual.Marketplace.Id,
            IdempotencyKey = "golden-manual-9",
            DocumentType = "LINK",
            DocumentUrl = "https://example.test/golden-invoice.pdf",
            InvoiceNumber = "MAN2026000000009",
            IssuedAt = GoldenNow.AddDays(-2),
            Status = "ACTIVE",
            CreatedAt = GoldenNow,
            UpdatedAt = GoldenNow
        };
        await Add("manual-document", manual, db => db.ManualOrderInvoiceDocuments.Add(document));

        ContractFixture.MatchesGolden("InvoiceWorkspacePreview/preview-rows.golden.json", rows, GoldenCaller());
    }

    // ContractFixture finds Fixtures/ beside its caller's folder (Contracts/../Fixtures); this file sits at the project root.
    private static string GoldenCaller([CallerFilePath] string file = "") =>
        Path.Combine(Path.GetDirectoryName(file)!, "Contracts", Path.GetFileName(file));

    private static Guid GoldenId(int scenario, int number) => Guid.Parse($"6f1e0000-0000-7000-8000-{scenario:D4}{number:D8}");

    // The world with fixed ids, codes and times in place of the random ones, so its preview (and digest) is the same on
    // every run. Call it after the world's lines are final.
    private static World Pinned(World world, int scenario)
    {
        var tenantId = GoldenId(scenario, 1);
        world.Tenant.Id = tenantId;
        world.Tenant.Code = $"wf-golden-{scenario}";
        world.Marketplace.Id = GoldenId(scenario, 2);
        world.Marketplace.PublicId = GoldenId(scenario, 3);
        world.Provider.Id = GoldenId(scenario, 4);
        world.Provider.PublicId = GoldenId(scenario, 5);
        foreach (var connection in new[] { world.Marketplace, world.Provider })
            connection.TenantId = tenantId;
        world.Order.Id = GoldenId(scenario, 6);
        world.Order.TenantId = tenantId;
        world.Order.ConnectionId = world.Marketplace.Id;
        world.Order.OrderedAt = world.Order.LastRemoteModifiedAt = GoldenNow.AddDays(-3);
        world.Order.CreatedAt = world.Order.UpdatedAt = GoldenNow;
        world.Package.Id = GoldenId(scenario, 7);
        world.Package.TenantId = tenantId;
        world.Package.ConnectionId = world.Marketplace.Id;
        world.Package.OrderId = world.Order.Id;
        world.Package.StatusOccurredAt = GoldenNow.AddDays(-1);
        world.Package.CreatedAt = world.Package.UpdatedAt = GoldenNow;
        world.Profile.Id = GoldenId(scenario, 8);
        world.Profile.TenantId = tenantId;
        world.Profile.Title = $"EFATURAM_PROVIDER:{world.Provider.Id:N}";
        world.Policy.Id = GoldenId(scenario, 9);
        world.Policy.TenantId = tenantId;
        world.Policy.ProviderConnectionId = world.Provider.Id;
        if (world.Credential is { } credential)
        {
            credential.Id = GoldenId(scenario, 10);
            credential.TenantId = tenantId;
            credential.ConnectionId = world.Provider.Id;
        }
        for (var index = 0; index < world.Lines.Count; index++)
        {
            var line = world.Lines[index];
            line.Id = GoldenId(scenario, 20 + index);
            line.TenantId = tenantId;
            line.OrderId = world.Order.Id;
            line.ExternalLineId = $"golden-line-{scenario}-{index}";
            line.Sku = $"GOLD-{scenario}-{index}";
        }
        return world;
    }

    private static ReturnClaim GoldenClaim(World world, int scenario) => new()
    {
        Id = GoldenId(scenario, 30),
        TenantId = world.Tenant.Id,
        ConnectionId = world.Marketplace.Id,
        OrderId = world.Order.Id,
        ExternalClaimId = $"golden-claim-{scenario}",
        Status = ReturnClaimStatus.Approved,
        RawStatus = "Accepted",
        LastRemoteModifiedAt = GoldenNow.AddDays(-1),
        CreatedAt = GoldenNow,
        UpdatedAt = GoldenNow,
        Version = 1
    };

    private static ReturnLine GoldenReturnLine(World world, ReturnClaim claim, OrderLine line, int scenario, int number) => new()
    {
        Id = GoldenId(scenario, number),
        TenantId = world.Tenant.Id,
        ClaimId = claim.Id,
        OrderLineId = line.Id,
        ExternalLineId = $"golden-claim-line-{scenario}-{number}",
        Quantity = 1m,
        RawStatus = "Accepted"
    };
}
