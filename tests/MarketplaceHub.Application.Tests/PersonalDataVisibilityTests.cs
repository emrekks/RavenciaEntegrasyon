using System.Text.Json;
using MarketplaceHub.Api.Security;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// SEC-009: READONLY gets the buyers' personal data masked in every answer that carries it; every role that works with
// orders gets the very same answer as before (the same instance: nothing is copied or changed for them).
public sealed class PersonalDataVisibilityTests
{
    private static readonly string[] WorkingRoles = ["OWNER", "ADMINISTRATOR", "OPERATIONS", "ACCOUNTING", "Owner"];
    private const string ShipmentJson = """{"fullName":"Ahmet Yılmaz","address":"Caferağa Mah. Moda Cad. No:5","phone":"05321234567","city":"İstanbul","district":"Kadıköy","countryCode":"TR","postalCode":34710,"isCorporate":false,"lines":["Daire 3"],"tckn":"12345678901","empty":""}""";

    private static readonly OrderAddressView Address = new("Ahmet Yılmaz", "Caferağa Mah. Moda Cad. No:5 Kadıköy İstanbul", "Caferağa Mah. Moda Cad. No:5", "Daire 3", "Caferağa", "Kadıköy", "İstanbul", "34710", "TR", true, "PUP");

    [Theory]
    [InlineData("OWNER", true)]
    [InlineData("ADMINISTRATOR", true)]
    [InlineData("OPERATIONS", true)]
    [InlineData("ACCOUNTING", true)]
    [InlineData("read_only", false)]
    [InlineData("READONLY", false)]
    [InlineData(null, false)]
    [InlineData("SOMETHING", false)]
    public void Only_the_roles_that_work_with_orders_see_personal_data(string? role, bool sees) =>
        Assert.Equal(sees, PersonalDataVisibility.CanSee(role));

    [Theory]
    [InlineData("Ahmet Yılmaz", "A*** Y***")]
    [InlineData("  Şule   Nur Öz ", "Ş*** N*** Ö***")]
    [InlineData("—", "—")]
    [InlineData("", "")]
    public void A_name_keeps_only_its_initials(string name, string masked) => Assert.Equal(masked, PersonalDataVisibility.MaskName(name));

    [Theory]
    [InlineData("+90 532 123 45 67", "***67")]
    [InlineData("12", "***")]
    [InlineData(null, null)]
    public void A_phone_keeps_only_its_last_two_digits(string? phone, string? masked) => Assert.Equal(masked, PersonalDataVisibility.MaskPhone(phone));

    [Fact]
    public void An_email_and_an_identity_number_are_masked()
    {
        Assert.Equal("a***@***", PersonalDataVisibility.MaskEmail("ahmet@example.com"));
        Assert.Null(PersonalDataVisibility.MaskEmail(null));
        Assert.Equal("***", PersonalDataVisibility.MaskIdentity("12345678901"));
        Assert.Equal("***", PersonalDataVisibility.MaskIdentity("***8901"));
    }

    [Fact]
    public void An_address_snapshot_keeps_its_shape_and_place_names_and_masks_the_rest()
    {
        var masked = JsonDocument.Parse(PersonalDataVisibility.MaskAddressJson(ShipmentJson)).RootElement;
        Assert.Equal("***", masked.GetProperty("fullName").GetString());
        Assert.Equal("***", masked.GetProperty("address").GetString());
        Assert.Equal("***", masked.GetProperty("phone").GetString());
        Assert.Equal("***", masked.GetProperty("postalCode").GetString());
        Assert.Equal("***", masked.GetProperty("tckn").GetString());
        Assert.Equal("***", masked.GetProperty("lines")[0].GetString());
        Assert.Equal("İstanbul", masked.GetProperty("city").GetString());
        Assert.Equal("Kadıköy", masked.GetProperty("district").GetString());
        Assert.Equal("TR", masked.GetProperty("countryCode").GetString());
        Assert.False(masked.GetProperty("isCorporate").GetBoolean());
        Assert.Equal("", masked.GetProperty("empty").GetString());
        Assert.Equal("{}", PersonalDataVisibility.MaskAddressJson("{}"));
        Assert.Equal("***", PersonalDataVisibility.MaskAddressJson("not json Ahmet"));
        Assert.Null(PersonalDataVisibility.MaskOptionalAddressJson(null));
    }

    [Fact]
    public void Order_list_is_masked_for_readonly_and_unchanged_for_working_roles()
    {
        var item = new OrderListView(Guid.NewGuid(), "1001", "NEW", "TRY", 100m, DateTimeOffset.UtcNow, 1, 1, 3,
            CustomerName: "Ahmet Yılmaz", CustomerTaxOrIdentityNumber: "***8901", ShipmentAddress: Address);
        var page = new PageResult<OrderListView>([item], null, false, 1);

        foreach (var role in WorkingRoles) Assert.Same(page, PersonalDataVisibility.ForRole(page, role));

        var masked = Assert.Single(PersonalDataVisibility.ForRole(page, "READONLY").Items);
        Assert.Equal("A*** Y***", masked.CustomerName);
        Assert.Equal("***", masked.CustomerTaxOrIdentityNumber);
        Assert.Equal("A*** Y***", masked.ShipmentAddress!.FullName);
        Assert.Equal("***", masked.ShipmentAddress.FullAddress);
        Assert.Equal("***", masked.ShipmentAddress.Address1);
        Assert.Equal("***", masked.ShipmentAddress.Address2);
        Assert.Equal("***", masked.ShipmentAddress.Neighborhood);
        Assert.Equal("***", masked.ShipmentAddress.PostalCode);
        Assert.Equal("Kadıköy", masked.ShipmentAddress.District);
        Assert.Equal("İstanbul", masked.ShipmentAddress.City);
        Assert.Equal("TR", masked.ShipmentAddress.CountryCode);
        Assert.True(masked.ShipmentAddress.IsDeliveryPoint);
        // Nothing else of the row changes.
        Assert.Equal(item with { CustomerName = masked.CustomerName, CustomerTaxOrIdentityNumber = masked.CustomerTaxOrIdentityNumber, ShipmentAddress = masked.ShipmentAddress }, masked);
    }

    [Fact]
    public void Order_detail_is_masked_for_readonly_and_unchanged_for_working_roles()
    {
        var detail = new OrderDetailView(Guid.NewGuid(), "1001", "NEW", "TRY", 100m, 0m, 100m, DateTimeOffset.UtcNow, [], [], 4,
            CustomerName: "Ahmet Yılmaz", CustomerEmail: "ahmet@example.com", CustomerTaxOrIdentityNumber: "12345678901",
            ShipmentAddressJson: ShipmentJson, InvoiceAddressJson: ShipmentJson, CustomerPhone: "05321234567", ShipmentAddress: Address);
        var result = ServiceResult<OrderDetailView>.Ok(detail);

        foreach (var role in WorkingRoles) Assert.Same(result, PersonalDataVisibility.ForRole(result, role));

        var masked = PersonalDataVisibility.ForRole(result, "READONLY").Value!;
        Assert.Equal("A*** Y***", masked.CustomerName);
        Assert.Equal("a***@***", masked.CustomerEmail);
        Assert.Equal("***", masked.CustomerTaxOrIdentityNumber);
        Assert.Equal("***67", masked.CustomerPhone);
        Assert.DoesNotContain("Ahmet", masked.ShipmentAddressJson, StringComparison.Ordinal);
        Assert.DoesNotContain("0532", masked.InvoiceAddressJson, StringComparison.Ordinal);
        Assert.Contains("Kadıköy", masked.ShipmentAddressJson, StringComparison.Ordinal);
        Assert.Equal("***", masked.ShipmentAddress!.FullAddress);
        Assert.Equal(4, masked.Version);

        var missing = ServiceResult<OrderDetailView>.Fail("RESOURCE_NOT_FOUND", "x", 404);
        Assert.Same(missing, PersonalDataVisibility.ForRole(missing, "READONLY"));
    }

    [Fact]
    public void Returns_are_masked_for_readonly_and_unchanged_for_working_roles()
    {
        var page = new PageResult<ReturnListView>([new ReturnListView(Guid.NewGuid(), "C1", "1001", "OPEN", "Created", null, null, 1, CustomerName: "Ahmet Yılmaz")], null, false);
        var detail = ServiceResult<ReturnDetailView>.Ok(new ReturnDetailView(Guid.NewGuid(), "C1", "1001", "OPEN", "Created", null, null, null, [], 1, CustomerName: "Ahmet Yılmaz"));

        foreach (var role in WorkingRoles)
        {
            Assert.Same(page, PersonalDataVisibility.ForRole(page, role));
            Assert.Same(detail, PersonalDataVisibility.ForRole(detail, role));
        }
        Assert.Equal("A*** Y***", Assert.Single(PersonalDataVisibility.ForRole(page, "READONLY").Items).CustomerName);
        Assert.Equal("A*** Y***", PersonalDataVisibility.ForRole(detail, "READONLY").Value!.CustomerName);
    }

    [Fact]
    public void Invoice_workspace_rows_are_masked_for_readonly_and_unchanged_for_working_roles()
    {
        var item = new InvoiceWorkspaceItemView(Guid.NewGuid(), Guid.NewGuid(), "1001", "Ahmet Yılmaz", DateTimeOffset.UtcNow, "DELIVERED", null, null, false, "TRY", 10m, 1,
            null, null, null, null, "FATURA_BEKLIYOR", null, true, ShipmentAddressJson: ShipmentJson, InvoiceAddressJson: null);
        var page = new InvoiceWorkspacePageView([item], 1, 1, 50, 1, 1, 0, 0, 0, 1, false, [], [], []);

        foreach (var role in WorkingRoles) Assert.Same(page, PersonalDataVisibility.ForRole(page, role));

        var masked = Assert.Single(PersonalDataVisibility.ForRole(page, "READONLY").Items);
        Assert.Equal("A*** Y***", masked.CustomerName);
        Assert.DoesNotContain("Ahmet", masked.ShipmentAddressJson!, StringComparison.Ordinal);
        Assert.Null(masked.InvoiceAddressJson);
    }

    [Fact]
    public void Questions_are_masked_for_readonly_and_unchanged_for_working_roles()
    {
        var question = new MarketplaceQuestionView(Guid.NewGuid(), Guid.NewGuid(), "TRENDYOL", "Mağaza", "Q1", "PRODUCT", "WAITING", "Beden?", null, null, null, null, null,
            "Ahmet Yılmaz", null, [], null, null, null, DateTimeOffset.UtcNow, 1);
        IReadOnlyList<MarketplaceQuestionView> history = [question];
        var page = new MarketplaceQuestionListPage(history, 1, 50, 1) { NextCursor = "c", HasMore = true };

        foreach (var role in WorkingRoles)
        {
            Assert.Same(question, PersonalDataVisibility.ForRole(question, role));
            Assert.Same(history, PersonalDataVisibility.ForRole(history, role));
            Assert.Same(page, PersonalDataVisibility.ForRole(page, role));
        }
        Assert.Equal("A*** Y***", PersonalDataVisibility.ForRole(question, "READONLY")!.CustomerName);
        Assert.Equal("A*** Y***", Assert.Single(PersonalDataVisibility.ForRole(history, "READONLY")!).CustomerName);
        var maskedPage = PersonalDataVisibility.ForRole(page, "READONLY");
        Assert.Equal("A*** Y***", Assert.Single(maskedPage.Items).CustomerName);
        Assert.Equal("c", maskedPage.NextCursor);
        Assert.Null(PersonalDataVisibility.ForRole((MarketplaceQuestionView?)null, "READONLY"));
    }

    [Fact]
    public void Job_detail_order_context_is_masked_for_readonly_and_unchanged_for_working_roles()
    {
        var order = new JobOrderContextView(Guid.NewGuid(), "1001", "E1", "NEW", "TRY", 10m, DateTimeOffset.UtcNow, CustomerName: "Ahmet Yılmaz");
        var job = new JobSummaryView(Guid.NewGuid(), null, "ORDER_SYNC", "SUCCEEDED", 1, 3, DateTimeOffset.UtcNow, null, null, "c", DateTimeOffset.UtcNow, null, null);
        var result = ServiceResult<JobDetailView>.Ok(new JobDetailView(job, [], order, RelatedOrders: [order]));

        foreach (var role in WorkingRoles) Assert.Same(result, PersonalDataVisibility.ForRole(result, role));

        var masked = PersonalDataVisibility.ForRole(result, "READONLY").Value!;
        Assert.Equal("A*** Y***", masked.Order!.CustomerName);
        Assert.Equal("A*** Y***", Assert.Single(masked.RelatedOrders!).CustomerName);
        Assert.Same(job, masked.Job);
    }

    [Fact]
    public void The_catalogue_export_with_cost_prices_is_closed_to_readonly()
    {
        var roles = RoleAuthorizationMiddleware.RolesFor("GET", "/api/v1/products/transfer/export.xlsx");
        Assert.NotNull(roles);
        Assert.DoesNotContain("READONLY", roles!);
        Assert.Contains("ACCOUNTING", roles!);
        Assert.Contains("OPERATIONS", roles!);
        // Its summary (counts only) stays open to every signed-in role.
        Assert.Null(RoleAuthorizationMiddleware.RolesFor("GET", "/api/v1/products/transfer/summary"));
    }

    // Review of SEC-009: the free-text return line note and the authors of question messages.
    [Fact]
    public void A_return_line_note_and_a_question_author_that_may_name_the_buyer_are_masked_for_readonly()
    {
        var line = new ReturnLineView(Guid.NewGuid(), "L1", Guid.NewGuid(), "SKU", null, "Gömlek", 1m, 0m, 1m, 10m, null, true, MarketplaceNote: "Ahmet Bey aradı, 0532 123 45 67");
        var empty = line with { Id = Guid.NewGuid(), MarketplaceNote = null };
        var detail = ServiceResult<ReturnDetailView>.Ok(new ReturnDetailView(Guid.NewGuid(), "C1", "1001", "OPEN", "Created", null, null, null, [], 1, CustomerName: "Ahmet Yılmaz", Lines: [line, empty]));
        foreach (var role in WorkingRoles) Assert.Same(detail, PersonalDataVisibility.ForRole(detail, role));
        var lines = PersonalDataVisibility.ForRole(detail, "READONLY").Value!.Lines!;
        Assert.Equal("***", lines[0].MarketplaceNote);
        Assert.Null(lines[1].MarketplaceNote);
        Assert.Equal(line with { MarketplaceNote = "***" }, lines[0]);

        RemoteQuestionConversation[] messages = [new("Customer", "Beden?", null), new("Merchant", "M beden.", null), new("Müşteri", "Teşekkürler", null), new("Ahmet Yılmaz", "Ek soru", null)];
        var question = new MarketplaceQuestionView(Guid.NewGuid(), Guid.NewGuid(), "HEPSIBURADA", "Mağaza", "Q1", "PRODUCT", "WAITING", "Beden?", null, null, null, null, null,
            "Ahmet Yılmaz", null, messages, null, null, null, DateTimeOffset.UtcNow, 1);
        foreach (var role in WorkingRoles) Assert.Same(question, PersonalDataVisibility.ForRole(question, role));
        var masked = PersonalDataVisibility.ForRole(question, "READONLY")!.Conversations;
        Assert.Equal(["Customer", "Merchant", "Müşteri", "A*** Y***"], masked.Select(message => message.Author));
        // The texts are the question itself (QuestionText), which READONLY reads.
        Assert.Equal(messages.Select(message => message.Text), masked.Select(message => message.Text));
    }

    [Fact]
    public void The_return_page_matcher_does_not_search_the_buyer_for_readonly()
    {
        var lineId = Guid.NewGuid();
        var view = new ReturnListView(Guid.NewGuid(), "C-77", "ORD-1", "OPEN", "Created", "Beden küçük", null, 1, CustomerName: "Şükrü Çağlayan",
            Lines: [new OrderLineView(lineId, "SKU-9", "8680001", "Kırmızı Kazak", 1, 0, 1, 1, 1, 10m, 20m, "Delivered")]);
        foreach (var term in new[] { "şükrü", "ÇAĞLAYAN" })
        {
            Assert.True(MarketplaceHub.Infrastructure.Persistence.ReturnQueryService.MatchesReturnSearch(view, [lineId], term));
            Assert.False(MarketplaceHub.Infrastructure.Persistence.ReturnQueryService.MatchesReturnSearch(view, [lineId], term, personal: false));
        }
        foreach (var term in new[] { "ORD-1", "C-77", "küçük", "SKU-9", "8680001", "kazak" })
            Assert.True(MarketplaceHub.Infrastructure.Persistence.ReturnQueryService.MatchesReturnSearch(view, [lineId], term, personal: false));
    }

    // "Fatura Alıcısı" (18 Dec 2026): READONLY sees the buyer kind, the places and the invoice type, never the name or number.
    [Fact]
    public void ReadOnly_gets_the_invoice_recipient_without_name_number_or_street()
    {
        var recipient = new InvoiceRecipientSummaryView(new(OrderBuyerTypeView.Corporate, "Vergi numarası var"), "PERSON", "Ahmet", "Esnaf", null, "TCKN", "10000000146", "Kadıköy",
            "Örnek Mah. No:1", "Örnek", "İstanbul", "34000", "TR", "TEMELFATURA", "REGISTERED", "AHMET ESNAF", null);

        var masked = PersonalDataVisibility.MaskRecipient(recipient)!;

        Assert.Equal(("A***", "E***", "***", "***", "***", "A*** E***"), (masked.FirstName, masked.Surname, masked.IdentityNumber, masked.AddressLine, masked.PostalCode, masked.TaxpayerTitle));
        Assert.Equal((recipient.BuyerType, "Kadıköy", "Örnek", "İstanbul", "TEMELFATURA", "REGISTERED"), (masked.BuyerType, masked.TaxOffice, masked.District, masked.City, masked.InvoiceType, masked.TaxpayerStatus));
        Assert.Null(PersonalDataVisibility.MaskRecipient(null));
    }
}
