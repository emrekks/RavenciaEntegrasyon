using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// PreviewWorkspaceInvoicesAsync and BuildWorkspacePreviewAsync: what the owner sees before "Onayla ve Faturayı Kes".
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task Preview_RefusesAnEmptyOrOversizedSelectionAndARepeatedOrder()
    {
        var world = NewWorld("wf-preview-input");
        await WithWorldAsync(world, async () =>
        {
            var empty = await PreviewAsync(world, []);
            Assert.Equal(("INVOICE_PREVIEW_ITEMS_INVALID", 422, "Önizleme için 1 ile 200 paket seçilmelidir."), (empty.Error!.Code, empty.Error.Status, empty.Error.Message));
            var tooMany = Enumerable.Range(0, 201).Select(_ => new InvoiceWorkspacePreviewTarget(Guid.CreateVersion7(), Guid.CreateVersion7(), world.Provider.Id)).ToArray();
            Assert.Equal("INVOICE_PREVIEW_ITEMS_INVALID", (await PreviewAsync(world, tooMany)).Error!.Code);
            var repeated = await PreviewAsync(world, [new(world.Order.Id, world.Package.Id, world.Provider.Id), new(world.Order.Id, world.Package.Id, world.Provider.Id)]);
            Assert.Equal(("INVOICE_PREVIEW_DUPLICATE_ORDER", 422), (repeated.Error!.Code, repeated.Error.Status));
        });
    }

    // Owner, 2 Nov 2026 (§4.4): an individual buyer gets the consumer e-Archive without a lookup; the preview shows the
    // order's own totals and the carrier and sent date the e-Archive will carry, and lets the owner confirm.
    [PostgreSqlFact]
    public async Task Preview_OfOneDeliveredPackageForAnIndividualBuyerCanBeConfirmed()
    {
        var world = NewWorld("wf-preview-happy");
        var provider = new FakeProvider();
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world, provider: provider);
            Assert.True(row.CanConfirm, row.BlockedReason);
            Assert.Null(row.BlockedReason);
            Assert.Equal(("CREATE_AND_SUBMIT", "EARSIVFATURA", "Bireysel", "11111111111"), (row.NextAction, row.InvoiceType, row.CustomerType, row.TaxIdentityNumber));
            Assert.Equal((100m, 0m, 20m, 120m), (row.TaxExclusiveTotal, row.DiscountTotal, row.TaxTotal, row.PayableTotal));
            var line = Assert.Single(row.Lines);
            Assert.Equal((1m, 20m, 120m), (line.Quantity, line.VatRate, line.Total));
            Assert.Equal(0, provider.Lookups);
            Assert.Null(row.TaxpayerStatus);
            Assert.Equal([world.Package.ExternalPackageId], row.TargetPackageNumbers);
            Assert.Equal(world.Package.ExternalPackageId, row.DeliveryPackageNumber);
            Assert.NotNull(row.DeliveryCarrierName);
            // No recorded "shipped" status: the sent date is the package's last status time, and the preview says so (B14A-09).
            Assert.Equal(world.Package.StatusOccurredAt, row.DeliverySentAt!.Value, TimeSpan.FromMilliseconds(1));
            Assert.NotNull(row.DeliverySentAtNote);
            Assert.True(row.IncludeInternetSalesInfo);
            Assert.Null(row.ExistingInvoiceId);
            Assert.Matches("^[0-9A-F]{64}$", row.PreviewDigest);
            Assert.False(await ReadAsync(db => db.Invoices.AnyAsync(x => x.TenantId == world.Tenant.Id)));
        });
    }

    [PostgreSqlFact]
    public async Task Preview_OfOnePackageAnswersItsRefusalButSeveralShowItAsABlockedRow()
    {
        var world = NewWorld("wf-preview-missing");
        await WithWorldAsync(world, async () =>
        {
            var missingOrder = await PreviewAsync(world, [new(Guid.CreateVersion7(), world.Package.Id, world.Provider.Id)]);
            Assert.Equal(("ORDER_NOT_FOUND", 404, "Sipariş bulunamadı."), (missingOrder.Error!.Code, missingOrder.Error.Status, missingOrder.Error.Message));
            var foreignPackage = await PreviewAsync(world, [new(world.Order.Id, Guid.CreateVersion7(), world.Provider.Id)]);
            Assert.Equal(("PACKAGE_NOT_FOUND", 404, "Seçilen paket bu siparişe ait değil."), (foreignPackage.Error!.Code, foreignPackage.Error.Status, foreignPackage.Error.Message));

            var several = await PreviewAsync(world, [new(world.Order.Id, world.Package.Id, world.Provider.Id), new(Guid.CreateVersion7(), Guid.CreateVersion7(), world.Provider.Id)]);
            Assert.True(several.Succeeded, several.Error?.Message);
            Assert.True(several.Value![0].CanConfirm, several.Value[0].BlockedReason);
            var blocked = several.Value[1];
            Assert.Equal((false, "Sipariş bulunamadı.", "—", "", 0m), (blocked.CanConfirm, blocked.BlockedReason, blocked.OrderNumber, blocked.PreviewDigest, blocked.PayableTotal));
            Assert.Empty(blocked.Lines);
            Assert.Null(blocked.NoInvoiceDue);
        });
    }

    [PostgreSqlFact]
    public async Task Preview_RefusesANonEFaturamOrInactiveProvider()
    {
        var world = NewWorld("wf-preview-provider");
        await WithWorldAsync(world, async () =>
        {
            const string message = "Aktif E-Faturam sağlayıcısı ve pazaryeri sipariş bağlantısı gerekli.";
            var marketplaceAsProvider = await PreviewAsync(world, [new(world.Order.Id, world.Package.Id, world.Marketplace.Id)]);
            Assert.Equal(("INVOICE_CONNECTION_INVALID", 422, message), (marketplaceAsProvider.Error!.Code, marketplaceAsProvider.Error.Status, marketplaceAsProvider.Error.Message));
            await using (var db = fixture.CreateContext())
                await db.PlatformConnections.Where(x => x.Id == world.Provider.Id).ExecuteUpdateAsync(x => x.SetProperty(c => c.Status, "DISABLED"));
            Assert.Equal("INVOICE_CONNECTION_INVALID", (await PreviewAsync(world)).Error!.Code);
        });
    }

    [PostgreSqlFact]
    public async Task Preview_RefusesAnOrderWithoutLines()
    {
        var world = NewWorld("wf-preview-nolines");
        world.Lines.Clear();
        await WithWorldAsync(world, async () =>
        {
            var preview = await PreviewAsync(world);
            Assert.Equal(("INVOICE_LINES_MISSING", 422, "Fatura önizlemesi için sipariş ürün satırları bulunamadı."), (preview.Error!.Code, preview.Error.Status, preview.Error.Message));
        });
    }

    // D6: an undelivered or unpaid package is listed but gets no sale invoice.
    [PostgreSqlFact]
    public async Task Preview_RefusesAnUndeliveredPackageAndAnOrderWhoseOtherPackageIsUnpaid()
    {
        var world = NewWorld("wf-preview-undelivered");
        world.Package.Status = ShipmentPackageStatus.Undelivered;
        world.Package.RawStatus = "UnDelivered";
        await WithWorldAsync(world, async () =>
        {
            var preview = await PreviewAsync(world);
            Assert.Equal((DashboardMetricPolicy.SaleInvoiceStatusBlockedCode, 422, InvoiceWorkspaceLabels.SaleInvoiceStatusBlockedMessage), (preview.Error!.Code, preview.Error.Status, preview.Error.Message));
        });

        var other = NewWorld("wf-preview-unpaid-sibling", gross: 120m);
        var unpaid = NewPackage(other.Tenant.Id, other.Marketplace.Id, other.Order.Id, "wf-unpaid-sibling", 0m, ShipmentPackageStatus.PaymentPending);
        await WithWorldAsync(other, async () =>
        {
            var preview = await PreviewAsync(other);
            Assert.Equal(DashboardMetricPolicy.SaleInvoiceStatusBlockedCode, preview.Error!.Code);
        }, db => db.ShipmentPackages.Add(unpaid));
    }

    [PostgreSqlFact]
    public async Task Preview_RefusesACancelledPackageOfAnOrderThatStillHasAnother()
    {
        var world = NewWorld("wf-preview-cancelled-package");
        world.Package.Status = ShipmentPackageStatus.Cancelled;
        world.Package.RawStatus = "Cancelled";
        var live = NewPackage(world.Tenant.Id, world.Marketplace.Id, world.Order.Id, "wf-live-sibling", 120m);
        await WithWorldAsync(world, async () =>
        {
            var preview = await PreviewAsync(world);
            Assert.Equal(("INVOICE_PACKAGE_NOT_ELIGIBLE", 422, "İptal edilmiş sipariş veya paket için satış faturası oluşturulamaz."), (preview.Error!.Code, preview.Error.Status, preview.Error.Message));
        }, db => db.ShipmentPackages.Add(live));
    }

    [PostgreSqlFact]
    public async Task Preview_RefusesPackagesOnAnotherMarketplaceConnection()
    {
        var world = NewWorld("wf-preview-mixed-connection");
        var otherSeller = NewConnection(world.Tenant.Id, "TRENDYOL", "wf-other-seller");
        var foreign = NewPackage(world.Tenant.Id, otherSeller.Id, world.Order.Id, "wf-foreign-package", 0m);
        await WithWorldAsync(world, async () =>
        {
            var preview = await PreviewAsync(world);
            Assert.Equal(("INVOICE_PACKAGE_CONNECTION_MISMATCH", 422), (preview.Error!.Code, preview.Error.Status));
            Assert.StartsWith("Sipariş paketleri farklı pazaryeri bağlantılarına bağlı.", preview.Error.Message);
        }, db => { db.PlatformConnections.Add(otherSeller); db.ShipmentPackages.Add(foreign); });
    }

    // A multi-package order is invoiced once, for the whole order; each package's lines must be known.
    [PostgreSqlFact]
    public async Task Preview_OfAMultiPackageOrderNeedsTheLineAllocationsAndThenCoversEveryPackage()
    {
        var world = NewWorld("wf-preview-multi");
        world.Lines.Clear();
        var first = NewLine(world, "Birinci paket ürünü", 1m, 60m);
        var second = NewLine(world, "İkinci paket ürünü", 1m, 60m);
        world.Lines.AddRange([first, second]);
        world.Package.GrossAmount = world.Package.NetAmount = 60m;
        var other = NewPackage(world.Tenant.Id, world.Marketplace.Id, world.Order.Id, "wf-multi-second", 60m);
        await WithWorldAsync(world, async () =>
        {
            var unallocated = await PreviewAsync(world);
            Assert.Equal(("INVOICE_PACKAGE_LINE_ALLOCATION_INVALID", 422), (unallocated.Error!.Code, unallocated.Error.Status));
            Assert.StartsWith("Çok paketli siparişte", unallocated.Error.Message);

            await using (var db = fixture.CreateContext())
            {
                db.PackageLineAllocations.AddRange(NewAllocation(world, world.Package, first, 1m), NewAllocation(world, other, second, 1m));
                await db.SaveChangesAsync();
            }
            var row = await RowAsync(world);
            Assert.True(row.CanConfirm, row.BlockedReason);
            Assert.Equal(120m, row.PayableTotal);
            Assert.Equal(2, row.Lines.Count);
            Assert.Equal(new[] { world.Package.ExternalPackageId, other.ExternalPackageId }.Order(), row.TargetPackageNumbers!.Order());
        }, db => db.ShipmentPackages.Add(other));
    }

    [PostgreSqlFact]
    public async Task Preview_RefusesTotalsTheLinesDoNotAddUpTo()
    {
        var world = NewWorld("wf-preview-total", gross: 200m);
        world.Lines.Clear();
        world.Lines.Add(NewLine(world, "Eksik tutarlı ürün", 1m, 120m));
        await WithWorldAsync(world, async () =>
        {
            var preview = await PreviewAsync(world);
            Assert.Equal(("INVOICE_TOTAL_MISMATCH", 422), (preview.Error!.Code, preview.Error.Status));
            // With a line the read could not take, the missing amount is that line's ("Okunamayan Ürün Satırı").
            await using (var db = fixture.CreateContext())
                await db.ShipmentPackages.Where(x => x.Id == world.Package.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.UnreadableLineCount, 1));
            var unreadable = await PreviewAsync(world);
            Assert.Equal((InvoiceIssuePolicy.OrderLineUnreadableCode, InvoiceIssuePolicy.OrderLineUnreadableFor("TRENDYOL").Message), (unreadable.Error!.Code, unreadable.Error.Message));
        });
    }

    // Owner, 1 Dec 2026 evening: an order whose every line was cancelled while its package is not is invoiced only after "Bu
    // Sipariş İçin Fatura Gerekmiyor"; with it the invoice is the whole original sale.
    [PostgreSqlFact]
    public async Task Preview_OfAFullyCancelledOrderIsABlockedRowUntilTheOwnerAcknowledges()
    {
        var world = NewWorld("wf-preview-cancelled");
        world.Lines[0].CancelledQuantity = 1m;
        await WithWorldAsync(world, async () =>
        {
            var blocked = await RowAsync(world);
            Assert.Equal((false, InvoiceNoInvoiceDuePolicy.CancelledMessage, "CANCELLED", false, false, false),
                (blocked.CanConfirm, blocked.BlockedReason, blocked.NoInvoiceDue, blocked.NoInvoiceDueAcknowledged, blocked.NoInvoiceDueMayBeTemporary, blocked.NoInvoiceDueForGood));

            var whole = await RowAsync(world, acknowledge: true);
            Assert.True(whole.CanConfirm, whole.BlockedReason);
            Assert.Equal(("CANCELLED", true, 120m, 1m), (whole.NoInvoiceDue, whole.NoInvoiceDueAcknowledged, whole.PayableTotal, Assert.Single(whole.Lines).Quantity));
        });
    }

    // A package Trendyol / n11 split ("UnPacked", stored cancelled) whose new package is not read yet: "every line
    // cancelled" may be temporary, and the row says so.
    [PostgreSqlFact]
    public async Task Preview_OfACancelledOrderWithAnUnreadSplitSaysTheStateMayBeTemporary()
    {
        var world = NewWorld("wf-preview-split");
        world.Lines[0].CancelledQuantity = 1m;
        world.Package.Status = ShipmentPackageStatus.Cancelled;
        world.Package.RawStatus = "UnPacked";
        await WithWorldAsync(world, async () =>
        {
            var blocked = await RowAsync(world);
            Assert.Equal(("CANCELLED", true, false), (blocked.NoInvoiceDue, blocked.NoInvoiceDueMayBeTemporary, blocked.NoInvoiceDueForGood));
            Assert.True((await RowAsync(world, acknowledge: true)).NoInvoiceDueMayBeTemporary);
        });
    }

    // Owner's rule of 6 Nov 2026: returned units never go on a sale invoice. A claim the marketplace approved for one line
    // and refused for the other ("Kısmen Onaylandı" is the claim's state, §4.3) leaves the refused line on the invoice.
    [PostgreSqlFact]
    public async Task Preview_OfAPartlyApprovedReturnInvoicesOnlyTheKeptUnits()
    {
        var world = NewWorld("wf-preview-partial-return");
        world.Lines.Clear();
        var returned = NewLine(world, "İade edilen ürün", 1m, 60m);
        var kept = NewLine(world, "İadesi reddedilen ürün", 1m, 60m);
        world.Lines.AddRange([returned, kept]);
        var claim = new ReturnClaim
        {
            Id = Guid.CreateVersion7(),
            TenantId = world.Tenant.Id,
            ConnectionId = world.Marketplace.Id,
            OrderId = world.Order.Id,
            ExternalClaimId = $"claim-{Guid.NewGuid():N}",
            Status = ReturnClaimStatus.Approved,
            RawStatus = "Accepted",
            LastRemoteModifiedAt = fixture.Now.AddDays(-1),
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        ReturnLine Claimed(OrderLine line, string rawStatus) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = world.Tenant.Id,
            ClaimId = claim.Id,
            OrderLineId = line.Id,
            ExternalLineId = $"claim-line-{Guid.NewGuid():N}",
            Quantity = 1m,
            RawStatus = rawStatus
        };
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            Assert.True(row.CanConfirm, row.BlockedReason);
            Assert.Equal(60m, row.PayableTotal);
            Assert.Equal(kept.TitleSnapshot, Assert.Single(row.Lines).Description);
            var left = Assert.Single(row.ReturnedLines!);
            Assert.Equal((returned.TitleSnapshot, 1m), (left.Description, left.ReturnedQuantity));
            Assert.Null(row.NoInvoiceDue);
        }, db => { db.ReturnClaims.Add(claim); db.ReturnLines.AddRange(Claimed(returned, "Accepted"), Claimed(kept, "Rejected")); });
    }

    [PostgreSqlFact]
    public async Task Preview_OfAFullyReturnedOrderIsABlockedRowUntilTheOwnerAcknowledges()
    {
        var world = NewWorld("wf-preview-full-return");
        var claim = new ReturnClaim
        {
            Id = Guid.CreateVersion7(),
            TenantId = world.Tenant.Id,
            ConnectionId = world.Marketplace.Id,
            OrderId = world.Order.Id,
            ExternalClaimId = $"claim-{Guid.NewGuid():N}",
            Status = ReturnClaimStatus.Approved,
            RawStatus = "Accepted",
            LastRemoteModifiedAt = fixture.Now.AddDays(-1),
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        var claimLine = new ReturnLine
        {
            Id = Guid.CreateVersion7(),
            TenantId = world.Tenant.Id,
            ClaimId = claim.Id,
            OrderLineId = world.Lines[0].Id,
            ExternalLineId = $"claim-line-{Guid.NewGuid():N}",
            Quantity = 1m,
            RawStatus = "Accepted"
        };
        await WithWorldAsync(world, async () =>
        {
            var blocked = await RowAsync(world);
            Assert.Equal((false, InvoiceSaleReturnPolicy.FullyReturnedMessage, "RETURNED"), (blocked.CanConfirm, blocked.BlockedReason, blocked.NoInvoiceDue));
            var whole = await RowAsync(world, acknowledge: true);
            Assert.True(whole.CanConfirm, whole.BlockedReason);
            Assert.Equal(("RETURNED", true, 120m), (whole.NoInvoiceDue, whole.NoInvoiceDueAcknowledged, whole.PayableTotal));
            Assert.Empty(whole.ReturnedLines ?? []);
        }, db => { db.ReturnClaims.Add(claim); db.ReturnLines.Add(claimLine); });
    }

    // §4.4 KDV oranı: the marketplace's rate first, then the product card's; with neither the invoice stops ("KDV Oranı
    // Bilinmiyor") and the rate is never taken as 0.
    [PostgreSqlFact]
    public async Task Preview_TakesTheProductCardsVatRateAndStopsWhenNoneIsKnown()
    {
        var world = NewWorld("wf-preview-vat");
        world.Lines[0].SourceSnapshotJson = "{}";
        await WithWorldAsync(world, async () =>
        {
            var unknown = await RowAsync(world);
            Assert.Equal((false, InvoiceIssuePolicy.LineVatRateUnknownFor("TRENDYOL").Message), (unknown.CanConfirm, unknown.BlockedReason));

            // The same line matched (by its SKU) to a product card that holds 20 %.
            await using (var db = fixture.CreateContext())
            {
                var (product, variant) = CatalogVariant(world, world.Lines[0].Sku, vatRate: 20m);
                db.Products.Add(product);
                db.ProductVariants.Add(variant);
                await db.SaveChangesAsync();
            }
            var fromCard = await RowAsync(world);
            Assert.True(fromCard.CanConfirm, fromCard.BlockedReason);
            Assert.Equal(20m, Assert.Single(fromCard.Lines).VatRate);
        });
    }

    [PostgreSqlFact]
    public async Task Preview_OfAPackageWithAnUnreadableLineCannotBeConfirmed()
    {
        var world = NewWorld("wf-preview-unreadable");
        world.Package.UnreadableLineCount = 1;
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            Assert.Equal((false, InvoiceIssuePolicy.OrderLineUnreadableFor("TRENDYOL").Message), (row.CanConfirm, row.BlockedReason));
        });
    }

    // §4.4 e-Arşiv mi e-Fatura mı: a corporate buyer is looked up. Registered: e-Invoice to the selected alias. Not
    // registered: e-Archive. Unknown or a failed lookup: the invoice stops (EINVOICE_RECIPIENT_REVIEW_REQUIRED).
    [PostgreSqlFact]
    public async Task Preview_OfACorporateBuyerTakesTheTypeTheTaxpayerLookupGivesAndStopsWhenItFails()
    {
        var world = NewWorld("wf-preview-corporate", platformCode: "HEPSIBURADA");
        world.Order.CustomerSnapshotJson = HepsiburadaCorporateBuyerTests.CorporateCustomer;
        world.Order.InvoiceAddressSnapshotJson = HepsiburadaCorporateBuyerTests.CorporateInvoiceAddress;
        world.Order.Derived();
        await WithWorldAsync(world, async () =>
        {
            var registered = new FakeProvider(new EInvoiceTaxpayerLookup(EInvoiceTaxpayerState.Registered, "ÖRNEK TİCARET", [new("urn:mail:defaultpk@example.test", "PK")]));
            var eInvoice = await RowAsync(world, provider: registered);
            Assert.True(eInvoice.CanConfirm, eInvoice.BlockedReason);
            Assert.Equal(("TEMELFATURA", "REGISTERED", "urn:mail:defaultpk@example.test", "Kurumsal", HepsiburadaCorporateBuyerTests.Vkn),
                (eInvoice.InvoiceType, eInvoice.TaxpayerStatus, eInvoice.TargetAlias, eInvoice.CustomerType, eInvoice.TaxIdentityNumber));
            Assert.Equal(1, registered.Lookups);
            // An e-Invoice carries no e-Archive delivery details.
            Assert.Null(eInvoice.DeliveryCarrierName);

            var eArchive = await RowAsync(world, provider: new FakeProvider(EInvoiceTaxpayerLookup.NotRegistered()));
            Assert.Equal(("EARSIVFATURA", "NOT_REGISTERED", true), (eArchive.InvoiceType, eArchive.TaxpayerStatus, eArchive.CanConfirm));

            var failed = await RowAsync(world, provider: new FakeProvider(EInvoiceTaxpayerLookup.Unknown("EFATURAM_SERVER_ERROR")));
            Assert.Equal((false, InvoiceIssuePolicy.EInvoiceRecipientReview.Message, "UNKNOWN"), (failed.CanConfirm, failed.BlockedReason, failed.TaxpayerStatus));
        });
    }

    // 16 Nov 2026: a Hepsiburada buyer of unknown kind (a VKN without a tax office) waits for the owner; nothing is issued.
    [PostgreSqlFact]
    public async Task Preview_OfAHepsiburadaBuyerOfUnknownKindWaitsForTheOwner()
    {
        var world = NewWorld("wf-preview-hb-unknown", platformCode: "HEPSIBURADA");
        world.Order.CustomerSnapshotJson = """{"customerId":"c1","marketplaceInvoiceStatus":"NOT_INVOICED","name":"Hesap Sahibi"}""";
        world.Order.InvoiceAddressSnapshotJson = $$"""{"name":"Örnek Ltd","turkishIdentityNumber":"11111111111","taxNumber":"{{HepsiburadaCorporateBuyerTests.Vkn}}","taxOffice":""}""";
        world.Order.Derived();
        await WithWorldAsync(world, async () =>
        {
            var preview = await PreviewAsync(world, provider: new FakeProvider());
            Assert.Equal((InvoiceIssuePolicy.RecipientKindUnknownCode, 422, InvoiceIssuePolicy.RecipientKindUnknown.Message), (preview.Error!.Code, preview.Error.Status, preview.Error.Message));
        });
    }

    // L06-5: a buyer abroad is stopped before the owner approves, a stopped record of the order too; nobody is asked about the buyer.
    [PostgreSqlFact]
    public async Task Preview_OfABuyerAbroadCannotBeConfirmedAndSaysWhy()
    {
        foreach (var stopped in new[] { false, true })
        {
            var world = NewWorld($"wf-preview-abroad-{stopped}");
            world.Order.InvoiceAddressSnapshotJson = """{"firstName":"Zeynep","lastName":"Kaya","address1":"Örnek Str. 1","city":"Berlin","district":"Mitte","country":"Germany"}""";
            world.Order.Derived();
            await WithWorldAsync(world, async () =>
            {
                var row = await RowAsync(world);
                Assert.Equal((false, InvoiceIssuePolicy.RecipientCountryUnknown.Message), (row.CanConfirm, row.BlockedReason));
                Assert.NotEqual("QUEUED", (await ConfirmOneAsync(world, row, "wf-abroad")).Status);
                Assert.False(await ReadAsync(db => db.IntegrationJobs.AnyAsync(x => x.TenantId == world.Tenant.Id)));
            }, db =>
            {
                if (!stopped) return;
                db.Invoices.Add(NewInvoice(world, InvoiceStatus.Rejected, InvoiceIssuePolicy.RecipientCountryUnknownCode, issued: false));
            });
        }
    }

    [PostgreSqlFact]
    public async Task Preview_RefusesACorporateBuyerWithoutAValidTaxNumber()
    {
        var world = NewWorld("wf-preview-corporate-taxid");
        world.Order.InvoiceAddressSnapshotJson = """{"commercial":true,"company":"Örnek Ltd","taxNumber":"123"}""";
        world.Order.Derived();
        await WithWorldAsync(world, async () =>
        {
            var preview = await PreviewAsync(world, provider: new FakeProvider());
            Assert.Equal(("EFATURAM_CORPORATE_TAX_ID_REQUIRED", 422), (preview.Error!.Code, preview.Error.Status));
        });
    }

    // A non-TRY order is an export (INVOICE_EXPORT_FLOW_REQUIRED, §4.4 "Diğer engeller").
    [PostgreSqlFact]
    public async Task Preview_OfAForeignCurrencyOrderIsBlockedForTheExportFlow()
    {
        var world = NewWorld("wf-preview-export");
        world.Order.Currency = "EUR";
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            Assert.Equal((false, InvoiceIssuePolicy.ExportFlowRequired.Message), (row.CanConfirm, row.BlockedReason));
        });
    }

    // An e-Archive needs the carrier E-Faturam's catalogue knows; without it the internet sale info is turned off with
    // its reason instead of refusing the invoice later (report item 18).
    [PostgreSqlFact]
    public async Task Preview_OfAnEArchiveWithAnUnknownCarrierIsBlockedAndTurnsTheInternetSaleInfoOff()
    {
        var world = NewWorld("wf-preview-carrier");
        world.Package.CargoProviderExternalId = "NO-SUCH-CARRIER";
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            Assert.Equal((false, "E-Arşiv için gönderim tarihi ve E-Faturam kataloğunda doğrulanmış kargo firması gerekli. Sipariş paketini yeniden eşitleyin."), (row.CanConfirm, row.BlockedReason));
            Assert.False(row.IncludeInternetSalesInfo);
            Assert.StartsWith("Taşıyıcı henüz belli değil", row.InternetSalesInfoBlockedReason);
            Assert.Null(row.DeliveryCarrierName);
        });
    }

    // The fixed reasons a new fiscal invoice is not offered, in the order the code asks them.
    [PostgreSqlFact]
    public async Task Preview_BlocksWhenTheMarketplaceAlreadyHoldsOrIsMarkedWithAnInvoice()
    {
        var world = NewWorld("wf-preview-remote");
        await WithWorldAsync(world, async () =>
        {
            await SetPackageAsync(world, p => p.SetProperty(x => x.MarketplaceInvoiceStatus, MarketplaceInvoiceStatus.Invoiced));
            var remote = await RowAsync(world);
            Assert.Equal((false, "REVIEW", "Pazaryeri siparişinde fatura bulundu veya işleniyor. Yeni mali fatura kesimi kapatıldı; önce platformdaki belgeyi eşitleyin."),
                (remote.CanConfirm, remote.NextAction, remote.BlockedReason));

            await SetPackageAsync(world, p => p.SetProperty(x => x.MarketplaceInvoiceStatus, MarketplaceInvoiceStatus.NotInvoiced).SetProperty(x => x.ManualInvoiceStatus, "UPLOADED"));
            var uploaded = await RowAsync(world);
            Assert.Equal((false, "Sipariş fatura yüklendi olarak işaretlenmiş. Yeni mali fatura kesimi kapatıldı; önce fatura durumunu değiştirin."), (uploaded.CanConfirm, uploaded.BlockedReason));
        });
    }

    [PostgreSqlFact]
    public async Task Preview_BlocksAnOrderWithAManualDocumentOrTwoHistoricInvoices()
    {
        var world = NewWorld("wf-preview-manual-document");
        var document = new ManualOrderInvoiceDocument
        {
            Id = Guid.CreateVersion7(),
            TenantId = world.Tenant.Id,
            OrderId = world.Order.Id,
            ConnectionId = world.Marketplace.Id,
            IdempotencyKey = $"manual-{Guid.NewGuid():N}",
            DocumentType = "LINK",
            DocumentUrl = "https://example.test/invoice.pdf",
            Status = "ACTIVE",
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now
        };
        await WithWorldAsync(world, async () =>
        {
            var manual = await RowAsync(world);
            Assert.Equal((false, "MANUAL_DOCUMENT_PRESENT", "Siparişe manuel fatura belgesi eklendi. İkinci mali fatura kesilmedi; aynı belgeyi platforma iletin veya yeni sürümle değiştirin."),
                (manual.CanConfirm, manual.NextAction, manual.BlockedReason));
        }, db => db.ManualOrderInvoiceDocuments.Add(document));

        var legacy = NewWorld("wf-preview-legacy");
        var first = NewInvoice(legacy, InvoiceStatus.Accepted);
        var second = NewInvoice(legacy, InvoiceStatus.Accepted);
        first.OrderFiscalGuarded = second.OrderFiscalGuarded = false;
        await WithWorldAsync(legacy, async () =>
        {
            var row = await RowAsync(legacy);
            Assert.Equal((false, "REVIEW", "Siparişte birden fazla tarihî mali fatura kaydı bulundu. Yeni kesim durduruldu; kayıtlar korunarak incelenmeli."),
                (row.CanConfirm, row.NextAction, row.BlockedReason));
            Assert.Null(row.ExistingInvoiceId);
        }, db => db.Invoices.AddRange(first, second));
    }

    [PostgreSqlFact]
    public async Task Preview_BlocksWhenTheConnectionsInvoiceSwitchIsOffOrTheEnvironmentsDiffer()
    {
        var world = NewWorld("wf-preview-switch");
        world.Marketplace.SettingsJson = """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":false}""";
        await WithWorldAsync(world, async () =>
        {
            var off = await RowAsync(world);
            Assert.Equal((false, MarketplaceInvoiceCreationPolicy.DisabledMessage), (off.CanConfirm, off.BlockedReason));
        });

        var stage = NewWorld("wf-preview-environment");
        stage.Provider.Environment = "STAGE";
        await WithWorldAsync(stage, async () =>
        {
            var row = await RowAsync(stage);
            Assert.Equal((false, InvoiceDeliveryEnvironmentPolicy.DescribeMismatch("STAGE", "PRODUCTION")), (row.CanConfirm, row.BlockedReason));
        });
    }

    // The write gates: a provider without an active credential, the global write switch off, or the marketplace delivery
    // switch off each stop the confirmation with their own reason.
    [PostgreSqlFact]
    public async Task Preview_IsBlockedWithoutACredentialOrWithAWriteSwitchOff()
    {
        var world = NewWorld("wf-preview-gates");
        world.Credential = null;
        await WithWorldAsync(world, async () =>
        {
            var noCredential = await RowAsync(world);
            Assert.Equal((false, "Seçilen E-Faturam bağlantısında etkin kimlik bilgisi yok."), (noCredential.CanConfirm, noCredential.BlockedReason));
        });

        var gates = NewWorld("wf-preview-switches");
        await WithWorldAsync(gates, async () =>
        {
            var writesOff = await RowAsync(gates, configuration: new Dictionary<string, string?> { ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = "true" });
            Assert.Equal((false, "E-Faturam fatura oluşturma izni kapalı veya doğrulanmamış."), (writesOff.CanConfirm, writesOff.BlockedReason));
            var deliveryOff = await RowAsync(gates, configuration: new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" });
            Assert.Equal((false, "Sunucuda pazaryerine fatura iletme anahtarı kapalı."), (deliveryOff.CanConfirm, deliveryOff.BlockedReason));
        });
    }

    // An invoice already on the order is shown as it is; the next action follows its state (ExistingInvoiceNextAction).
    [PostgreSqlFact]
    public async Task Preview_OfAnOrderWithAnInvoiceShowsItsNextAction()
    {
        var world = NewWorld("wf-preview-existing");
        var invoice = NewInvoice(world, InvoiceStatus.Accepted);
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            Assert.Equal((invoice.Id, "ACCEPTED", "DELIVERY_ONLY", true), (row.ExistingInvoiceId, row.ExistingInvoiceStatus, row.NextAction, row.CanConfirm));

            async Task<InvoiceWorkspacePreviewItem> As(InvoiceStatus status, string? code)
            {
                await using (var db = fixture.CreateContext())
                    await db.Invoices.Where(x => x.Id == invoice.Id).ExecuteUpdateAsync(x => x.SetProperty(i => i.Status, status).SetProperty(i => i.LastErrorCode, code));
                return await RowAsync(world);
            }
            var completed = await As(InvoiceStatus.Completed, null);
            Assert.Equal(("NONE", false), (completed.NextAction, completed.CanConfirm));
            var running = await As(InvoiceStatus.Submitted, null);
            Assert.Equal(("WAIT", false), (running.NextAction, running.CanConfirm));
            var review = await As(InvoiceStatus.ManualReview, "SOMETHING_TO_REVIEW");
            Assert.Equal(("REVIEW", false, "Bu paket için mevcut mali fatura kaydı var. Durumu incelenmeden yeni mali gönderim başlatılamaz."), (review.NextAction, review.CanConfirm, review.BlockedReason));
            var buyerRejected = await As(InvoiceStatus.Rejected, InvoiceProblemNoticePolicy.BuyerRejectedCode);
            Assert.Equal(("REVIEW", false, InvoiceProblemNoticePolicy.BuyerRejectedRefusalMessage), (buyerRejected.NextAction, buyerRejected.CanConfirm, buyerRejected.BlockedReason));
        }, db => db.Invoices.Add(invoice));
    }

    [PostgreSqlFact]
    public async Task Preview_RefusesAnotherProviderThanTheExistingInvoicesAndHoldsALegacyPackageRecord()
    {
        var world = NewWorld("wf-preview-provider-mismatch");
        var otherProvider = NewConnection(world.Tenant.Id, "TRENDYOL_EFATURAM", "wf-other-efaturam");
        var invoice = NewInvoice(world, InvoiceStatus.Accepted);
        await WithWorldAsync(world, async () =>
        {
            var mismatch = await PreviewAsync(world, [new(world.Order.Id, world.Package.Id, otherProvider.Id)]);
            Assert.Equal(("INVOICE_PROVIDER_MISMATCH", 409, "Mevcut faturanın sağlayıcısı kullanılmalıdır. Başka sağlayıcıyla yeniden mali fatura oluşturulamaz."),
                (mismatch.Error!.Code, mismatch.Error.Status, mismatch.Error.Message));

            // An order-guarded invoice tied to one package (a record of the old package-level model).
            await using (var db = fixture.CreateContext())
                await db.Invoices.Where(x => x.Id == invoice.Id).ExecuteUpdateAsync(x => x.SetProperty(i => i.PackageId, world.Package.Id));
            var legacy = await RowAsync(world);
            Assert.Equal((false, "REVIEW", "Sipariş düzeyinde korunan eski bir mali fatura kaydı paketle ilişkili. Kayıt eşlemesi incelenmeden yeni işlem başlatılmadı."),
                (legacy.CanConfirm, legacy.NextAction, legacy.BlockedReason));
        }, db => { db.PlatformConnections.Add(otherProvider); db.Invoices.Add(invoice); });
    }

    // The digest covers what the owner approves: a changed amount, buyer or package state gives another digest.
    [PostgreSqlFact]
    public async Task Preview_DigestChangesWithTheOrderAndStaysForTheSameData()
    {
        var world = NewWorld("wf-preview-digest");
        await WithWorldAsync(world, async () =>
        {
            var first = await RowAsync(world);
            Assert.Equal(first.PreviewDigest, (await RowAsync(world)).PreviewDigest);
            // L16-4: the panel looking at the marketplace again and finding the same is no change.
            await SetPackageAsync(world, x => x.SetProperty(p => p.MarketplaceInvoiceObservedAt, DateTimeOffset.UtcNow));
            Assert.Equal(first.PreviewDigest, (await RowAsync(world)).PreviewDigest);
            await using (var db = fixture.CreateContext())
                await db.Orders.Where(x => x.Id == world.Order.Id).ExecuteUpdateAsync(x => x.SetProperty(o => o.ShipmentAddressSnapshotJson, """{"city":"Ankara"}"""));
            Assert.NotEqual(first.PreviewDigest, (await RowAsync(world)).PreviewDigest);
        });
    }

    private async Task SetPackageAsync(World world, Action<Microsoft.EntityFrameworkCore.Query.UpdateSettersBuilder<ShipmentPackage>> update)
    {
        await using var db = fixture.CreateContext();
        await db.ShipmentPackages.Where(x => x.Id == world.Package.Id).ExecuteUpdateAsync(update);
    }

    private (Product Product, ProductVariant Variant) CatalogVariant(World world, string sku, decimal vatRate)
    {
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, Title = "KDV kartı", Description = "", VatRate = vatRate, VatInclusion = "INCLUDED", Status = ProductStatus.Active, CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        var variant = new ProductVariant
        {
            Id = Guid.CreateVersion7(),
            TenantId = world.Tenant.Id,
            ProductId = product.Id,
            Sku = sku,
            SkuNormalized = CatalogKeyNormalizer.Key(sku),
            Barcode = sku,
            OptionSignature = sku,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now
        };
        return (product, variant);
    }
}
