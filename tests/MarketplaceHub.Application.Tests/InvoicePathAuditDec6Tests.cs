using System.Net;
using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.ErrorMapping;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The invoice path items of the 6 Dec 2026 audit (B14A-04, -05, -06) that need no database, and the payload shapes the
// review found never used on live (quantity > 1 with a unit price that does not divide, a discounted line, an e-Invoice),
// checked against the createEArchive / createOutgoingEInvoice request schema (Ravencia-API-Docs/efaturam-api-son.md
// :499-690 and :1333-1520).
public sealed class InvoicePathAuditDec6Tests
{
    private const string InsufficientCreditType = "https://api.trendyol.com/etransformation/gateway/insufficient-credit";

    // B14A-04: the documented insufficient-credit problem (efaturam-api-son.md:1047, :1924) is a definite refusal of the
    // creation request; read only from the provider's host or a bare path.
    [Theory]
    [InlineData(InsufficientCreditType, TrendyolEFaturamProblemDetails.InsufficientCreditReference)]
    [InlineData("/etransformation/gateway/insufficient-credit", TrendyolEFaturamProblemDetails.InsufficientCreditReference)]
    [InlineData("https://elsewhere.example.test/etransformation/gateway/insufficient-credit", null)]
    [InlineData("https://api.trendyol.com/etransformation/gateway/insufficient-credit-later", null)]
    public void OnlyTheProvidersOwnInsufficientCreditTypeIsKept(string type, string? expected) =>
        Assert.Equal(expected, TrendyolEFaturamProblemDetails.Normalize(type));

    // U-7: a 404 to the creation itself is no answer about the invoice.
    [Fact]
    public void A404ToTheCreationLeavesTheResultUnknown() =>
        Assert.True(InvoiceSubmissionOutcomePolicy.IsOutcomeUnknown(new(AdapterErrorClass.NotFound, "EFATURAM_RESOURCE_NOT_FOUND", "x", 404, null, null)));

    public static TheoryData<string, string?, AdapterErrorClass, string, bool> CreationConflicts => new()
    {
        // The one documented "not created" answer: a definite refusal, the owner sends it again after loading credit.
        { "insufficient-credit", ProblemBody(InsufficientCreditType, "Credit insufficient"), AdapterErrorClass.Validation, InvoiceSubmissionOutcomePolicy.InsufficientCreditCode, false },
        // The UUID is already taken: an invoice may exist under it. Stays unknown (read back by the UUID).
        { "invoice-cant-be-used", ProblemBody("https://api.trendyol.com/etransformation/invoice/invoice-cant-be-used", "Invoice uuid can not be used"), AdapterErrorClass.BusinessConflict, "EFATURAM_CONFLICT", true },
        { "invoice-id-already-exists", ProblemBody("https://api.trendyol.com/etransformation/gateway/invoice-id-already-exists", "Invoice Id Already Exists"), AdapterErrorClass.BusinessConflict, "EFATURAM_CONFLICT", true },
        // Documented 409s whose outcome the documentation does not state: they stay unknown.
        { "scenario-not-valid", ProblemBody("https://api.trendyol.com/etransformation/gateway/scenario-not-valid", "Scenario is not valid for given invoice type"), AdapterErrorClass.BusinessConflict, "EFATURAM_CONFLICT", true },
        { "invoice-could-not-be-saved", ProblemBody("https://api.trendyol.com/etransformation/gateway/invoice-could-not-be-saved", "Invoice Could Not Be Saved"), AdapterErrorClass.BusinessConflict, "EFATURAM_CONFLICT", true },
        // The same words from another host, or a 409 with no body, prove nothing.
        { "foreign host", ProblemBody("https://elsewhere.example.test/etransformation/gateway/insufficient-credit", "Credit insufficient"), AdapterErrorClass.BusinessConflict, "EFATURAM_CONFLICT", true },
        { "no body", null, AdapterErrorClass.BusinessConflict, "EFATURAM_CONFLICT", true }
    };

    [Theory]
    [MemberData(nameof(CreationConflicts))]
    public async Task OnlyTheDocumentedInsufficientCreditConflictIsADefiniteRefusalOfTheCreation(string name, string? body, AdapterErrorClass expectedClass, string expectedCode, bool outcomeUnknown)
    {
        var http = new CannedHttp(HttpStatusCode.Conflict, body ?? "", body is null ? "text/plain" : "application/problem+json");
        var options = Options.Create(new TrendyolEFaturamOptions());
        var client = new TrendyolEFaturamHttpClient(http, null!, new ConfigurationBuilder().Build(), options, new SafeRemoteDocumentDownloader(http, options), TimeProvider.System,
            NullLogger<TrendyolEFaturamHttpClient>.Instance, new TrendyolEFaturamTokenCache(TimeProvider.System), new TrendyolEFaturamTaxpayerCache(TimeProvider.System));

        var answer = await client.SendAuthorized(Account(), "fake-token", HttpMethod.Post, "api/invoice/documents/earchive", new StringContent("{}"), CancellationToken.None);
        var error = TrendyolEFaturamErrorMapper.ForSubmission(answer.Error!);

        Assert.Equal((expectedClass, expectedCode, 409), (error.Class, error.Code, error.HttpStatus));
        Assert.True(outcomeUnknown == InvoiceSubmissionOutcomePolicy.IsOutcomeUnknown(error), name);
        if (!outcomeUnknown)
        {
            // Stopped for the owner: never retried by the job, the reason in Turkish, the resend open in the workspace.
            Assert.Equal(JobCompletionKind.Blocked, JobExecutionResult.FromAdapterError(error).Kind);
            Assert.Contains("kontör", error.SafeMessage, StringComparison.Ordinal);
            Assert.Contains("reddetti", InvoiceProblemNoticePolicy.Reason(error.Code), StringComparison.Ordinal);
            Assert.True(InvoiceDeliveryPolicies.CanRetryPreProviderFailure(InvoiceStatus.Rejected, error.Code, null));
            // Not once the provider holds a reference.
            Assert.False(InvoiceDeliveryPolicies.CanRetryPreProviderFailure(InvoiceStatus.Rejected, error.Code, "remote-1"));
        }
    }

    // B14A-04 (after review): the docs do not say an insufficient-credit 409 created nothing, so its attempt counts as
    // possibly issued: it never lets a changed order be redrafted under a new UUID (ProviderRefusedEveryAttemptAsync) and
    // keeps the issue-date rule (B14A-06). Only a definite refusal of the request's content does not count.
    [Theory]
    [InlineData("FAILED", InvoiceSubmissionOutcomePolicy.InsufficientCreditCode, true)]
    [InlineData("FAILED", "OPERATOR_CONFIRMED_NO_REMOTE_INVOICE", true)]
    [InlineData("UNKNOWN", "INVOICE_SUBMISSION_TRANSPORT_UNKNOWN", true)]
    [InlineData("STARTED", null, true)]
    [InlineData("SUCCEEDED", null, true)]
    [InlineData("FAILED", "EFATURAM_REQUEST_REJECTED", false)]
    [InlineData("FAILED", "EFATURAM_FISCAL_PAYLOAD_INVALID", false)]
    [InlineData("FAILED", "EFATURAM_RATE_LIMITED", false)]
    public void AnAttemptCountsAsPossiblyIssuedUnlessTheProviderRefusedItsContent(string outcome, string? errorCode, bool mayHaveIssued) =>
        Assert.Equal(mayHaveIssued, InvoiceBillingRules.MayHaveIssued.Compile()(new InvoiceSubmissionAttempt { Outcome = outcome, ErrorCode = errorCode, RequestHash = "h" }));

    // B14A-04: the mapping is the creation's only; a 409 on another call (cancel, status read) keeps its own meaning.
    [Fact]
    public void TheInsufficientCreditMappingLeavesEveryOtherAnswerAsItIs()
    {
        var notFound = new AdapterError(AdapterErrorClass.NotFound, "EFATURAM_RESOURCE_NOT_FOUND", "x", 404, null, TrendyolEFaturamProblemDetails.InsufficientCreditReference);
        Assert.Same(notFound, TrendyolEFaturamErrorMapper.ForSubmission(notFound));
        var conflict = TrendyolEFaturamErrorMapper.FromAuthorizedStatus(HttpStatusCode.Conflict, null, TrendyolEFaturamProblemDetails.InsufficientCreditReference);
        Assert.Equal("EFATURAM_CONFLICT", conflict.Code);
    }

    // B14A-05: only 29 (Döküman Hatası) and 405 (Hatalı) say no valid document exists (efaturam-api-son.md:3516-3530).
    [Theory]
    [InlineData("REJECTED", "29", true)]
    [InlineData("REJECTED", "405", true)]
    [InlineData("REJECTED", " 405 ", true)]
    [InlineData("REJECTED", "105", false)]
    [InlineData("REJECTED", null, false)]
    [InlineData("ACCEPTED", "405", false)]
    [InlineData("CANCELLED", "305", false)]
    [InlineData("PENDING", "10", false)]
    public void OnlyAFaultyDocumentOpensANewInvoiceInPlaceOfARefusedOne(string canonical, string? raw, bool allowed)
    {
        // An e-Invoice is decided on its status (its read carries no gibStatus).
        Assert.Equal(allowed, InvoiceProviderRejectionPolicy.AllowsReissue(canonical, raw, null, "TEMELFATURA"));
        // (Second review) an e-Archive never: every documented gibStatus (REPORTED, READY_TO_BE_REPORTED,
        // efaturam-api-son.md:365) puts the document with the tax authority, and a missing or other value is unknown.
        foreach (var gibStatus in new[] { "REPORTED", "READY_TO_BE_REPORTED", null, "", "SOMETHING_ELSE" })
            Assert.False(InvoiceProviderRejectionPolicy.AllowsReissue(canonical, raw, gibStatus, "EARSIVFATURA"));
        if (raw?.Trim() is "29" or "405")
        {
            Assert.Contains("raporlanmış", InvoiceProviderRejectionPolicy.NotReissuableMessage(raw, "REPORTED", "EARSIVFATURA"), StringComparison.Ordinal);
            Assert.Contains("raporlanmak üzere", InvoiceProviderRejectionPolicy.NotReissuableMessage(raw, "READY_TO_BE_REPORTED", "EARSIVFATURA"), StringComparison.Ordinal);
            Assert.Contains("bildirmedi", InvoiceProviderRejectionPolicy.NotReissuableMessage(raw, null, "EARSIVFATURA"), StringComparison.Ordinal);
        }
    }

    // B14A-06 (second review): an insufficient-credit refusal of an earlier day gets its own sentence, not "sonuç kesinleşmedi".
    [Fact]
    public void TheDateReviewSaysWhatTheEarlierAttemptWas()
    {
        var at = DateTimeOffset.Parse("2026-12-01T09:00:00Z");
        Assert.Equal((InvoiceIssueDatePolicy.EarlierCreditRefusalDateReviewCode, InvoiceIssueDatePolicy.EarlierAttemptDateReviewCode),
            (InvoiceIssueDatePolicy.ReviewCode(creditRefusalOnly: true), InvoiceIssueDatePolicy.ReviewCode(creditRefusalOnly: false)));
        var credit = InvoiceIssueDatePolicy.ReviewMessage(at, creditRefusalOnly: true);
        Assert.Contains("kontör yetersiz diyerek reddetti", credit, StringComparison.Ordinal);
        Assert.DoesNotContain("kesinleşmedi", credit, StringComparison.Ordinal);
        Assert.Contains("kesinleşmedi", InvoiceIssueDatePolicy.ReviewMessage(at), StringComparison.Ordinal);
        Assert.Contains("01.12.2026", credit, StringComparison.Ordinal);
        // A stamp of an earlier Istanbul day (the day turns at 21:00 UTC), never of today.
        Assert.True(InvoiceIssueDatePolicy.IsEarlierDay(DateTimeOffset.Parse("2026-12-03T20:59:00Z"), DateTimeOffset.Parse("2026-12-03T21:00:00Z")));
        Assert.False(InvoiceIssueDatePolicy.IsEarlierDay(DateTimeOffset.Parse("2026-12-03T06:00:00Z"), DateTimeOffset.Parse("2026-12-03T20:59:00Z")));
    }

    // B14A-06 (after review): an earlier attempt's stamp is kept only on the same Istanbul day; an older one stops the send
    // for the owner (neither backdated nor dated twice). The Istanbul day turns at 21:00 UTC.
    [Theory]
    [InlineData("2026-12-03T06:00:00Z", "2026-12-03T20:59:00Z", true, false)]
    [InlineData("2026-12-03T06:00:00Z", "2026-12-03T21:00:00Z", false, true)]
    [InlineData("2026-12-01T09:00:00Z", "2026-12-03T10:00:00Z", false, true)]
    public void AnEarlierStampIsKeptOnlyOnTheSameIstanbulDay(string stamp, string now, bool keeps, bool review)
    {
        var (at, current) = (DateTimeOffset.Parse(stamp), DateTimeOffset.Parse(now));
        Assert.Equal((keeps, review), (InvoiceIssueDatePolicy.KeepsEarlierStamp(true, at, current), InvoiceIssueDatePolicy.NeedsOwnerReview(true, at, current)));
        // Without an attempt that may have issued it, never: the send is dated when it goes.
        Assert.Equal((false, false), (InvoiceIssueDatePolicy.KeepsEarlierStamp(false, at, current), InvoiceIssueDatePolicy.NeedsOwnerReview(false, at, current)));
        Assert.Equal((false, false), (InvoiceIssueDatePolicy.KeepsEarlierStamp(true, null, current), InvoiceIssueDatePolicy.NeedsOwnerReview(true, null, current)));
        if (review) Assert.Contains("Sağlayıcıda Fatura Yok", InvoiceIssueDatePolicy.ReviewMessage(at), StringComparison.Ordinal);
    }

    // B14A-06: on the same Istanbul day every attempt under the UUID carries the same date.
    [Fact]
    public void TheIssueDateIsKeptWhileAnEarlierAttemptOfTheSameDayMayHaveIssuedTheInvoice()
    {
        var firstStamp = DateTimeOffset.Parse("2026-12-03T06:00:00Z");
        var resentAt = DateTimeOffset.Parse("2026-12-03T10:00:00Z");
        var invoice = new Invoice { Status = InvoiceStatus.Submitting, IssuedAt = firstStamp, InvoiceType = "EARSIVFATURA", SequencePurpose = "SALE", Currency = "TRY", Note = "", IdempotencyKey = "b14a06" };

        InvoiceSubmissionJob.StampIssueTime(invoice, resentAt, earlierAttemptMayHaveIssued: true);
        Assert.Equal(firstStamp, invoice.IssuedAt);

        InvoiceSubmissionJob.StampIssueTime(invoice, resentAt, earlierAttemptMayHaveIssued: false);
        Assert.Equal(resentAt, invoice.IssuedAt);

        // An invoice never stamped is stamped even then.
        var unstamped = new Invoice { Status = InvoiceStatus.Submitting, InvoiceType = "EARSIVFATURA", SequencePurpose = "SALE", Currency = "TRY", Note = "", IdempotencyKey = "b14a06-2" };
        InvoiceSubmissionJob.StampIssueTime(unstamped, resentAt, earlierAttemptMayHaveIssued: true);
        Assert.Equal(resentAt, unstamped.IssuedAt);
    }

    // Never on live (review 7 Dec 2026): 3 units for 249,73 TL before VAT. unitPriceAmount is a number in kuruş
    // ("Birim fiyatı (kuruş cinsinden)", number/double) and goes with four decimals; totalAmount is an int64 in kuruş.
    [Fact]
    public void AQuantityAboveOneWhosePriceDoesNotDivideKeepsTheLineTotalExact()
    {
        using var payload = Payload("EARSIVFATURA", Line(quantity: 3, lineTotal: 299.68m, vat: 49.95m, vatRate: 20, discount: 0m));
        var line = Assert.Single(payload.RootElement.GetProperty("invoiceLines").EnumerateArray());

        AssertLineSchema(line);
        Assert.Equal(3m, line.GetProperty("quantity").GetDecimal());
        Assert.Equal(8324.3333m, line.GetProperty("unitPriceAmount").GetDecimal());
        Assert.Equal(24973L, line.GetProperty("totalAmount").GetInt64());
        Assert.Equal(24973L, line.GetProperty("taxableAmount").GetInt64());
        Assert.Equal(4995L, line.GetProperty("taxAmount").GetInt64());
        Assert.Equal(0L, line.GetProperty("totalDiscountAmount").GetInt64());
        // quantity × unitPriceAmount comes back to the line total when rounded to the kuruş (24972,9999).
        Assert.Equal(line.GetProperty("totalAmount").GetInt64(), (long)decimal.Round(3m * line.GetProperty("unitPriceAmount").GetDecimal(), 0, MidpointRounding.AwayFromZero));
        AssertTotals(payload.RootElement, lineExtension: 24973, taxExclusive: 24973, tax: 4995, payable: 29968, allowance: 0);
    }

    // Never on live: a discounted line. The discount is before VAT; totalAmount is the line before the discount,
    // taxableAmount after it.
    [Fact]
    public void ADiscountedLineCarriesTheDiscountBeforeVatAndTheTotalsAddUp()
    {
        using var payload = Payload("EARSIVFATURA", Line(quantity: 2, lineTotal: 216m, vat: 36m, vatRate: 20, discount: 20m));
        var line = Assert.Single(payload.RootElement.GetProperty("invoiceLines").EnumerateArray());

        AssertLineSchema(line);
        Assert.Equal(20000L, line.GetProperty("totalAmount").GetInt64());
        Assert.Equal(18000L, line.GetProperty("taxableAmount").GetInt64());
        Assert.Equal(2000L, line.GetProperty("totalDiscountAmount").GetInt64());
        Assert.Equal(3600L, line.GetProperty("taxAmount").GetInt64());
        Assert.Equal(10000m, line.GetProperty("unitPriceAmount").GetDecimal());
        AssertTotals(payload.RootElement, lineExtension: 20000, taxExclusive: 18000, tax: 3600, payable: 21600, allowance: 2000);
    }

    // Never on live: an e-Invoice (TEMELFATURA). Same schema as the e-Archive (createOutgoingEInvoice), plus targetAlias;
    // no deliveryInfo or paymentInfo is sent (both optional there), the company's VKN and name are the recipient.
    [Fact]
    public void AnEInvoiceCarriesTheCompanyAndItsMailboxAndNoInternetSaleBlocks()
    {
        using var payload = Payload("TEMELFATURA", Line(quantity: 1, lineTotal: 120m, vat: 20m, vatRate: 20, discount: 0m), targetAlias: "urn:mail:defaultpk@example.test");
        var root = payload.RootElement;

        Assert.Equal("TEMELFATURA", root.GetProperty("invoiceInfo").GetProperty("invoiceType").GetString());
        Assert.Equal("SATIS", root.GetProperty("invoiceInfo").GetProperty("invoiceTypeCode").GetString());
        Assert.Equal("urn:mail:defaultpk@example.test", root.GetProperty("targetAlias").GetString());
        Assert.False(root.TryGetProperty("deliveryInfo", out _));
        Assert.False(root.TryGetProperty("paymentInfo", out _));
        var recipient = root.GetProperty("recipientInfo");
        Assert.Equal(HepsiburadaCorporateBuyerTests.Vkn, recipient.GetProperty("taxId").GetString());
        Assert.True(recipient.GetProperty("name").GetString()!.Length is >= 2 and <= 127);
        Assert.True(recipient.GetProperty("city").GetString()!.Length >= 2);
        AssertLineSchema(Assert.Single(root.GetProperty("invoiceLines").EnumerateArray()));
        AssertTotals(root, lineExtension: 10000, taxExclusive: 10000, tax: 2000, payable: 12000, allowance: 0);

        // Without the mailbox the taxpayer lookup chose, an e-Invoice is not built at all.
        Assert.Equal("EFATURAM_TARGET_ALIAS_REQUIRED",
            Assert.Throws<JsonException>(() => TrendyolEFaturamCanonicalPayload.Create(new(1, 2, null), Canonical("TEMELFATURA", Line(1, 120m, 20m, 20, 0m), null))).Message);
    }

    // The request schema's required fields and types for every invoice (efaturam-api-son.md:499-690).
    private static void AssertRequestSchema(JsonElement root)
    {
        foreach (var required in new[] { "companyId", "userId", "source", "recipientInfo", "invoiceInfo", "invoiceLines", "totalTax", "invoiceTotal" })
            Assert.True(root.TryGetProperty(required, out _), required);
        Assert.Equal(JsonValueKind.Number, root.GetProperty("companyId").ValueKind);
        Assert.Contains(root.GetProperty("source").GetString(), new[] { "PORTAL", "WEB", "MOBILE", "PARTNER" });
        // prefix is optional; when sent it must be three capitals or digits.
        if (root.TryGetProperty("prefix", out var prefix)) Assert.Matches("^[A-Z0-9]{3}$", prefix.GetString()!);
        Assert.Equal(JsonValueKind.Array, root.GetProperty("notes").ValueKind);
        var order = root.GetProperty("orderInfo");
        Assert.False(string.IsNullOrEmpty(order.GetProperty("orderId").GetString()));
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}$", order.GetProperty("orderDate").GetString()!);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", root.GetProperty("issuedAt").GetString()!);
        var totalTax = root.GetProperty("totalTax");
        Assert.Equal(JsonValueKind.Number, totalTax.GetProperty("totalTaxAmount").ValueKind);
        foreach (var sub in totalTax.GetProperty("subTotalTaxes").EnumerateArray())
        {
            sub.GetProperty("taxableAmount").GetInt32();
            sub.GetProperty("taxAmount").GetInt64();
            Assert.Equal("KDV", sub.GetProperty("taxType").GetString());
        }
    }

    // invoiceLines[] (efaturam-api-son.md:572-587): the kuruş amounts are integers, quantity and unitPriceAmount numbers.
    private static void AssertLineSchema(JsonElement line)
    {
        foreach (var integer in new[] { "totalAmount", "taxAmount", "taxableAmount", "totalDiscountAmount" })
            Assert.True(line.GetProperty(integer).TryGetInt64(out _), integer);
        Assert.True(line.GetProperty("taxPercent").TryGetInt32(out _));
        Assert.Equal(JsonValueKind.Number, line.GetProperty("quantity").ValueKind);
        Assert.Equal(JsonValueKind.Number, line.GetProperty("unitPriceAmount").ValueKind);
        Assert.False(string.IsNullOrEmpty(line.GetProperty("itemName").GetString()));
        Assert.Equal("C62", line.GetProperty("unitCode").GetString());
        var lineTax = line.GetProperty("totalTax");
        Assert.True(lineTax.GetProperty("totalTaxAmount").TryGetInt32(out _));
        var sub = Assert.Single(lineTax.GetProperty("subTotalTaxes").EnumerateArray());
        Assert.True(sub.GetProperty("taxableAmount").TryGetInt32(out _));
        Assert.Equal(line.GetProperty("taxableAmount").GetInt64(), sub.GetProperty("taxableAmount").GetInt64());
        Assert.Equal(line.GetProperty("taxAmount").GetInt64(), sub.GetProperty("taxAmount").GetInt64());
    }

    // invoiceTotal (efaturam-api-son.md:653-657, int32 kuruş) and the equations the panel guarantees: tax-exclusive plus
    // tax is the tax-inclusive and the payable amount; the line totals before discount less the discount is tax-exclusive.
    private static void AssertTotals(JsonElement root, long lineExtension, long taxExclusive, long tax, long payable, long allowance)
    {
        AssertRequestSchema(root);
        var total = root.GetProperty("invoiceTotal");
        foreach (var field in new[] { "lineExtensionAmount", "taxExclusiveAmount", "taxInclusiveAmount", "payableAmount", "allowanceTotalAmount" })
            Assert.True(total.GetProperty(field).TryGetInt32(out _), field);
        Assert.Equal((lineExtension, taxExclusive, taxExclusive + tax, payable, allowance),
            (total.GetProperty("lineExtensionAmount").GetInt64(), total.GetProperty("taxExclusiveAmount").GetInt64(), total.GetProperty("taxInclusiveAmount").GetInt64(),
                total.GetProperty("payableAmount").GetInt64(), total.GetProperty("allowanceTotalAmount").GetInt64()));
        Assert.Equal(taxExclusive + tax, payable);
        Assert.Equal(lineExtension - allowance, taxExclusive);
        Assert.Equal(tax, root.GetProperty("totalTax").GetProperty("totalTaxAmount").GetInt64());
        var lines = root.GetProperty("invoiceLines").EnumerateArray().ToArray();
        Assert.Equal(lineExtension, lines.Sum(line => line.GetProperty("totalAmount").GetInt64()));
        Assert.Equal(taxExclusive, lines.Sum(line => line.GetProperty("taxableAmount").GetInt64()));
        Assert.Equal(allowance, lines.Sum(line => line.GetProperty("totalDiscountAmount").GetInt64()));
    }

    private static object Line(int quantity, decimal lineTotal, decimal vat, int vatRate, decimal discount) => new
    {
        DescriptionSnapshot = "Ürün",
        UnitSnapshot = "ADET",
        Quantity = quantity,
        UnitPrice = decimal.Round(lineTotal / quantity, 2),
        LineTotal = lineTotal,
        VatAmount = vat,
        VatRate = vatRate,
        DiscountAmount = discount
    };

    private static JsonDocument Payload(string invoiceType, object line, string? targetAlias = null) =>
        JsonDocument.Parse(TrendyolEFaturamCanonicalPayload.Create(new(1, 2, null), Canonical(invoiceType, line, targetAlias)));

    // A company buyer for an e-Invoice, a person for an e-Archive; the same shapes the processor serializes.
    private static string Canonical(string invoiceType, object line, string? targetAlias) => JsonSerializer.Serialize(new
    {
        Id = "invoice-b14a",
        InvoiceUuid = "4f1e2d3c-1111-4222-8333-944455566677",
        InvoiceType = invoiceType,
        Currency = "TRY",
        Note = "Satış faturası",
        TargetAlias = targetAlias,
        IssuedAt = "2026-12-03T10:00:00+00:00",
        Order = invoiceType == "TEMELFATURA"
            ? new { OrderNumber = "1000000001", OrderedAt = "2026-12-01T09:00:00+00:00", CustomerSnapshotJson = HepsiburadaCorporateBuyerTests.CorporateCustomer, InvoiceAddressSnapshotJson = HepsiburadaCorporateBuyerTests.CorporateInvoiceAddress }
            : new { OrderNumber = "1000000001", OrderedAt = "2026-12-01T09:00:00+00:00", CustomerSnapshotJson = """{"customerFirstName":"Ayşe","customerLastName":"Örnek"}""", InvoiceAddressSnapshotJson = """{"fullAddress":"Örnek Cadde No:1","city":"Konya","district":"Selçuklu"}""" },
        Package = new { CargoProviderExternalId = "YKMP", StatusOccurredAt = "2026-12-02T09:00:00+00:00" },
        Lines = new[] { line }
    });

    private static string ProblemBody(string type, string title) => JsonSerializer.Serialize(new { type, title, status = 409, instance = "/api/invoice/documents/earchive" });

    private static TrendyolEFaturamRequestContext Account() => new(
        new PlatformConnection { PlatformCode = "TRENDYOL_EFATURAM", Environment = "STAGE", Status = "ACTIVE", DisplayName = "E-Faturam", ExternalStoreId = "0", ApiVersion = "v1" },
        new Uri("https://efaturam.example.test/"), new TrendyolEFaturamCredentialPayload("fake@example.test", "fake-password"), new TrendyolEFaturamConnectionSettings(false), Guid.Parse("00000000-0000-4000-8000-00000000e998"));
}
