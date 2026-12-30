using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 16 Nov 2026: Hepsiburada order 4470000001 belonged to a company (the seller panel showed Kurumsal Müşteri, a company
// name, a VKN and a tax office) and was issued an e-Archive to 11111111111, because the placeholder identity was read as
// "the marketplace says individual". Hepsiburada names no buyer kind; beside its identity field the tax number and tax
// office decide, and anything unclear waits for the owner. Every value here is synthetic.
public sealed class HepsiburadaCorporateBuyerTests
{
    // A made-up VKN with valid check digits (never a real one).
    internal const string Vkn = "9876543217";
    private const string Placeholder = "11111111111";
    private const string Individual = OrderBuyerTypeView.Individual;
    private const string Corporate = OrderBuyerTypeView.Corporate;
    // A tax detail was sent but cannot be used: never labelled "Vergi No Yok" (18 Dec 2026).
    private const string Waits = OrderBuyerTypeView.CorporateTaxIdUnclear;
    // The well-known synthetic TCKN (valid check digits, FixturePersonalDataTests), here a sole proprietor's tax number.
    internal const string SoleProprietorTaxNumber = "10000000146";

    // The order detail's shape, exactly the keys order 4470000001 holds on live (16 Nov 2026), with synthetic values.
    internal const string CorporateCustomer = """{"customerId":"c-synthetic","marketplaceInvoiceStatus":"NOT_INVOICED","name":"Hesap Sahibi Örnek"}""";
    internal const string CorporateInvoiceAddress = $$"""
        {"address":"Örnek Mah. Deneme Sk. No:1","addressId":"a-synthetic","alternatePhoneNumber":"","city":"İstanbul","countryCode":"TR",
         "directions":null,"district":"Örnek","email":"fatura@example.test","name":"ÖRNEK TİCARET LİMİTED ŞİRKETİ","phoneNumber":"",
         "postalCode":"34000","taxNumber":"{{Vkn}}","taxOffice":"ÖRNEKVD","town":"Kadıköy","turkishIdentityNumber":"{{Placeholder}}"}
        """;

    [Fact]
    public void The_synthetic_tax_number_is_a_valid_vkn() => Assert.True(TurkishTaxIdentity.IsValidVkn(Vkn));

    // Every shape the 37 live Hepsiburada orders had (16 Nov 2026), and the shapes the rule must still decide.
    [Theory]
    // Live, 34 orders: the placeholder, an empty tax number, no tax office.
    [InlineData($$"""{"name":"Ayşe Yılmaz","turkishIdentityNumber":"{{Placeholder}}","taxNumber":"","taxOffice":null}""", Individual, false, Placeholder)]
    // Live, 1 order: the placeholder alone.
    [InlineData($$"""{"name":"Ayşe Yılmaz","turkishIdentityNumber":"{{Placeholder}}"}""", Individual, false, Placeholder)]
    // The package list's documented individual sample: a "company name" that is the person, the placeholder, no tax number.
    [InlineData($$"""{"companyName":"Test User","identityNo":"{{Placeholder}}","taxNumber":"","taxOffice":null}""", Individual, false, Placeholder)]
    // Live, 2 orders: the placeholder next to a valid VKN and a tax office: a company.
    [InlineData($$"""{"name":"Örnek Ltd","turkishIdentityNumber":"{{Placeholder}}","taxNumber":"{{Vkn}}","taxOffice":"Kadıköy"}""", Corporate, false, Vkn)]
    [InlineData($$"""{"companyName":"Örnek Ltd","identityNo":"{{Placeholder}}","taxNumber":"{{Vkn}}","taxOffice":"Kadıköy"}""", Corporate, false, Vkn)]
    // Unclear: a VKN without a tax office.
    [InlineData($$"""{"name":"Örnek Ltd","turkishIdentityNumber":"{{Placeholder}}","taxNumber":"{{Vkn}}","taxOffice":""}""", Waits, true, null)]
    // Unclear: a tax office without a tax number.
    [InlineData($$"""{"name":"Örnek Ltd","turkishIdentityNumber":"{{Placeholder}}","taxNumber":"","taxOffice":"Kadıköy"}""", Waits, true, null)]
    // Unclear: a ten-digit number whose check digit fails.
    [InlineData($$"""{"name":"Örnek Ltd","turkishIdentityNumber":"{{Placeholder}}","taxNumber":"9876543210","taxOffice":"Kadıköy"}""", Waits, true, null)]
    // Live, 18 Dec 2026 (order 4400000001, seller panel "Kurumsal Müşteri"): the placeholder next to a valid 11-digit tax
    // number (a sole proprietor's TCKN) and a tax office: a company, its invoice goes to that number.
    [InlineData($$"""{"name":"Ahmet Esnaf","turkishIdentityNumber":"{{Placeholder}}","taxNumber":"{{SoleProprietorTaxNumber}}","taxOffice":"Kadıköy"}""", Corporate, false, SoleProprietorTaxNumber)]
    // Unclear: the same 11-digit tax number without a tax office.
    [InlineData($$"""{"name":"Ahmet Esnaf","turkishIdentityNumber":"{{Placeholder}}","taxNumber":"{{SoleProprietorTaxNumber}}","taxOffice":""}""", Waits, true, null)]
    // Unclear: an 11-digit number whose check digits fail, with a tax office.
    [InlineData($$"""{"name":"Ahmet Esnaf","turkishIdentityNumber":"{{Placeholder}}","taxNumber":"10000000147","taxOffice":"Kadıköy"}""", Waits, true, null)]
    // Unclear: a real personal identity number next to a tax number.
    [InlineData($$"""{"name":"Örnek Ltd","turkishIdentityNumber":"10000000146","taxNumber":"{{Vkn}}","taxOffice":"Kadıköy"}""", Waits, true, null)]
    // A real personal identity number without tax details: the person (unchanged).
    [InlineData("""{"name":"Ayşe Yılmaz","turkishIdentityNumber":"10000000146","taxNumber":"","taxOffice":null}""", Individual, false, Placeholder)]
    public void The_buyer_kind_follows_the_tax_details_beside_the_identity(string invoiceAddress, string kind, bool waits, string? eArchiveTaxId)
    {
        const string customer = """{"customerId":"c1","marketplaceInvoiceStatus":"NOT_INVOICED","name":"Hesap Sahibi"}""";

        Assert.Equal(kind, TrendyolEFaturamCanonicalPayload.ResolveBuyerType(customer, invoiceAddress).Kind);
        Assert.Equal(kind, OrderBuyerTypes.Resolve(customer, invoiceAddress));
        Assert.Equal(waits, TrendyolEFaturamCanonicalPayload.IsRecipientKindAmbiguous(customer, invoiceAddress));
        var (taxId, isCorporate) = TrendyolEFaturamCanonicalPayload.ResolveRecipientTaxIdentity(customer, invoiceAddress, "EARSIVFATURA");
        // An unclear buyer is never the consumer e-Archive: it counts as corporate and is refused before issue.
        Assert.Equal(kind != Individual, isCorporate);
        if (eArchiveTaxId is not null) Assert.Equal(eArchiveTaxId, taxId);
        else Assert.NotEqual(Placeholder, taxId);
        // The taxpayer lookup is asked for every buyer that is not an individual.
        Assert.Equal(kind != Individual, TrendyolEFaturamCanonicalPayload.ExplicitBuyerKind(customer, invoiceAddress) ?? isCorporate);
        Assert.False(TrendyolEFaturamCanonicalPayload.SendsPlaceholderToCorporateTaxNumber(customer, invoiceAddress, "EARSIVFATURA"));
    }

    [Fact]
    public void Order_4470000001_shape_is_a_corporate_buyer_and_its_invoice_goes_to_the_company()
    {
        var buyer = TrendyolEFaturamCanonicalPayload.ResolveBuyerType(CorporateCustomer, CorporateInvoiceAddress);
        Assert.Equal(new OrderBuyerTypeView(Corporate, "Vergi numarası var"), buyer);
        Assert.Equal(Corporate, OrderBuyerTypes.Resolve(CorporateCustomer, CorporateInvoiceAddress));
        // The stored Individual of an order not re-labelled yet is shown as stored (the migration clears it for the backfill).
        Assert.Equal(Individual, OrderBuyerTypes.Label(Individual, CorporateCustomer, CorporateInvoiceAddress).Kind);
        Assert.Equal(Corporate, OrderBuyerTypes.Label(null, CorporateCustomer, CorporateInvoiceAddress).Kind);

        // The preview's recipient (InvoiceWorkspaceWorkflow) and the payload agree: the company, its VKN.
        Assert.True(TrendyolEFaturamCanonicalPayload.IsCorporateRecipient(CorporateCustomer, CorporateInvoiceAddress, Vkn));
        Assert.Equal((Vkn, true), TrendyolEFaturamCanonicalPayload.ResolveRecipientTaxIdentity(CorporateCustomer, CorporateInvoiceAddress, "EARSIVFATURA"));
        Assert.Equal((Vkn, true), TrendyolEFaturamCanonicalPayload.ResolveRecipientTaxIdentity(CorporateCustomer, CorporateInvoiceAddress, "TEMELFATURA"));
        Assert.Equal("ÖRNEK TİCARET LİMİTED ŞİRKETİ", TrendyolEFaturamCanonicalPayload.ResolveRecipientName(CorporateCustomer, CorporateInvoiceAddress, "EARSIVFATURA"));
        Assert.True(TrendyolEFaturamCanonicalPayload.ExplicitBuyerKind(CorporateCustomer, CorporateInvoiceAddress));
        Assert.Null(InvoiceDeliveryPolicies.RecipientIdentityRefusal("EARSIVFATURA", CorporateCustomer, CorporateInvoiceAddress));
        Assert.True(InvoiceDeliveryPolicies.RecipientTaxIdentityIsValid("EARSIVFATURA", CorporateCustomer, CorporateInvoiceAddress));

        using var payload = JsonDocument.Parse(TrendyolEFaturamCanonicalPayload.Create(new(1, 2, null), Canonical("EARSIVFATURA", CorporateCustomer, CorporateInvoiceAddress)));
        var recipient = payload.RootElement.GetProperty("recipientInfo");
        Assert.Equal(Vkn, recipient.GetProperty("taxId").GetString());
        Assert.Equal("ÖRNEK TİCARET LİMİTED ŞİRKETİ", recipient.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Order_4470000001_shape_asks_the_taxpayer_lookup_with_its_vkn()
    {
        var registered = new LookupOnlyProvider(new(EInvoiceTaxpayerState.Registered, "ÖRNEK TİCARET", [new("urn:mail:defaultpk@example.test", "PK")]));
        var eInvoice = await Resolve(registered, "HEPSIBURADA", CorporateCustomer, CorporateInvoiceAddress);
        Assert.Equal(Vkn, Assert.Single(registered.TaxIds));
        Assert.Equal(("TEMELFATURA", "urn:mail:defaultpk@example.test"), (eInvoice.InvoiceType, eInvoice.TargetAlias));
        Assert.Null(eInvoice.Refusal);

        var notRegistered = await Resolve(new LookupOnlyProvider(EInvoiceTaxpayerLookup.NotRegistered()), "HEPSIBURADA", CorporateCustomer, CorporateInvoiceAddress);
        Assert.Equal("EARSIVFATURA", notRegistered.InvoiceType);
        Assert.Null(notRegistered.Refusal);

        // A failed lookup stops the invoice (owner's rule: the type is automatic, a lookup failure stops).
        var unknown = await Resolve(null, "HEPSIBURADA", CorporateCustomer, CorporateInvoiceAddress);
        Assert.Equal(InvoiceIssuePolicy.EInvoiceRecipientReviewCode, unknown.Refusal?.Code);
    }

    // 18 Dec 2026, order 4400000001: Hepsiburada's seller panel showed "Kurumsal Müşteri" with a tax number and a tax office
    // under Fatura Bilgileri, the panel showed "Kurumsal · Vergi No Yok". The mapper had read both fields (live, read-only:
    // the stored invoice snapshot holds an 11-digit taxNumber that is a valid TCKN, a taxOffice and the placeholder
    // turkishIdentityNumber, the same key set as below); the buyer rule took the 11-digit number for an unclear one. The
    // order detail and the paid-order list, mapped as they come, give a corporate buyer whose invoice goes to that number.
    [Fact]
    public async Task Order_4400000001_shape_a_sole_proprietor_with_a_tckn_tax_number_is_corporate_on_both_reads()
    {
        const string invoice = $$"""
            "invoice": { "turkishIdentityNumber": "{{Placeholder}}", "taxNumber": "{{SoleProprietorTaxNumber}}", "taxOffice": "ÖRNEKVD",
              "address": { "addressId": "a-synthetic", "address": "Örnek Mah. Deneme Sk. No:1", "name": "Ahmet Esnaf", "email": "fatura@example.test",
                "countryCode": "TR", "phoneNumber": "", "alternatePhoneNumber": "", "district": "Örnek", "city": "İstanbul", "town": "Kadıköy",
                "postalCode": "34000", "directions": "" } }
            """;
        const string line = """
            "id": "00000000-0000-4000-8000-000000004401", "merchantSku": "SKU-FAKE-4401", "quantity": 1,
            "price": { "currency": "TRY", "amount": 100.0 }, "totalPrice": { "currency": "TRY", "amount": 100.0 }, "vatRate": 20, "status": "Open"
            """;
        using var detail = JsonDocument.Parse($$"""
            { "orderNumber": "4000004401", "orderDate": "2026-12-18T01:50:00", "status": "Open", "paymentStatus": "Paid",
              "customer": { "customerId": "c-synthetic", "name": "Hesap Sahibi" }, {{invoice}}, "items": [ { {{line}} } ] }
            """);
        using var paid = JsonDocument.Parse($$"""
            { "orderNumber": "4000004401", "orderDate": "2026-12-18T01:50:00", "customerName": "Hesap Sahibi", {{invoice}}, {{line}},
              "unitPrice": { "currency": "TRY", "amount": 100.0 } }
            """);

        foreach (var order in new[] { HepsiburadaJsonMapper.Order(detail.RootElement, "4000004401"), HepsiburadaJsonMapper.PaidOrderLine(paid.RootElement) })
        {
            var (customer, address) = (order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson);
            using (var snapshot = JsonDocument.Parse(address))
            {
                // Both tax fields reach the stored snapshot as Hepsiburada sent them.
                Assert.Equal(SoleProprietorTaxNumber, snapshot.RootElement.GetProperty("taxNumber").GetString());
                Assert.Equal("ÖRNEKVD", snapshot.RootElement.GetProperty("taxOffice").GetString());
            }
            Assert.Equal(new OrderBuyerTypeView(Corporate, "Vergi numarası var"), TrendyolEFaturamCanonicalPayload.ResolveBuyerType(customer, address));
            Assert.Equal(Corporate, OrderBuyerTypes.Resolve(customer, address));
            Assert.False(TrendyolEFaturamCanonicalPayload.IsRecipientKindAmbiguous(customer, address));
            Assert.Equal(SoleProprietorTaxNumber, TrendyolEFaturamCanonicalPayload.RecipientTaxId(customer, address));
            Assert.Equal((SoleProprietorTaxNumber, true), TrendyolEFaturamCanonicalPayload.ResolveRecipientTaxIdentity(customer, address, "EARSIVFATURA"));
            Assert.Equal((SoleProprietorTaxNumber, true), TrendyolEFaturamCanonicalPayload.ResolveRecipientTaxIdentity(customer, address, "TEMELFATURA"));
            Assert.Null(InvoiceDeliveryPolicies.RecipientIdentityRefusal("EARSIVFATURA", customer, address));
            Assert.True(InvoiceDeliveryPolicies.RecipientTaxIdentityIsValid("EARSIVFATURA", customer, address));

            // The taxpayer lookup is asked with that number and decides the document type; nothing is issued here.
            var registered = new LookupOnlyProvider(new(EInvoiceTaxpayerState.Registered, "AHMET ESNAF", [new("urn:mail:defaultpk@example.test", "PK")]));
            var eInvoice = await Resolve(registered, "HEPSIBURADA", customer, address);
            Assert.Equal(SoleProprietorTaxNumber, Assert.Single(registered.TaxIds));
            Assert.Equal(("TEMELFATURA", (InvoiceIssueRefusal?)null), (eInvoice.InvoiceType, eInvoice.Refusal));
            var eArchive = await Resolve(new LookupOnlyProvider(EInvoiceTaxpayerLookup.NotRegistered()), "HEPSIBURADA", customer, address);
            Assert.Equal(("EARSIVFATURA", (InvoiceIssueRefusal?)null), (eArchive.InvoiceType, eArchive.Refusal));

            using var payload = JsonDocument.Parse(TrendyolEFaturamCanonicalPayload.Create(new(1, 2, null), Canonical("EARSIVFATURA", customer, address)));
            var recipient = payload.RootElement.GetProperty("recipientInfo");
            Assert.Equal(SoleProprietorTaxNumber, recipient.GetProperty("taxId").GetString());
            Assert.Equal("ÖRNEKVD", recipient.GetProperty("taxOffice").GetString());
            // A TCKN recipient is a person in UBL: first name and surname apart, the preview showing the same name.
            Assert.Equal(("Ahmet", "Esnaf"), (recipient.GetProperty("name").GetString(), recipient.GetProperty("surname").GetString()));
            Assert.Equal("Ahmet Esnaf", TrendyolEFaturamCanonicalPayload.ResolveRecipientName(customer, address, "EARSIVFATURA"));
            Assert.Equal("Ahmet Esnaf", TrendyolEFaturamCanonicalPayload.ResolveRecipientName(customer, address, "TEMELFATURA"));
        }
    }

    // Trendyol's commercial orders with an 11-digit tax number (6 live, 18 Dec 2026, every one with firstName/lastName on
    // its invoice address): the person's own name parts, not the company field nor the full name in one piece.
    [Fact]
    public void A_trendyol_commercial_buyer_under_a_tckn_is_invoiced_as_a_person_and_a_vkn_company_keeps_its_name()
    {
        const string customer = """{"commercial":true,"customerFirstName":"Hesap","customerLastName":"Sahibi"}""";
        const string person = $$"""
            {"firstName":"Ahmet Can","lastName":"Esnaf","fullName":"Ahmet Can Esnaf","company":"Esnaf Ticaret","taxNumber":"{{SoleProprietorTaxNumber}}",
             "taxOffice":"Kadıköy","address1":"Örnek Cadde No:1","city":"İstanbul","district":"Kadıköy","countryCode":"TR"}
            """;
        Assert.Equal(new OrderBuyerTypeView(Corporate, "Pazaryeri kurumsal olarak işaretledi"), TrendyolEFaturamCanonicalPayload.ResolveBuyerType(customer, person));
        Assert.Equal("Ahmet Can Esnaf", TrendyolEFaturamCanonicalPayload.ResolveRecipientName(customer, person, "TEMELFATURA"));
        using (var payload = JsonDocument.Parse(TrendyolEFaturamCanonicalPayload.Create(new(1, 2, null), Canonical("EARSIVFATURA", customer, person))))
        {
            var recipient = payload.RootElement.GetProperty("recipientInfo");
            Assert.Equal((SoleProprietorTaxNumber, "Ahmet Can", "Esnaf"),
                (recipient.GetProperty("taxId").GetString(), recipient.GetProperty("name").GetString(), recipient.GetProperty("surname").GetString()));
        }

        // A company under a 10-digit VKN keeps the company name, with no surname.
        var company = person.Replace(SoleProprietorTaxNumber, Vkn, StringComparison.Ordinal);
        Assert.Equal("Esnaf Ticaret", TrendyolEFaturamCanonicalPayload.ResolveRecipientName(customer, company, "TEMELFATURA"));
        using var companyPayload = JsonDocument.Parse(TrendyolEFaturamCanonicalPayload.Create(new(1, 2, null), Canonical("EARSIVFATURA", customer, company)));
        var companyRecipient = companyPayload.RootElement.GetProperty("recipientInfo");
        Assert.Equal("Esnaf Ticaret", companyRecipient.GetProperty("name").GetString());
        Assert.False(companyRecipient.TryGetProperty("surname", out var surname) && surname.ValueKind == JsonValueKind.String);
    }

    // A corporate TCKN recipient whose name is one word has no surname to send: the invoice stops for the owner instead of
    // going out under one name; the preview shows no name either.
    [Fact]
    public void A_tckn_recipient_without_a_surname_stops_the_invoice()
    {
        const string customer = """{"customerId":"c-synthetic","name":"Hesap"}""";
        const string address = $$"""
            {"name":"Esnaf","address":"Örnek Mah. No:1","city":"İstanbul","district":"Kadıköy","countryCode":"TR",
             "turkishIdentityNumber":"{{Placeholder}}","taxNumber":"{{SoleProprietorTaxNumber}}","taxOffice":"ÖRNEKVD"}
            """;
        Assert.Equal(Corporate, TrendyolEFaturamCanonicalPayload.ResolveBuyerType(customer, address).Kind);
        Assert.Null(TrendyolEFaturamCanonicalPayload.ResolveRecipientName(customer, address, "EARSIVFATURA"));
        Assert.Equal("EFATURAM_RECIPIENT_NAME_REQUIRED",
            Assert.Throws<JsonException>(() => TrendyolEFaturamCanonicalPayload.Create(new(1, 2, null), Canonical("EARSIVFATURA", customer, address))).Message);
    }

    [Fact]
    public void A_sent_but_unusable_tax_number_is_labelled_unclear_never_missing()
    {
        // Hepsiburada's unclear tax details, and a corporate number whose check digits fail on any marketplace.
        var unclear = TrendyolEFaturamCanonicalPayload.ResolveBuyerType(CorporateCustomer, CorporateInvoiceAddress.Replace("\"taxOffice\":\"ÖRNEKVD\"", "\"taxOffice\":\"\"", StringComparison.Ordinal));
        Assert.Equal(OrderBuyerTypeView.CorporateTaxIdUnclear, unclear.Kind);
        var invalid = TrendyolEFaturamCanonicalPayload.ResolveBuyerType("""{"commercial":true}""", """{"company":"Firma","taxNumber":"1234567891"}""");
        Assert.Equal(new OrderBuyerTypeView(OrderBuyerTypeView.CorporateTaxIdUnclear, "Vergi numarası geçersiz — fatura kesilirken sorulacak"), invalid);
        // A corporate buyer with no tax number at all stays "missing".
        Assert.Equal(OrderBuyerTypeView.CorporateTaxIdMissing, TrendyolEFaturamCanonicalPayload.ResolveBuyerType("""{"commercial":true}""", """{"company":"Firma","taxNumber":""}""").Kind);
        // A stored kind the rule no longer gives keeps its own wording until the backfill recomputes it.
        Assert.Equal(new OrderBuyerTypeView(OrderBuyerTypeView.CorporateTaxIdUnclear, "Kurumsal olarak kayıtlı, vergi bilgileri belirsiz — fatura kesilirken sorulacak"),
            OrderBuyerTypes.Label(OrderBuyerTypeView.CorporateTaxIdUnclear, CorporateCustomer, CorporateInvoiceAddress));
    }

    [Fact]
    public async Task An_unclear_hepsiburada_buyer_is_refused_without_a_lookup()
    {
        var address = CorporateInvoiceAddress.Replace("\"taxOffice\":\"ÖRNEKVD\"", "\"taxOffice\":\"\"", StringComparison.Ordinal);
        Assert.NotEqual(CorporateInvoiceAddress, address);
        var provider = new LookupOnlyProvider(EInvoiceTaxpayerLookup.NotRegistered());

        var decision = await Resolve(provider, "HEPSIBURADA", CorporateCustomer, address);

        Assert.Empty(provider.TaxIds);
        Assert.Equal(InvoiceIssuePolicy.RecipientKindUnknown, decision.Refusal);
        Assert.Equal(InvoiceIssuePolicy.RecipientKindUnknown, InvoiceIssuePolicy.Refusal(decision.InvoiceType, "TRY", MicroExportRule.Classify("HEPSIBURADA", null, CorporateCustomer), decision));
        Assert.Equal(InvoiceIssuePolicy.RecipientKindUnknown, InvoiceDeliveryPolicies.RecipientIdentityRefusal("EARSIVFATURA", CorporateCustomer, address));
        Assert.Equal(InvoiceIssuePolicy.RecipientKindUnknownCode,
            Assert.Throws<JsonException>(() => TrendyolEFaturamCanonicalPayload.Create(new(1, 2, null), Canonical("EARSIVFATURA", CorporateCustomer, address))).Message);
        Assert.Contains("fatura kesilmedi", InvoiceIssuePolicy.DescribeValidationCode(InvoiceIssuePolicy.RecipientKindUnknownCode), StringComparison.Ordinal);
    }

    // Item 4, every marketplace: a company's valid VKN on the order and 11111111111 on the invoice is refused at the
    // preview and draft (the resolver), at the submit gates and at the payload itself. Here a marketplace that states an
    // individual buyer (customerType) while the invoice address carries a VKN.
    [Fact]
    public async Task A_vkn_on_the_order_never_goes_out_as_11111111111()
    {
        const string customer = """{"customerType":"Bireysel Müşteri"}""";
        const string address = $$"""{"address":"Örnek Cadde No:1","name":"Ayşe Örnek","city":"Konya","district":"Selçuklu","taxNumber":"{{Vkn}}"}""";

        Assert.True(TrendyolEFaturamCanonicalPayload.SendsPlaceholderToCorporateTaxNumber(customer, address, "EARSIVFATURA"));
        var decision = await Resolve(new LookupOnlyProvider(EInvoiceTaxpayerLookup.NotRegistered()), "SHOPIFY", customer, address);
        Assert.Equal(InvoiceIssuePolicy.RecipientPlaceholderForCorporate, decision.Refusal);
        Assert.Equal(InvoiceIssuePolicy.RecipientPlaceholderForCorporate, InvoiceIssuePolicy.Refusal("EARSIVFATURA", "TRY", MicroExportRule.Classify("HEPSIBURADA", null, customer), decision));
        Assert.Equal(InvoiceIssuePolicy.RecipientPlaceholderForCorporate, InvoiceDeliveryPolicies.RecipientIdentityRefusal("EARSIVFATURA", customer, address));
        Assert.Equal(InvoiceIssuePolicy.RecipientPlaceholderForCorporateCode,
            Assert.Throws<JsonException>(() => TrendyolEFaturamCanonicalPayload.Create(new(1, 2, null), Canonical("EARSIVFATURA", customer, address))).Message);

        // The guard does not touch an individual without a VKN, nor a TCKN.
        const string person = """{"address":"Örnek Cadde No:1","name":"Ayşe Örnek","city":"Konya","taxNumber":"10000000146"}""";
        Assert.False(TrendyolEFaturamCanonicalPayload.SendsPlaceholderToCorporateTaxNumber(customer, person, "EARSIVFATURA"));
        Assert.Null(InvoiceDeliveryPolicies.RecipientIdentityRefusal("EARSIVFATURA", customer, person));
    }

    // A company name next to an 11-digit number, no kind stated: looked up, yet the invoice counts the buyer as individual. A list
    // that does not hold them stops the invoice instead of sending it to 11111111111; the documented 404 answers as before.
    [Fact]
    public async Task A_buyer_the_list_does_not_hold_never_goes_out_as_11111111111()
    {
        const string customer = """{"name":"Deneme Alıcı"}""";
        const string address = $$"""{"address":"Örnek Cadde No:1","name":"Deneme Alıcı","company":"Örnek Ticaret","city":"Konya","district":"Selçuklu","identityNumber":"{{SoleProprietorTaxNumber}}"}""";
        Assert.Equal(Placeholder, TrendyolEFaturamCanonicalPayload.ResolveRecipientTaxIdentity(customer, address, "EARSIVFATURA").TaxId);

        var provider = new LookupOnlyProvider(EInvoiceTaxpayerLookup.NotOnTheList());
        var stopped = await Resolve(provider, "SHOPIFY", customer, address);
        Assert.Equal([SoleProprietorTaxNumber], provider.TaxIds);
        Assert.Equal((InvoiceIssuePolicy.EInvoiceRecipientReview, EInvoiceTaxpayerState.Unknown), (stopped.Refusal, stopped.TaxpayerState));
        Assert.Equal(stopped, EInvoiceRecipientResolver.ResolveWithoutAsking("SHOPIFY", customer, address, _ => EInvoiceTaxpayerLookup.NotOnTheList()));

        var notFound = await Resolve(new LookupOnlyProvider(EInvoiceTaxpayerLookup.NotRegistered()), "SHOPIFY", customer, address);
        Assert.Equal((null, "EARSIVFATURA", EInvoiceTaxpayerState.NotRegistered), (notFound.Refusal, notFound.InvoiceType, notFound.TaxpayerState));
    }

    // The buyer of 25 Dec 2026: the placeholder, a valid 11-digit tax number and a tax office are a corporate buyer, invoiced to the number.
    [Fact]
    public async Task A_corporate_buyer_the_list_does_not_hold_is_an_e_archive_to_their_own_number()
    {
        const string address = $$"""
            {"name":"Ahmet Esnaf","address":"Örnek Mah. No:1","city":"İstanbul","district":"Kadıköy","countryCode":"TR",
             "turkishIdentityNumber":"{{Placeholder}}","taxNumber":"{{SoleProprietorTaxNumber}}","taxOffice":"ÖRNEKVD"}
            """;
        var decision = await Resolve(new LookupOnlyProvider(EInvoiceTaxpayerLookup.NotOnTheList()), "HEPSIBURADA", CorporateCustomer, address);
        Assert.Equal((null, "EARSIVFATURA", EInvoiceTaxpayerState.NotRegistered), (decision.Refusal, decision.InvoiceType, decision.TaxpayerState));
        Assert.Equal((SoleProprietorTaxNumber, true), TrendyolEFaturamCanonicalPayload.ResolveRecipientTaxIdentity(CorporateCustomer, address, decision.InvoiceType));
    }

    // The platform administrator looking at the firm's panel (SupportView): its E-Faturam account is not used, the buyer's kind stays unknown.
    [Fact]
    public async Task In_a_look_at_the_firm_the_provider_is_not_asked()
    {
        const string address = $$"""{"address":"Örnek Cadde No:1","name":"Deneme Alıcı","company":"Örnek Ticaret","city":"Konya","district":"Selçuklu","identityNumber":"{{SoleProprietorTaxNumber}}"}""";
        var provider = new LookupOnlyProvider(EInvoiceTaxpayerLookup.NotRegistered());
        using (SupportView.Begin())
            Assert.Equal(EInvoiceTaxpayerState.Unknown, (await Resolve(provider, "SHOPIFY", "{}", address)).TaxpayerState);
        Assert.Empty(provider.TaxIds);
        await Resolve(provider, "SHOPIFY", "{}", address);
        Assert.NotEmpty(provider.TaxIds);
    }

    private static Task<EInvoiceRecipientDecision> Resolve(IInvoiceProviderPort? provider, string platform, string customer, string address) =>
        EInvoiceRecipientResolver.ResolveAsync(provider, new AdapterContext(Guid.NewGuid(), Guid.NewGuid(), "test", "test", DateTimeOffset.UtcNow.AddMinutes(1)),
            platform, customer, address, fresh: true, CancellationToken.None);

    private static string Canonical(string invoiceType, string customer, string address) => JsonSerializer.Serialize(new
    {
        Id = "invoice-synthetic",
        InvoiceType = invoiceType,
        Currency = "TRY",
        Note = "Satış faturası",
        IssuedAt = "2026-11-16T12:00:00+03:00",
        Order = new { OrderNumber = "1000000001", OrderedAt = "2026-11-11T12:38:27+03:00", CustomerSnapshotJson = customer, InvoiceAddressSnapshotJson = address },
        Package = new { CargoProviderExternalId = "HepsiJet", StatusOccurredAt = "2026-11-12T13:03:01+03:00" },
        Lines = new[] { new { DescriptionSnapshot = "Ürün", UnitSnapshot = "ADET", Quantity = 1, UnitPrice = 100, LineTotal = 120, VatAmount = 20, VatRate = 20, DiscountAmount = 0 } }
    });

}

// An invoice provider that only answers the taxpayer lookup (it never issues anything), and records what it was asked.
internal sealed class LookupOnlyProvider(EInvoiceTaxpayerLookup answer) : IInvoiceProviderPort
{
    public List<string> TaxIds { get; } = [];

    public Task<EInvoiceTaxpayerLookup> LookupTaxpayerAsync(AdapterContext context, string taxId, bool fresh, CancellationToken cancellationToken)
    {
        lock (TaxIds) TaxIds.Add(taxId);
        return Task.FromResult(answer);
    }

    public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => throw new NotSupportedException();
}
