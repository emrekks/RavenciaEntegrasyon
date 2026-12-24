using System.Text.Json;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Fatura Alıcısı" and the preview's invoice draft (owner, 18 Dec 2026): the recipient and every figure come from the code
// that writes the E-Faturam request, never from a second copy of its rules.
public sealed class InvoiceRecipientSummaryTests
{
    private const string Placeholder = TrendyolEFaturamCanonicalPayload.ConsumerPlaceholderIdentity;
    private const string PersonCustomer = """{"customerFirstName":"Zeynep","customerLastName":"Kaya","customerEmail":"zeynep@example.test"}""";
    private const string PersonAddress = """{"firstName":"Zeynep","lastName":"Kaya","fullAddress":"Bağdat Cad.  No:214 D:6","district":"Kadıköy","city":"İstanbul","postalCode":"34740"}""";
    private const string CompanyAddress = $$"""{"company":"Örnek Tekstil A.Ş.","taxNumber":"{{HepsiburadaCorporateBuyerTests.Vkn}}","taxOffice":"Kadıköy","fullAddress":"Kozyatağı Mah. No:5","district":"Kadıköy","city":"İstanbul"}""";

    private static readonly EfaturamInvoiceLine[][] DraftLineSets =
    [
        [
            TrendyolEFaturamInvoicePayload.Line("Kazak", "C62", 1m, 749.90m, 749.90m, 124.98m, 20m, 0m),
            TrendyolEFaturamInvoicePayload.Line("Atkı", "C62", 3m, 166.67m, 450.00m, 75.00m, 20m, 50.00m),
            TrendyolEFaturamInvoicePayload.Line("Kitap", "C62", 2m, 55m, 110m, 10m, 10m, 0m)
        ],
        [
            TrendyolEFaturamInvoicePayload.Line("Kitap", "C62", 2m, 42.50m, 85.00m, 0m, 0m, 0m),
            TrendyolEFaturamInvoicePayload.Line("Kalem", "C62", 1m, 30m, 30.00m, 5.00m, 20m, 0m)
        ],
        [
            TrendyolEFaturamInvoicePayload.Line("Tişört", "C62", 3m, 33.33m, 99.99m, 16.67m, 20m, 0.01m),
            TrendyolEFaturamInvoicePayload.Line("Rozet", "C62", 1m, 0.05m, 0.05m, 0.01m, 20m, 0m),
            TrendyolEFaturamInvoicePayload.Line("Çorap", "C62", 7m, 4.76m, 33.33m, 5.56m, 20m, 3.33m)
        ]
    ];

    [Fact]
    public void A_person_on_an_e_archive_is_named_apart_under_the_consumer_identity()
    {
        var reading = TrendyolEFaturamRecipientReader.ReadRecipient(PersonCustomer, PersonAddress, "EARSIVFATURA")!;

        Assert.True(reading.IsPerson);
        Assert.False(reading.IsCorporate);
        Assert.Null(reading.StopCode);
        Assert.Equal((Placeholder, "Zeynep", "Kaya", "İstanbul", "Kadıköy", "Bağdat Cad. No:214 D:6", "34740"),
            (reading.Recipient.TaxId, reading.Recipient.Name, reading.Recipient.Surname, reading.Recipient.City, reading.Recipient.District, reading.Recipient.Address, reading.Recipient.PostalCode));

        var summary = InvoiceRecipientSummaries.Build(null, PersonCustomer, PersonAddress, "TRENDYOL", Application.EInvoiceRecipientDecision.WithoutLookup("EARSIVFATURA"));
        Assert.Equal(("PERSON", "Zeynep", "Kaya", (string?)null, "CONSUMER", Placeholder, "EARSIVFATURA", "NOT_REQUIRED", (string?)null),
            (summary.PartyKind, summary.FirstName, summary.Surname, summary.CompanyTitle, summary.IdentityKind, summary.IdentityNumber, summary.InvoiceType, summary.TaxpayerStatus, summary.StopCode));
        Assert.Equal(Application.OrderBuyerTypeView.Individual, summary.BuyerType.Kind);
    }

    [Fact]
    public void A_company_carries_its_title_vkn_and_tax_office_and_waits_for_the_lookup_when_none_is_at_hand()
    {
        var reading = TrendyolEFaturamRecipientReader.ReadRecipient("{}", CompanyAddress, "TEMELFATURA")!;
        Assert.False(reading.IsPerson);
        Assert.Equal(("Örnek Tekstil A.Ş.", (string?)null, HepsiburadaCorporateBuyerTests.Vkn, "Kadıköy"), (reading.Recipient.Name, reading.Recipient.Surname, reading.Recipient.TaxId, reading.Recipient.TaxOffice));

        // No lookup answer: the type is left open, never guessed.
        var open = InvoiceRecipientSummaries.Build(null, "{}", CompanyAddress, "TRENDYOL",
            EInvoiceRecipientResolver.ResolveWithoutAsking("TRENDYOL", "{}", CompanyAddress, _ => null));
        Assert.Equal(("COMPANY", "Örnek Tekstil A.Ş.", "VKN", (string?)null, (string?)null, (string?)null), (open.PartyKind, open.CompanyTitle, open.IdentityKind, open.InvoiceType, open.TaxpayerStatus, open.StopCode));
        Assert.Equal(Application.OrderBuyerTypeView.Corporate, open.BuyerType.Kind);

        // The answer a lookup left decides it as the preview would.
        var registered = new Application.EInvoiceTaxpayerLookup(Application.EInvoiceTaxpayerState.Registered, "ÖRNEK TEKSTİL", [new("urn:mail:defaultpk@example.test", "PK")]);
        var decided = InvoiceRecipientSummaries.Build(null, "{}", CompanyAddress, "TRENDYOL",
            EInvoiceRecipientResolver.ResolveWithoutAsking("TRENDYOL", "{}", CompanyAddress, taxId => taxId == HepsiburadaCorporateBuyerTests.Vkn ? registered : null));
        Assert.Equal(("TEMELFATURA", "REGISTERED", "ÖRNEK TEKSTİL", (string?)null), (decided.InvoiceType, decided.TaxpayerStatus, decided.TaxpayerTitle, decided.StopCode));
    }

    [Fact]
    public void A_corporate_buyer_without_a_tax_number_stops_with_the_previews_code()
    {
        const string address = """{"companyName":"Numarasız Ltd","fullAddress":"Örnek Sk. No:1","district":"Çankaya","city":"Ankara"}""";
        var summary = InvoiceRecipientSummaries.Build(null, "{}", address, "SHOPIFY", null);

        Assert.Equal(Application.OrderBuyerTypeView.CorporateTaxIdMissing, summary.BuyerType.Kind);
        Assert.Equal(InvoiceRecipientSummaries.CorporateTaxIdRequiredCode, summary.StopCode);
        Assert.Equal(("COMPANY", "Numarasız Ltd", (string?)null), (summary.PartyKind, summary.CompanyTitle, summary.IdentityKind));
    }

    [Fact]
    public void A_sole_proprietor_under_a_tckn_is_a_person_and_a_single_name_stops_the_invoice()
    {
        const string twoNames = $$"""{"name":"Ahmet Esnaf","turkishIdentityNumber":"{{Placeholder}}","taxNumber":"{{HepsiburadaCorporateBuyerTests.SoleProprietorTaxNumber}}","taxOffice":"Kadıköy","address":"Örnek Mah. No:1","district":"Örnek","city":"İstanbul"}""";
        var person = TrendyolEFaturamRecipientReader.ReadRecipient("{}", twoNames, "EARSIVFATURA")!;
        Assert.Equal((true, true, "Ahmet", "Esnaf", HepsiburadaCorporateBuyerTests.SoleProprietorTaxNumber, (string?)null),
            (person.IsCorporate, person.IsPerson, person.Recipient.Name, person.Recipient.Surname, person.Recipient.TaxId, person.StopCode));
        var summary = InvoiceRecipientSummaries.Build(null, "{}", twoNames, "HEPSIBURADA", null);
        Assert.Equal(("PERSON", "TCKN", "Kadıköy"), (summary.PartyKind, summary.IdentityKind, summary.TaxOffice));

        var oneName = twoNames.Replace("Ahmet Esnaf", "Esnaf", StringComparison.Ordinal);
        Assert.Equal(TrendyolEFaturamRecipientReader.NameRequiredCode, TrendyolEFaturamRecipientReader.ReadRecipient("{}", oneName, "EARSIVFATURA")!.StopCode);
    }

    // L06-5: Shopify names the country in words and sends no code; a buyer abroad was written as Türkiye.
    [Theory]
    [InlineData("", "TR", null)]
    [InlineData("\"country\":\"Turkey\",", "TR", null)]
    [InlineData("\"country\":\"Türkiye\",", "TR", null)]
    [InlineData("\"country\":\"Germany\",\"countryCode\":\"DE\",", "DE", null)]
    [InlineData("\"country\":\"Germany\",", "", TrendyolEFaturamRecipientReader.CountryUnknownCode)]
    public void A_country_the_address_names_is_never_written_as_Turkey(string country, string code, string? stop)
    {
        var address = $$"""{ {{country}}"firstName":"Zeynep","lastName":"Kaya","fullAddress":"Örnek Cad. No:1","district":"Örnek","city":"Örnek"}""";
        var reading = TrendyolEFaturamRecipientReader.ReadRecipient("{}", address, "EARSIVFATURA")!;
        Assert.Equal((code, stop), (reading.Recipient.CountryCode, reading.StopCode));
        // The draft's own check and the decision before any lookup say the same.
        Assert.Equal(stop, InvoiceDeliveryPolicies.RecipientIdentityRefusal("EARSIVFATURA", "{}", address)?.Code);
        Assert.Equal(stop, EInvoiceRecipientResolver.ResolveWithoutAsking("SHOPIFY", "{}", address, _ => null)!.Refusal?.Code);
    }

    [Theory]
    [InlineData("EFATURAM_RECIPIENT_COUNTRY_UNKNOWN", "EFATURAM_RECIPIENT_COUNTRY_UNKNOWN")]
    [InlineData("EFATURAM_RECIPIENT_CITY_REQUIRED", "EFATURAM_FISCAL_PAYLOAD_INVALID")]
    public void The_country_stop_keeps_its_own_code_on_the_invoice(string thrown, string code) =>
        Assert.Equal(code, MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.TrendyolEFaturamHttpClient.PayloadRefusal(new ArgumentException(thrown)).Code);

    [Fact]
    public void A_missing_city_is_the_requests_own_stop()
    {
        const string address = """{"firstName":"Zeynep","lastName":"Kaya","fullAddress":"Bağdat Cad. No:214","district":"Kadıköy"}""";
        Assert.Equal(EfaturamRecipientNormalizer.CityRequiredCode, TrendyolEFaturamRecipientReader.ReadRecipient(PersonCustomer, address, "EARSIVFATURA")!.StopCode);
    }

    // The draft's figures are the request's: every line and total of TrendyolEFaturamInvoicePayload.Create, in lira: two VAT
    // rates with a discount; a 0% VAT line beside a 20% one; VAT-included amounts whose kuruş round oddly (thirds, a 1-kuruş VAT).
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void The_draft_figures_equal_the_request_line_by_line_and_in_total(int set)
    {
        var lines = DraftLineSets[set];
        var recipient = new EfaturamRecipient(Placeholder, "TR", "İstanbul", "Kadıköy", "Bağdat Cad. No:214", null, null, null, "Zeynep", "Kaya", null);
        using var payload = JsonDocument.Parse(TrendyolEFaturamInvoicePayload.Create(new(1, 2, null),
            new("ref", "EARSIVFATURA", "TRY", "YALNIZ", "10400000012", new DateOnly(2026, 10, 13), new DateTimeOffset(2026, 10, 20, 6, 30, 0, TimeSpan.Zero), recipient, lines)));
        var figures = TrendyolEFaturamInvoicePayload.Figures(lines);
        static decimal Lira(JsonElement parent, string name) => parent.GetProperty(name).GetDecimal() / 100m;

        var sent = payload.RootElement.GetProperty("invoiceLines").EnumerateArray().ToArray();
        Assert.Equal(sent.Length, figures.Lines.Count);
        foreach (var (line, figure) in sent.Zip(figures.Lines))
        {
            Assert.Equal(Lira(line, "unitPriceAmount"), figure.UnitPriceAmount);
            Assert.Equal(Lira(line, "totalAmount"), figure.TotalAmount);
            Assert.Equal(Lira(line, "totalDiscountAmount"), figure.DiscountAmount);
            Assert.Equal(Lira(line, "taxableAmount"), figure.TaxableAmount);
            Assert.Equal(Lira(line, "taxAmount"), figure.TaxAmount);
            Assert.Equal(line.GetProperty("taxPercent").GetDecimal(), figure.TaxPercent);
        }
        var total = payload.RootElement.GetProperty("invoiceTotal");
        Assert.Equal((Lira(total, "lineExtensionAmount"), Lira(total, "allowanceTotalAmount"), Lira(total, "taxExclusiveAmount"), Lira(total, "taxInclusiveAmount"), Lira(total, "payableAmount")),
            (figures.LineExtensionAmount, figures.AllowanceTotalAmount, figures.TaxExclusiveAmount, figures.TaxInclusiveAmount, figures.PayableAmount));
        var tax = payload.RootElement.GetProperty("totalTax");
        Assert.Equal(Lira(tax, "totalTaxAmount"), figures.TaxTotal);
        Assert.Equal(tax.GetProperty("subTotalTaxes").EnumerateArray().Select(row => (row.GetProperty("percent").GetDecimal(), Lira(row, "taxableAmount"), Lira(row, "taxAmount"))).ToArray(),
            figures.Taxes.Select(row => (row.Percent, row.TaxableAmount, row.TaxAmount)).ToArray());
        Assert.Equal(DraftLineSets[set].Select(line => line.VatRate).Distinct().Count(), figures.Taxes.Count);
    }

    // An issued invoice shows the receiver its draft froze ("Faturadaki Alıcı"), never the order as it is now (review, 18 Dec 2026).
    [Fact]
    public void An_issued_invoice_shows_the_frozen_receiver_and_nothing_when_it_cannot_be_read()
    {
        var frozen = JsonSerializer.Serialize(new { OrderNumber = "1", CustomerSnapshotJson = "{}", InvoiceAddressSnapshotJson = CompanyAddress });

        var issued = InvoiceRecipientSummaries.BuildIssued(frozen, "TEMELFATURA", "TRENDYOL", PersonCustomer, PersonAddress)!;

        Assert.True(issued.FromIssuedInvoice);
        Assert.Equal(("COMPANY", "Örnek Tekstil A.Ş.", "VKN", "TEMELFATURA"), (issued.PartyKind, issued.CompanyTitle, issued.IdentityKind, issued.InvoiceType));
        Assert.Null(InvoiceRecipientSummaries.BuildIssued(null, "TEMELFATURA", "TRENDYOL", PersonCustomer, PersonAddress));
        Assert.Null(InvoiceRecipientSummaries.BuildIssued("not json", "TEMELFATURA", "TRENDYOL", PersonCustomer, PersonAddress));
        Assert.False(InvoiceRecipientSummaries.Build(null, PersonCustomer, PersonAddress, "TRENDYOL", null).FromIssuedInvoice);
    }
}
