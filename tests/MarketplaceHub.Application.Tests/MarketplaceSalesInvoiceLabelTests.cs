using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class MarketplaceSalesInvoiceLabelTests
{
    [Theory]
    [InlineData("INVOICED")]
    [InlineData("Invoiced")]
    public void InvoicedPackageStatusWithoutMatchedLocalInvoiceIsPresentedForReview(string rawStatus)
    {
        var label = InvoiceLabelPolicy.InvoiceLabel(null, "{}", [rawStatus]);

        Assert.Equal("FATURA_KONTROLDE", label);
    }

    [Fact]
    public void MissingRemoteInvoiceStatusIsPresentedAsUnknownInsteadOfWaiting()
    {
        var label = InvoiceLabelPolicy.InvoiceLabel(null, "{}", ["Delivered"]);

        Assert.Equal("FATURA_BILINMIYOR", label);
    }

    [Theory]
    [InlineData("INVOICED", "FATURA_KONTROLDE")]
    [InlineData("NOT_INVOICED", "FATURA_BEKLIYOR")]
    public void HepsiburadaOrderDetailInvoiceEvidenceIsPresented(string marketplaceStatus, string expected)
    {
        var label = InvoiceLabelPolicy.InvoiceLabelForPlatform(null, MarketplaceInvoiceStatus.Unknown,
            $$"""{"marketplaceInvoiceStatus":"{{marketplaceStatus}}"}""", [], "HEPSIBURADA");

        Assert.Equal(expected, label);
    }

    // A seller-panel upload is invisible to the n11, PTT AVM and Pazarama APIs, so the panel's own record decides:
    // without a panel invoice the package waits for one (owner, 24 Oct and 31 Oct 2026).
    [Theory]
    [InlineData("N11")]
    [InlineData("PTTAVM")]
    [InlineData("PAZARAMA")]
    public void UnreportedPlatformOrdersWithoutAPanelInvoiceWaitForAnInvoice(string platformCode)
    {
        var label = InvoiceLabelPolicy.InvoiceLabelForPlatform(null, MarketplaceInvoiceStatus.Unknown, "{}", ["Delivered"], platformCode);

        Assert.Equal("FATURA_BEKLIYOR", label);
    }

    // Platforms that report the state keep an absent observation unknown.
    [Theory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    public void ReportingPlatformOrderWithoutInvoiceEvidenceStaysUnknown(string platformCode) =>
        Assert.Equal("FATURA_BILINMIYOR", InvoiceLabelPolicy.InvoiceLabelForPlatform(null, MarketplaceInvoiceStatus.Unknown, "{}", ["Delivered"], platformCode));

    [Theory]
    [InlineData("PTTAVM", MarketplaceInvoiceStatus.Invoiced)]
    [InlineData("PTTAVM", MarketplaceInvoiceStatus.Received)]
    [InlineData("PAZARAMA", MarketplaceInvoiceStatus.Invoiced)]
    public void UnreportedPlatformOrderWithAnObservedInvoiceIsIssued(string platformCode, MarketplaceInvoiceStatus status) =>
        Assert.Equal("FATURA_KONTROLDE", InvoiceLabelPolicy.InvoiceLabelForPlatform(null, status, "{}", ["Delivered"], platformCode));

    // A completed panel invoice reads as issued; one still on its way or refused keeps its own state.
    [Theory]
    [InlineData(InvoiceStatus.Completed, "FATURA_KONTROLDE")]
    [InlineData(InvoiceStatus.MarketplacePending, "FATURA_ISLENIYOR")]
    [InlineData(InvoiceStatus.Rejected, "FATURA_REDDEDILDI")]
    public void PazaramaPanelInvoiceDecidesTheLabel(InvoiceStatus status, string expected) =>
        Assert.Equal(expected, InvoiceLabelPolicy.InvoiceLabelForPlatform(status, "GIB2026000000001", MarketplaceInvoiceStatus.Unknown, "{}", ["Delivered"], "PAZARAMA"));

    [Theory]
    [InlineData("FATURA_BEKLIYOR", true)]
    [InlineData("FATURA_KONTROLDE", false)]
    public void WorkspaceCountsAnUnreportedWaitingPackageAsUninvoiced(string label, bool canCreate) =>
        Assert.Equal(canCreate, InvoiceWorkspaceReader.IsWorkspaceInvoiceUninvoiced(label, canCreate, marketplaceInvoicePresent: label == "FATURA_KONTROLDE"));

    [Fact]
    public void N11OrderWithAnInvoiceLinkIsShownForReview()
    {
        var label = InvoiceLabelPolicy.InvoiceLabelForPlatform(null, MarketplaceInvoiceStatus.Unknown, """{"invoiceLink":"https://example.com/a.pdf","invoiceDate":"2026-10-08"}""", ["Delivered"], "N11");

        Assert.Equal("FATURA_KONTROLDE", label);
    }

    [Fact]
    public void N11OrderWithAnEmptyInvoiceLinkStillWaitsForAnInvoice() =>
        Assert.Equal("FATURA_BEKLIYOR", InvoiceLabelPolicy.InvoiceLabelForPlatform(null, MarketplaceInvoiceStatus.Unknown, """{"invoiceLink":"","invoiceDate":""}""", ["Delivered"], "N11"));

    [Fact]
    public void ReturnWithoutInvoiceEvidenceIsPresentedAsUnknown()
    {
        var label = InvoiceLabelPolicy.ReturnInvoiceLabel(null, MarketplaceInvoiceStatus.Unknown, "{}", ["Delivered"]);

        Assert.Equal("FATURA_BILINMIYOR", label);
    }

    [Fact]
    public void ReturnWithRemoteInvoicedEvidenceWithoutMatchedLocalInvoiceRemainsForReview()
    {
        var label = InvoiceLabelPolicy.ReturnInvoiceLabel(null, MarketplaceInvoiceStatus.Unknown, "{}", ["Invoiced"]);

        Assert.Equal("FATURA_KONTROLDE", label);
    }

    [Theory]
    [InlineData(InvoiceStatus.Rejected)]
    [InlineData(InvoiceStatus.ValidationFailed)]
    [InlineData(InvoiceStatus.ManualReview)]
    public void LocalInvoiceFailureWinsOverInvoicedMarketplaceSnapshot(InvoiceStatus failureStatus)
    {
        var label = InvoiceLabelPolicy.InvoiceLabel(new Invoice { Status = failureStatus, InvoiceType = "EARSIV", SequencePurpose = "MANUAL", Currency = "TRY", Note = string.Empty, IdempotencyKey = "test" }, MarketplaceInvoiceStatus.Invoiced, "{}", []);

        Assert.Equal("FATURA_REDDEDILDI", label);
    }

    [Fact]
    public void CompletedFiscalInvoiceWithoutMarketplaceDeliveryProofStaysUnderReview()
    {
        var label = InvoiceLabelPolicy.InvoiceLabel(
            InvoiceStatus.Completed,
            "INV-1",
            MarketplaceInvoiceStatus.Invoiced,
            "{}",
            [],
            marketplaceDeliveryConfirmed: false);

        Assert.Equal("FATURA_KONTROLDE", label);
    }

    [Fact]
    public void CompletedFiscalInvoiceWithConfirmedMarketplaceDeliveryIsIssued()
    {
        var label = InvoiceLabelPolicy.InvoiceLabel(
            InvoiceStatus.Completed,
            "INV-1",
            MarketplaceInvoiceStatus.Unknown,
            "{}",
            [],
            marketplaceDeliveryConfirmed: true);

        Assert.Equal("FATURA_KONTROLDE", label);
    }

    // An invoice that waits for the owner's review reads "İnceleme Gerekli" on both pages although the marketplace has it; one the
    // marketplace does not have keeps the invoice page's "Fatura İletilemedi", and a status set by hand decides on both.
    [Theory]
    [InlineData("remote-1", "GIB2026000000001", "CONFIRMED", null, "FATURA_INCELEME_GEREKLI", "FATURA_INCELEME_GEREKLI")]
    [InlineData(null, "GIB2026000000001", "CONFIRMED", null, "FATURA_INCELEME_GEREKLI", "FATURA_INCELEME_GEREKLI")]
    [InlineData("remote-1", null, "CONFIRMED", null, "FATURA_INCELEME_GEREKLI", "FATURA_INCELEME_GEREKLI")]
    [InlineData("remote-1", "GIB2026000000001", "CONFIRMED", "UPLOADED", "FATURA_KONTROLDE", "FATURA_KONTROLDE")]
    [InlineData("remote-1", "GIB2026000000001", null, null, "FATURA_INCELEME_GEREKLI", "FATURA_PLATFORMA_AKTARILMADI")]
    [InlineData(null, "GIB2026000000001", null, null, "FATURA_INCELEME_GEREKLI", "FATURA_PLATFORMA_AKTARILMADI")]
    public void AnInvoiceInReviewReadsTheSameOnTheOrdersAndInvoicePagesOnceDelivered(string? reference, string? number, string? delivery, string? setByHand, string orders, string invoices)
    {
        var at = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        var package = new WorkspacePackageProjection(Guid.NewGuid(), "PKG-1", Guid.NewGuid(), Guid.NewGuid(), null, null, ShipmentPackageStatus.Delivered, "Delivered", at,
            MarketplaceInvoiceStatus.Invoiced, null, null, null, setByHand);
        var order = new WorkspaceOrderProjection(package.OrderId, "O-1", "DELIVERED", at, "{}", "{}", "{}");
        var connection = new WorkspaceConnectionProjection(package.ConnectionId, "TRENDYOL", "Trendyol", true, "PRODUCTION");
        var projection = new WorkspaceInvoiceProjection(Guid.NewGuid(), order.Id, package.Id, InvoiceStatus.ManualReview, number, "PLATFORM_INVOICE_ALREADY_PRESENT", reference, at, delivery, false);
        var row = new WorkspaceCandidate(package, order, connection, projection, InvoiceWorkspaceLabels.WorkspaceInvoiceStatus(package, order, projection, connection),
            CanCreateInvoice: false, IsDueSoon: false, DeliveredAt: at, InvoiceDueAt: null, Amount: 120m, CustomerName: "", InvoiceCreationEnabled: true);
        var invoice = new Invoice { Status = InvoiceStatus.ManualReview, InvoiceNumber = number, ExternalReference = reference, InvoiceType = "EARSIV", SequencePurpose = "SALE", Currency = "TRY", Note = string.Empty, IdempotencyKey = "test" };

        Assert.Equal(orders, InvoiceLabelPolicy.PackageInvoiceLabel(new ShipmentPackage { ManualInvoiceStatus = setByHand, MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Invoiced, ExternalPackageId = "PKG-1", RawStatus = "Delivered" },
            invoice, "{}", [], "TRENDYOL", delivery is not null));
        Assert.Equal(invoices, InvoiceWorkspaceLabels.WorkspaceInvoiceDisplayStatus(row));
    }

    [Fact]
    public void MarketplaceDeliveryFailureRemainsRetryableInsteadOfLookingLikeFiscalRejection()
    {
        var label = InvoiceLabelPolicy.InvoiceLabel(
            new Invoice { Status = InvoiceStatus.MarketplaceFailed, InvoiceType = "EARSIV", SequencePurpose = "SALE", Currency = "TRY", Note = string.Empty, IdempotencyKey = "test" },
            MarketplaceInvoiceStatus.Invoiced,
            "{}",
            []);

        Assert.Equal("FATURA_PLATFORMA_AKTARILMADI", label);
    }

    [Fact]
    public void ShopifyDraftInvoiceIsPresentedAsWaiting()
    {
        var invoice = new Invoice { Status = InvoiceStatus.Draft, InvoiceType = "EARSIV", SequencePurpose = "MANUAL", Currency = "TRY", Note = string.Empty, IdempotencyKey = "test" };

        var label = InvoiceLabelPolicy.InvoiceLabelForPlatform(invoice, MarketplaceInvoiceStatus.Invoiced, "{}", [], "SHOPIFY");

        Assert.Equal("FATURA_BEKLIYOR", label);
    }

    [Fact]
    public void ShopifyCompletedManualInvoiceIsPresentedAsUploaded()
    {
        var invoice = new Invoice { Status = InvoiceStatus.Completed, InvoiceType = "EARSIV", SequencePurpose = "MANUAL", Currency = "TRY", Note = string.Empty, IdempotencyKey = "test" };

        var label = InvoiceLabelPolicy.InvoiceLabelForPlatform(invoice, MarketplaceInvoiceStatus.Unknown, "{}", [], "SHOPIFY");

        Assert.Equal("FATURA_KONTROLDE", label);
    }

    [Fact]
    public void ShopifyDisplayPackageSkipsSyntheticRemainderAndPrefersTrackingNumber()
    {
        var synthetic = new ShipmentPackage { ExternalPackageId = "order:6290000000001:remainder", RawStatus = "Cancelled", Status = ShipmentPackageStatus.Cancelled, StatusOccurredAt = DateTimeOffset.UtcNow.AddMinutes(5) };
        var untracked = new ShipmentPackage { ExternalPackageId = "fulfillment-1", RawStatus = "Created", Status = ShipmentPackageStatus.New, StatusOccurredAt = DateTimeOffset.UtcNow.AddMinutes(1) };
        var tracked = new ShipmentPackage { ExternalPackageId = "fulfillment-2", RawStatus = "Shipped", Status = ShipmentPackageStatus.Shipped, CargoTrackingNumber = "TRK-2", StatusOccurredAt = DateTimeOffset.UtcNow };

        var selected = InvoiceLabelPolicy.SelectDisplayPackage([synthetic, untracked, tracked], "SHOPIFY");

        Assert.Same(tracked, selected);
    }

    [Fact]
    public void AnOrderShowsThePackageStillToBeSentBeforeTheSentOneAndACancelledOneLast()
    {
        ShipmentPackage Package(string id, ShipmentPackageStatus status, int minutes) => new() { ExternalPackageId = id, RawStatus = status.ToString(), Status = status, StatusOccurredAt = DateTimeOffset.UnixEpoch.AddMinutes(minutes) };
        var waiting = Package("waiting", ShipmentPackageStatus.ReadyToShip, 1);
        var sent = Package("sent", ShipmentPackageStatus.Shipped, 5);
        var cancelled = Package("cancelled", ShipmentPackageStatus.Cancelled, 9);
        var unpaid = Package("unpaid", ShipmentPackageStatus.PaymentPending, 2);

        Assert.Equal([waiting, sent, cancelled], InvoiceLabelPolicy.InDisplayOrder([cancelled, sent, waiting], "TRENDYOL"));
        Assert.Same(waiting, InvoiceLabelPolicy.SelectDisplayPackage([cancelled, sent, waiting], "HEPSIBURADA"));
        Assert.Same(sent, InvoiceLabelPolicy.SelectDisplayPackage([unpaid, sent], "TRENDYOL"));
        Assert.Same(cancelled, InvoiceLabelPolicy.SelectDisplayPackage([cancelled], "TRENDYOL"));
        Assert.Equal([sent, waiting, cancelled], InvoiceLabelPolicy.InDisplayOrder([cancelled, sent, waiting], "SHOPIFY"));
    }
}
