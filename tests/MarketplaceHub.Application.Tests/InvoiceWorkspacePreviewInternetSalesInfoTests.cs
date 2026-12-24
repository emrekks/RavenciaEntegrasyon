using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The internet sale info stage of the workspace preview (InvoiceWorkspaceWorkflow.InternetSalesInfoBlockedReason, split out
// of BuildWorkspacePreviewAsync on 13 Dec 2026): report item 18, the option is turned off with its reason instead of the
// invoice being refused later. Only a new e-Archive asks; the carrier comes first, then the marketplace's payment info.
public sealed class InvoiceWorkspacePreviewInternetSalesInfoTests
{
    private const string CarrierUnknown = "Taşıyıcı henüz belli değil (PttAVM'de takip numarası, Shopify'da gönderim gelmeden bulunamaz); internet satış bilgisi gönderimden sonra eklenebilir.";

    [Fact]
    public void A_new_eArchive_on_a_marketplace_with_payment_info_keeps_the_option() =>
        Assert.Null(InvoiceWorkspaceWorkflow.InternetSalesInfoBlockedReason(null, "EARSIVFATURA", null, Connection(PlatformCodes.Trendyol), Order("{}")));

    [Fact]
    public void An_invoice_already_on_the_order_or_an_eInvoice_is_not_asked()
    {
        var existing = new Invoice { InvoiceType = "EARSIVFATURA", SequencePurpose = "SALE", Currency = "TRY", Note = "", IdempotencyKey = "existing" };
        Assert.Null(InvoiceWorkspaceWorkflow.InternetSalesInfoBlockedReason(existing, "EARSIVFATURA", "kargo yok", Connection(PlatformCodes.Shopify), Order("{}")));
        Assert.Null(InvoiceWorkspaceWorkflow.InternetSalesInfoBlockedReason(null, "TEMELFATURA", "kargo yok", Connection(PlatformCodes.Shopify), Order("{}")));
    }

    // L51-9: the approval of a draft that never reached the provider writes this choice, so it is asked like a new one.
    [Fact]
    public void A_draft_that_never_reached_the_provider_is_asked_like_a_new_one()
    {
        var unsent = new Invoice { InvoiceType = "EARSIVFATURA", SequencePurpose = "SALE", Currency = "TRY", Note = "", IdempotencyKey = "unsent", Status = InvoiceStatus.ManualReview, LastErrorCode = InvoiceIssuePolicy.PreIssueChangedCode };
        Assert.StartsWith("Shopify mağaza adresi", InvoiceWorkspaceWorkflow.InternetSalesInfoBlockedReason(unsent, "EARSIVFATURA", null, Connection(PlatformCodes.Shopify), Order("{}")));
    }

    [Fact]
    public void An_unknown_carrier_turns_it_off_before_the_payment_info_is_read() =>
        Assert.Equal(CarrierUnknown,
            InvoiceWorkspaceWorkflow.InternetSalesInfoBlockedReason(null, "EARSIVFATURA", "E-Arşiv için kargo gerekli.", Connection(PlatformCodes.Trendyol), Order("{}")));

    [Fact]
    public void A_shopify_order_without_its_shop_address_or_payment_means_turns_it_off_with_the_shopify_reason() =>
        Assert.Equal("Shopify mağaza adresi veya siparişin ödeme yöntemi okunamadı; sipariş yeniden eşitlendikten sonra internet satış bilgisi eklenebilir.",
            InvoiceWorkspaceWorkflow.InternetSalesInfoBlockedReason(null, "EARSIVFATURA", null, Connection(PlatformCodes.Shopify), Order("{}")));

    [Fact]
    public void A_marketplace_without_payment_info_turns_it_off() =>
        Assert.Equal("Bu pazaryeri için internet satış bilgisi doldurulamıyor.",
            InvoiceWorkspaceWorkflow.InternetSalesInfoBlockedReason(null, "EARSIVFATURA", null, Connection("UNKNOWN_MARKET"), Order("{}")));

    private static PlatformConnection Connection(string platformCode) => new()
    {
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = platformCode,
        ExternalStoreId = "store",
        Status = "ACTIVE",
        ApiVersion = "V1"
    };

    private static Order Order(string customerJson) => new()
    {
        ExternalOrderId = "order",
        OrderNumber = "order",
        Currency = "TRY",
        CustomerSnapshotJson = customerJson,
        ShipmentAddressSnapshotJson = "{}",
        InvoiceAddressSnapshotJson = "{}",
        DerivedStatus = "DELIVERED",
        OrderedAt = new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero)
    };
}
