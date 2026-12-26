using System.Diagnostics;
using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The safety net for moving the submission out of InvoicingJobProcessor (slice I-h, 16 Dec 2026): the INVOICE_SUBMIT job, which
// ISSUES a fiscal invoice at the provider, the INVOICE_DOCUMENT_FETCH job and the stage probe that runs the chain of them, on the same
// invented stores as the delivery scenarios, with a scripted provider, marketplace and file store (E-Faturam and the marketplaces are
// never reached). Every step pins the job's result (or the exception it let out), in one list and in their order every call (its token,
// key, deadline and whole body, the fiscal payload included) and every save (its token, its transaction, the rows and the changed
// columns), and how many times the clock was read; the end pins every row of the tenant. A difference here could issue an invoice twice
// or lose an issued one: the goldens must not change. The world's part is in Submit.World. What the issue policies themselves decide
// (the recipient lookup, the pre-issue check, the issue date) has its own tests; here each is pinned as a stop of the job.
public sealed partial class InvoiceDeliveryCharacterizationPostgreSqlTests
{
    private static readonly string[] SubmitScenarioNames =
    [
        "submit-accepted", "submit-e-invoice", "submit-n11", "submit-hepsiburada", "submit-shopify", "submit-outside-the-marketplaces", "submit-marketplace-reads",
        "submit-refusals", "submit-unreadable-requests", "submit-policy-stops", "submit-earlier-attempts", "submit-provider-errors", "submit-uncertain-answers", "submit-lost-answers",
        "submit-save-retries", "submit-failing-lookups", "submit-changed-during-the-request", "submit-identity-conflicts", "submit-uuid-mismatch", "submit-two-workers", "submit-worker-stops",
        "document-fetch", "document-fetch-refusals", "stage-probe-chain", "stage-probe-stops"
    ];

    public static TheoryData<string> SubmitScenarios => new(SubmitScenarioNames);

    [PostgreSqlTheory]
    [MemberData(nameof(SubmitScenarios))]
    public async Task ASubmissionSendsAndStoresTheSameThings(string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var w = await SubmitScenario(scenario);
        await w.MatchesAsync($"InvoiceSubmissions/{scenario}.golden.json");
    }

    private Task<World> SubmitScenario(string scenario) => scenario switch
    {
        "submit-accepted" => SubmitAccepted(),
        "submit-e-invoice" => SubmitEInvoice(),
        "submit-n11" => SubmitN11(),
        "submit-hepsiburada" => SubmitHepsiburada(),
        "submit-shopify" => SubmitShopify(),
        "submit-outside-the-marketplaces" => SubmitOutsideTheMarketplaces(),
        "submit-marketplace-reads" => SubmitMarketplaceReads(),
        "submit-refusals" => SubmitRefusals(),
        "submit-unreadable-requests" => SubmitUnreadableRequests(),
        "submit-policy-stops" => SubmitPolicyStops(),
        "submit-earlier-attempts" => SubmitEarlierAttempts(),
        "submit-provider-errors" => SubmitProviderErrors(),
        "submit-uncertain-answers" => SubmitUncertainAnswers(),
        "submit-lost-answers" => SubmitLostAnswers(),
        "submit-save-retries" => SubmitSaveRetries(),
        "submit-failing-lookups" => SubmitFailingLookups(),
        "submit-changed-during-the-request" => SubmitChangedDuringTheRequest(),
        "submit-identity-conflicts" => SubmitIdentityConflicts(),
        "submit-uuid-mismatch" => SubmitUuidMismatch(),
        "submit-two-workers" => SubmitTwoWorkers(),
        "submit-worker-stops" => SubmitWorkerStops(),
        "document-fetch" => DocumentFetch(),
        "document-fetch-refusals" => DocumentFetchRefusals(),
        "stage-probe-chain" => StageProbeChain(),
        "stage-probe-stops" => StageProbeStops(),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null)
    };

    // ---- the answers the scripted ports give ----

    private static string SentUuid(InvoiceSubmission submission) => InvoiceProviderIdentityPolicy.UuidFor(submission.InvoiceId).ToString("D");

    // The provider issued the invoice: under the UUID that was sent unless another reference or ETTN is given.
    private static Func<InvoiceSubmission, AdapterResult<InvoiceSubmissionResult>> Issued(int number, string? reference = null, string? ettn = null, string? invoiceNumber = null) =>
        submission => AdapterResult<InvoiceSubmissionResult>.Success(new(reference ?? SentUuid(submission), invoiceNumber ?? $"GLD2030{number:D9}", ettn ?? SentUuid(submission), "ACCEPTED", $"remote-submit-{number}"));

    private static Func<InvoiceSubmission, AdapterResult<InvoiceSubmissionResult>> SubmitFails(AdapterErrorClass errorClass, string code, TimeSpan? retryAfter = null, Func<InvoiceSubmission, InvoiceSubmissionResult>? partial = null) =>
        submission => new(false, partial?.Invoke(submission), new(errorClass, code, $"golden: {code}", null, retryAfter, "remote-refusal"), null);

    private static Func<AdapterResult<RemoteInvoiceDocument>> Pdf(string content, string? url = "https://efaturam.example.test/permanent/1", string fileName = "fatura.pdf") =>
        () => AdapterResult<RemoteInvoiceDocument>.Success(new("PDF", "application/pdf", fileName, Encoding.UTF8.GetBytes(content), "remote-document", url));

    private static SubmitPorts Answers(params Func<InvoiceSubmission, AdapterResult<InvoiceSubmissionResult>>[] submits) => new() { Submits = [.. submits] };

    private static SubmitPorts Reading(params Func<ExternalInvoiceDeliveryReference, AdapterResult<InvoiceDeliveryStatus>>[] reads) => new() { Reads = [.. reads], Submits = [Issued(99)] };

    private static Func<ExternalInvoiceDeliveryReference, AdapterResult<InvoiceDeliveryStatus>> Says(string raw, string? number = null, string? link = null, bool authoritative = false) =>
        reference => AdapterResult<InvoiceDeliveryStatus>.Success(new(reference.ExternalReference, raw, true, number, link, authoritative));

    private static Spec Unsent(string code) => new(code) { InvoiceStatus = InvoiceStatus.Submitting, Pdf = false };

    private static Spec[] Unsent(string prefix, int count) => [.. Enumerable.Range(1, count).Select(number => Unsent($"{prefix}{number}"))];

    private async Task<World> SubmitWorld(string platform, params Spec[] specs) => await World.CreateAsync(fixture, platform, specs);

    private static string[] Codes(string prefix, int first, int last) => [.. Enumerable.Range(first, last - first + 1).Select(number => $"{prefix}{number}")];

    // ---- the submission ----

    // An e-Archive the provider takes: the request's whole body, the reference, number and ETTN kept, the status read queued at the pace
    // of the submission; run again nothing is sent. What the draft froze of the receiver and the package is what is sent, each field the
    // freeze does not hold (or holds as something else) is the order's; a draft without a freeze is sent from the order and its package.
    private async Task<World> SubmitAccepted()
    {
        var w = await SubmitWorld("TRENDYOL", [.. Unsent("a", 8), new Spec("a9") { InvoiceStatus = InvoiceStatus.Submitting, Pdf = false, Packages = 2 }]);
        await w.ReadyAsync("a1", "a2");
        await w.AddSubmitJobAsync("a1", JobPriorityPolicy.UserAction);
        // The order was read again since: another shipment address and a field no invoice carries, the same receiver.
        await w.ReadyAsync("a3", rows =>
        {
            rows.Order.CustomerSnapshotJson = """{"customerFirstName":"Frozen","micro":false,"lastRead":1}""";
            rows.Order.InvoiceAddressSnapshotJson = """{"city":"Bursa"}""";
        }, frozen: false);
        await w.FreezeReceiverAsync("a3", World.Protected("""
            {"OrderNumber":"FROZEN-3","OrderedAt":"2029-12-20T10:15:00+03:00","CustomerSnapshotJson":"{\"customerFirstName\":\"Frozen\",\"micro\":false}",
             "InvoiceAddressSnapshotJson":"{\"city\":\"Bursa\"}","ShipmentAddressSnapshotJson":"{\"city\":\"Ankara\"}",
             "FiscalDeliveryPackage":{"ExternalPackageId":"PKG-FROZEN","CargoProviderExternalId":"ARASMP","StatusOccurredAt":"2029-12-22T08:00:00Z"}}
            """));
        await w.ReadyAsync("a4", null, frozen: false);
        await w.FreezeReceiverAsync("a4", World.Protected("""
            {"OrderNumber":4,"OrderedAt":"not a date","CustomerSnapshotJson":null,"FiscalDeliveryPackage":{"CargoProviderExternalId":"YKMP","StatusOccurredAt":"2029-12-22T08:00:00Z"}}
            """));
        await w.ReadyAsync("a5", rows => rows.Invoice.PackageId = rows.Packages[0].Id, frozen: false);
        await w.ReadyAsync("a6", rows => rows.Invoice.PackageId = rows.Packages[0].Id, frozen: false);
        await w.FreezeReceiverAsync("a6", World.Protected("[]"));
        await w.ReadyAsync("a7", rows =>
        {
            rows.Invoice.IssuedAt = Start.AddDays(-2);
            rows.Invoice.LastErrorCode = "EFATURAM_RATE_LIMITED";
            rows.Invoice.IncludeInternetSalesInfo = true;
        });
        await w.AddAttemptAsync("a7", 1, "FAILED", Start.AddDays(-2), null, "EFATURAM_RATE_LIMITED");
        await w.ReadyAsync("a8", "a9");
        await w.SubmitAsync("accepted", "a1", Answers(Issued(1)));
        await w.SubmitAsync("run-again", "a1", Answers(Issued(1)), correlation: "accepted");
        await w.SubmitAsync("accepted-without-a-number", "a2", Answers(submission => AdapterResult<InvoiceSubmissionResult>.Success(new(SentUuid(submission), null, null, "PROCESSING", null))));
        await w.SubmitAsync("the-frozen-receiver-is-sent", "a3", Answers(Issued(3)));
        await w.SubmitAsync("a-freeze-with-gaps", "a4", Answers(Issued(4)));
        await w.SubmitAsync("no-freeze", "a5", Answers(Issued(5)));
        await w.SubmitAsync("a-freeze-that-is-a-list", "a6", Answers(Issued(6)));
        await w.SubmitAsync("again-after-a-refusal", "a7", Answers(Issued(7)));
        await w.SubmitAsync("the-started-save-fails-so-nothing-is-sent", "a8", new() { Submits = [Issued(8)], FailSaves = { [2] = () => new TimeoutException("golden: the save failed") } }, expectThrow: true);
        await w.SubmitAsync("and-the-next-run-sends-it", "a8", Answers(Issued(8)));
        await w.SubmitAsync("two-packages", "a9", Answers(Issued(9)));
        return w;
    }

    private const string CompanyCustomer = """{"commercial":true,"micro":false,"customerFirstName":"Golden"}""";

    private static string CompanyAddress(bool eInvoice) =>
        $$"""{"company":"ÖRNEK TİCARET LTD. ŞTİ.","taxNumber":"{{HepsiburadaCorporateBuyerTests.Vkn}}","taxOffice":"Kadıköy","city":"İstanbul","eInvoiceAvailable":{{(eInvoice ? "true" : "false")}}}""";

    private static Func<EInvoiceTaxpayerLookup> Registered(params string[] aliases) => () => new(EInvoiceTaxpayerState.Registered, "ÖRNEK TİCARET", [.. aliases.Select(alias => new EInvoiceTaxpayerAlias(alias, "PK"))]);

    // A company: the taxpayer list is asked afresh with its number; registered, the e-Invoice goes to its one mailbox (no package is
    // needed); unresolved, contradicted, unknown or changed, nothing is sent. Not registered, its e-Archive goes with its own number.
    private async Task<World> SubmitEInvoice()
    {
        var w = await SubmitWorld("TRENDYOL", Unsent("b", 6));
        void Company(SubmitRows rows, string type, bool eInvoice)
        {
            rows.Order.CustomerSnapshotJson = CompanyCustomer;
            rows.Order.InvoiceAddressSnapshotJson = CompanyAddress(eInvoice);
            rows.Invoice.InvoiceType = type;
        }
        foreach (var code in Codes("b", 1, 4))
            await w.ReadyAsync(code, rows =>
            {
                Company(rows, "TEMELFATURA", true);
                rows.Packages[0].CargoProviderExternalId = null;
            });
        await w.ReadyAsync("b5", rows => Company(rows, "EARSIVFATURA", false));
        await w.ReadyAsync("b6", rows => Company(rows, "EARSIVFATURA", false));
        await w.SubmitAsync("registered", "b1", new() { Lookups = [Registered("urn:mail:defaultpk@ornek.example.test")], Submits = [Issued(1)] });
        await w.SubmitAsync("registered-with-unclear-mailboxes", "b2", new() { Lookups = [Registered("urn:mail:a@ornek.example.test", "urn:mail:b@ornek.example.test")], Submits = [Issued(2)] });
        await w.SubmitAsync("the-sources-disagree", "b3", new() { Lookups = [EInvoiceTaxpayerLookup.NotRegistered], Submits = [Issued(3)] });
        await w.SubmitAsync("the-list-cannot-be-read", "b4", new() { Lookups = [() => EInvoiceTaxpayerLookup.Unknown("GOLDEN_LOOKUP_FAILED")], Submits = [Issued(4)] });
        await w.SubmitAsync("a-company-that-is-not-registered", "b5", new() { Lookups = [EInvoiceTaxpayerLookup.NotRegistered], Submits = [Issued(5)] });
        await w.SubmitAsync("registered-since-the-draft", "b6", new() { Lookups = [Registered("urn:mail:defaultpk@ornek.example.test")], Submits = [Issued(6)] });
        return w;
    }

    // n11 says nothing of an invoice uploaded in its panel (UNVERIFIED): the package's own state decides and is left as it is, unless
    // the seller reopened it after a cancelled invoice.
    private async Task<World> SubmitN11()
    {
        static Spec Shown(string code, string? manual) => new(code)
        {
            InvoiceStatus = InvoiceStatus.Submitting,
            Pdf = false,
            PackageInvoiceStatus = MarketplaceInvoiceStatus.Invoiced,
            PackageInvoiceNumber = $"CANCELLED-{code}",
            PackageInvoiceUrl = "https://old.example.test/invoice.pdf",
            ManualInvoiceStatus = manual
        };
        var w = await SubmitWorld("N11", Unsent("c1"), Shown("c2", null), Shown("c3", "PENDING"), Shown("c4", "PENDING"), Shown("c5", null), new Spec("c6") { InvoiceStatus = InvoiceStatus.Submitting, Pdf = false, ManualInvoiceStatus = "UPLOADED" });
        await w.ReadyAsync(Codes("c", 1, 6));
        foreach (var code in Codes("c", 3, 5)) await ReopenedAfterACancelledInvoice(w, code);
        await w.SubmitAsync("unverified-nothing-shown", "c1", new() { Reads = [Says("UNVERIFIED")], Submits = [Issued(1)] });
        await w.SubmitAsync("unverified-but-the-package-shows-one", "c2", Reading(Says("UNVERIFIED")));
        await w.SubmitAsync("unverified-and-reopened", "c3", new() { Reads = [Says("UNVERIFIED")], Submits = [Issued(3)] });
        await w.SubmitAsync("reopened-and-the-read-shows-the-cancelled-one", "c4", new() { Reads = [Says("Invoiced", "CANCELLED-c4")], Submits = [Issued(4)] });
        await w.SubmitAsync("reopened-but-no-longer-pending", "c5", Reading(Says("UNVERIFIED")));
        await w.SubmitAsync("marked-as-uploaded", "c6", Reading());
        return w;
    }

    private async Task<World> SubmitHepsiburada()
    {
        var w = await SubmitWorld("HEPSIBURADA", Unsent("d", 4));
        foreach (var code in Codes("d", 1, 4))
            await w.ReadyAsync(code, rows => rows.Order.InvoiceAddressSnapshotJson = code == "d4"
                ? $$"""{"name":"Örnek Ltd","turkishIdentityNumber":"11111111111","taxNumber":"{{HepsiburadaCorporateBuyerTests.Vkn}}","taxOffice":""}"""
                : """{"name":"Golden Buyer","turkishIdentityNumber":"11111111111","taxNumber":"","taxOffice":null}""");
        await w.SubmitAsync("sent", "d1", Answers(Issued(1)));
        await w.SubmitAsync("a-line-without-invoice-information", "d2", Reading(ReadFails(AdapterErrorClass.ContractViolation, HepsiburadaInvoiceInfoPolicy.LineInvoiceInfoMissingCode)));
        await w.SubmitAsync("the-read-fails", "d3", Reading(ReadFails(AdapterErrorClass.Remote5xx, "GOLDEN_READ_FAILED")));
        await w.SubmitAsync("a-buyer-of-unclear-kind", "d4", Reading());
        return w;
    }

    // A Shopify store invoices only once its owner turned that on; its order is read by its GraphQL id.
    private async Task<World> SubmitShopify()
    {
        var w = await SubmitWorld("SHOPIFY", new Spec("s1") { InvoiceStatus = InvoiceStatus.Submitting, Pdf = false, ExternalOrderId = "5550001" }, Unsent("s2"));
        foreach (var code in Codes("s", 1, 2)) await w.ReadyAsync(code, rows => rows.OrderLine.SourceSnapshotJson = """{"taxLines":[{"rate":0.2}]}""");
        await w.SubmitAsync("invoicing-is-off", "s1", Reading());
        await w.ChangeConnectionAsync(w.ConnectionId, connection => connection.SettingsJson = """{"InvoiceCreationEnabled":true}""");
        await w.SubmitAsync("invoicing-is-on", "s1", Answers(Issued(1)));
        await w.SubmitAsync("an-order-id-that-is-no-number", "s2", Answers(Issued(2)));
        return w;
    }

    // An order of a store that is no marketplace: no switch and no marketplace read before the request.
    private async Task<World> SubmitOutsideTheMarketplaces()
    {
        var w = await SubmitWorld("GOLDEN_SHOP", Unsent("o1"));
        await w.ReadyAsync("o1");
        await w.SubmitAsync("sent-without-a-marketplace-read", "o1", Answers(Issued(1)));
        return w;
    }

    // What the marketplace's read says right before the request: only a clear "no invoice" lets it go; every read is kept on its
    // package, also when the next package stops the invoice. A read that breaks leaves the job with nothing sent.
    private async Task<World> SubmitMarketplaceReads()
    {
        static Spec Held(string code, int packages = 1) => new(code)
        {
            InvoiceStatus = InvoiceStatus.Submitting,
            Pdf = false,
            Packages = packages,
            PackageInvoiceNumber = $"HELD-{code}",
            PackageInvoiceUrl = $"https://held.example.test/{code}"
        };
        var w = await SubmitWorld("TRENDYOL", Held("e1"), Held("e2"), Held("e3"), Unsent("e4"), Unsent("e5"), Held("e6"), Held("e7", 2), Held("e8", 2), Unsent("e9"), Unsent("e10"), Unsent("e11"), Unsent("e12"));
        await w.ReadyAsync([.. Codes("e", 1, 8), .. Codes("e", 10, 12)]);
        await w.ReadyAsync("e9", rows => rows.Packages[0].Status = ShipmentPackageStatus.Cancelled);
        await w.SubmitAsync("the-read-fails", "e1", Reading(ReadFails(AdapterErrorClass.RateLimit, "GOLDEN_READ_LIMITED")));
        await w.SubmitAsync("an-invoice-is-there", "e2", Reading(Says("Invoiced", "THERE-2", "https://there.example.test/2")));
        await w.SubmitAsync("an-invoice-was-received", "e3", Reading(Says("RECEIVED")));
        await w.SubmitAsync("an-invoice-was-refused", "e4", Reading(Says("REJECTED", "REFUSED-4", null, authoritative: true)));
        await w.SubmitAsync("an-unknown-answer", "e5", Reading(Says("SOMETHING_NEW")));
        await w.SubmitAsync("no-invoice-clears-the-held-one", "e6", new() { Reads = [Says("NotInvoiced", "STALE-6")], Submits = [Issued(6)] });
        await w.SubmitAsync("the-second-package-holds-one", "e7", Reading(Says("NotInvoiced"), Says("COMPLETED")));
        await w.SubmitAsync("the-second-package-cannot-be-read", "e8", Reading(Says("NotInvoiced"), ReadFails(AdapterErrorClass.TransientNetwork, "GOLDEN_READ_BROKE")));
        await w.SubmitAsync("every-package-is-cancelled", "e9", Reading());
        var broken = Reading();
        broken.WhileReading = _ => throw new HttpRequestException("golden: the read broke");
        await w.SubmitAsync("the-read-breaks", "e10", broken, expectThrow: true);
        await w.SubmitAsync("sent-after-the-broken-read", "e10", Answers(Issued(10)));
        await w.SubmitAsync("the-stop-cannot-be-saved", "e11", new() { Reads = [Says("Invoiced")], FailSaves = { [2] = () => new TimeoutException("golden: the save failed") } }, expectThrow: true);
        await w.SubmitAsync("the-read-s-state-cannot-be-saved", "e12", new() { Submits = [Issued(12)], FailSaves = { [1] = () => new TimeoutException("golden: the save failed") } }, expectThrow: true);
        return w;
    }

    // What stops a submission before any read: another connection, an invoice that no longer waits, a store whose invoicing is off, a
    // receiver that cannot be read, no carrier or shipping date for an e-Archive.
    private async Task<World> SubmitRefusals()
    {
        var w = await SubmitWorld("TRENDYOL", Unsent("f", 14));
        await w.ReadyAsync("f1", "f5");
        await w.ReadyAsync("f2", rows => rows.Invoice.Status = InvoiceStatus.ManualReview);
        await w.ReadyAsync("f3", rows =>
        {
            rows.Invoice.Status = InvoiceStatus.Submitted;
            rows.Invoice.ExternalReference = "remote-f3";
        });
        await w.ReadyAsync("f4", rows =>
        {
            rows.Invoice.Status = InvoiceStatus.Accepted;
            rows.Invoice.ExternalReference = "remote-f4";
        });
        await w.AddAttemptAsync("f4", 1, "SUCCEEDED", Start.AddHours(-1), "remote-f4");
        foreach (var code in Codes("f", 6, 10)) await w.ReadyAsync(code, null, frozen: false);
        await w.FreezeReceiverAsync("f6", World.Protected("{}", "another purpose"));
        await w.FreezeReceiverAsync("f7", "not protected at all!");
        await w.FreezeReceiverAsync("f8", World.Protected("{not json"));
        await w.FreezeReceiverAsync("f10", World.Protected("""{"FiscalDeliveryPackage":{"CargoProviderExternalId":"YKMP","StatusOccurredAt":"not a date"}}"""));
        await w.ReadyAsync("f11", rows => rows.Packages[0].CargoProviderExternalId = null);
        await w.ReadyAsync("f12", rows => rows.Packages[0].CargoProviderExternalId = "AN_UNKNOWN_CARRIER");
        await w.ReadyAsync("f13", rows => rows.Invoice.PackageId = rows.Packages[0].Id, frozen: false);
        await w.ReadyAsync("f14", rows => rows.Invoice.ExternalReference = "already-there");
        await w.InvoiceJobAsync("another-connection", InvoicingJobTypes.InvoiceSubmit, w.PayloadWithoutPackage("f1"), Reading(), connectionId: w.ConnectionId);
        await w.SubmitAsync("in-review", "f2", Reading());
        await w.SubmitAsync("submitted-without-an-accepted-attempt", "f3", Reading());
        await w.SubmitAsync("issued-by-another-run", "f4", Reading());
        await w.ChangeConnectionAsync(w.ConnectionId, connection => connection.SettingsJson = """{"InvoiceCreationEnabled":false}""");
        await w.SubmitAsync("invoicing-is-off", "f5", Reading());
        await w.ChangeConnectionAsync(w.ConnectionId, connection => connection.SettingsJson = """{"InvoiceCreationEnabled":true}""");
        await w.SubmitAsync("invoicing-is-on-again", "f5", Answers(Issued(5)));
        await w.SubmitAsync("a-receiver-of-another-purpose", "f6", Reading());
        await w.SubmitAsync("a-receiver-that-is-no-protected-text", "f7", Reading());
        await w.SubmitAsync("a-receiver-that-is-no-json", "f8", Reading());
        await w.SubmitAsync("no-package-at-all", "f9", Reading());
        await w.SubmitAsync("a-package-without-a-date", "f10", Reading());
        await w.SubmitAsync("a-package-without-a-carrier", "f11", Reading());
        await w.SubmitAsync("a-package-of-an-unknown-carrier", "f12", Reading());
        await w.SubmitAsync("the-order-s-own-package", "f13", Answers(Issued(13)));
        // A waiting invoice that holds a reference already: it is sent all the same and takes the new answer (pinned as it is).
        await w.SubmitAsync("a-reference-is-there-already", "f14", Answers(Issued(14)));
        return w;
    }

    private async Task<World> SubmitUnreadableRequests()
    {
        var w = await SubmitWorld("TRENDYOL", Unsent("g1"));
        await w.ReadyAsync("g1");
        await w.InvoiceJobAsync("not-json", InvoicingJobTypes.InvoiceSubmit, "{not json", Reading());
        // A request that is JSON but not an object, or an id that is a number, is not refused: the exception leaves the job (pinned as it is).
        await w.InvoiceJobAsync("not-an-object", InvoicingJobTypes.InvoiceSubmit, "[]", Reading(), expectThrow: true);
        await w.InvoiceJobAsync("no-invoice-id", InvoicingJobTypes.InvoiceSubmit, "{}", Reading());
        await w.InvoiceJobAsync("invoice-id-not-an-id", InvoicingJobTypes.InvoiceSubmit, "{\"invoiceId\":\"seven\"}", Reading());
        await w.InvoiceJobAsync("invoice-id-a-number", InvoicingJobTypes.InvoiceSubmit, "{\"invoiceId\":7}", Reading(), expectThrow: true);
        await w.InvoiceJobAsync("no-such-invoice", InvoicingJobTypes.InvoiceSubmit, $"{{\"invoiceId\":\"{w.TenantId}\"}}", Reading());
        await w.ChangeConnectionAsync(w.ProviderId, connection => connection.Status = "PASSIVE");
        await w.SubmitAsync("the-provider-s-connection-is-off", "g1", Reading());
        return w;
    }

    // What the issue policies refuse right before the request, after the marketplace was read: an export, an unclear kind, another
    // currency, an order that changed or was cancelled since the approval.
    private async Task<World> SubmitPolicyStops()
    {
        var w = await SubmitWorld("TRENDYOL", Unsent("h", 5));
        await w.ReadyAsync("h1", rows => rows.Order.CustomerSnapshotJson = """{"micro":true}""");
        await w.ReadyAsync("h2", rows => rows.Order.CustomerSnapshotJson = """{"customerFirstName":"Golden"}""");
        await w.ReadyAsync("h3", rows => rows.Invoice.Currency = "EUR");
        await w.ReadyAsync("h4", rows => (rows.Invoice.TaxExclusiveTotal, rows.Invoice.TaxTotal) = (101m, 19m));
        await w.ReadyAsync("h5", rows => rows.Order.DerivedStatus = "CANCELLED");
        await w.SubmitAsync("a-micro-export", "h1", Reading());
        await w.SubmitAsync("an-unclear-kind", "h2", Reading());
        await w.SubmitAsync("another-currency", "h3", Reading());
        await w.SubmitAsync("the-tax-changed", "h4", Reading());
        await w.SubmitAsync("the-order-was-cancelled", "h5", Reading());
        return w;
    }

    // An earlier attempt that may have issued the invoice under the same UUID: the same Istanbul day keeps its stamp, an older one sends
    // nothing (its own words when every such attempt was a credit refusal), no stamp at all gets one; attempts the provider refused
    // before it created anything count for nothing. Every attempt takes the next number.
    private async Task<World> SubmitEarlierAttempts()
    {
        var w = await SubmitWorld("TRENDYOL", Unsent("i", 8));
        // 1 Jan 2030, 12:00 in Istanbul: 21:30 UTC of the day before is the same day there, 20:30 UTC is not.
        var sameDay = new DateTimeOffset(2029, 12, 31, 21, 30, 0, TimeSpan.Zero);
        var dayBefore = new DateTimeOffset(2029, 12, 31, 20, 30, 0, TimeSpan.Zero);
        async Task Stamped(string code, DateTimeOffset? stamp, params (string Outcome, string? Error)[] attempts)
        {
            await w.ReadyAsync(code, rows => rows.Invoice.IssuedAt = stamp);
            for (var index = 0; index < attempts.Length; index++)
                await w.AddAttemptAsync(code, index + 1, attempts[index].Outcome, (stamp ?? dayBefore).AddMinutes(index), InvoiceProviderIdentityPolicy.UuidFor(w.Cases[code].InvoiceId).ToString("D"), attempts[index].Error);
        }
        await Stamped("i1", sameDay, ("UNKNOWN", "GOLDEN_UNCERTAIN"));
        await Stamped("i2", dayBefore, ("UNKNOWN", "GOLDEN_UNCERTAIN"), ("FAILED", "EFATURAM_RATE_LIMITED"));
        await Stamped("i3", dayBefore, ("FAILED", InvoiceSubmissionOutcomePolicy.InsufficientCreditCode));
        await Stamped("i4", dayBefore, ("FAILED", InvoiceSubmissionOutcomePolicy.InsufficientCreditCode), ("UNKNOWN", "GOLDEN_UNCERTAIN"));
        await Stamped("i5", dayBefore, ("FAILED", "EFATURAM_RATE_LIMITED"), ("FAILED", "EFATURAM_SIGNIN_UNAVAILABLE"));
        await Stamped("i6", null, ("UNKNOWN", "GOLDEN_UNCERTAIN"));
        await Stamped("i7", sameDay, ("FAILED", InvoiceSubmissionOutcomePolicy.InsufficientCreditCode));
        await Stamped("i8", Start.AddHours(1), ("FAILED", "EFATURAM_RATE_LIMITED"));
        await w.SubmitAsync("uncertain-the-same-day", "i1", Answers(Issued(1)));
        await w.SubmitAsync("uncertain-the-day-before", "i2", Answers(Issued(2)));
        await w.SubmitAsync("refused-for-credit-the-day-before", "i3", Answers(Issued(3)));
        await w.SubmitAsync("refused-for-credit-and-uncertain-the-day-before", "i4", Answers(Issued(4)));
        await w.SubmitAsync("only-refusals-before-the-provider", "i5", Answers(Issued(5)));
        await w.SubmitAsync("uncertain-without-a-stamp", "i6", Answers(Issued(6)));
        await w.SubmitAsync("refused-for-credit-the-same-day", "i7", Answers(Issued(7)));
        await w.SubmitAsync("a-stamp-of-a-later-hour-is-replaced", "i8", Answers(Issued(8)));
        return w;
    }

    // Every class of refusal: what the invoice, its attempt and the job become; the codes that mean something else (no session so nothing
    // was sent, no credit left, an unreadable answer); then a refused one goes again under the same UUID.
    private async Task<World> SubmitProviderErrors()
    {
        var classes = Enum.GetValues<AdapterErrorClass>();
        var w = await SubmitWorld("TRENDYOL", [.. Unsent("j", classes.Length), .. Unsent("k", 4)]);
        await w.ReadyAsync([.. Codes("j", 1, classes.Length), .. Codes("k", 1, 4)]);
        for (var index = 0; index < classes.Length; index++)
            await w.SubmitAsync($"fails-{classes[index]}", $"j{index + 1}", Answers(SubmitFails(classes[index], $"GOLDEN_{classes[index]}", index % 2 == 0 ? null : TimeSpan.FromSeconds(90))));
        await w.SubmitAsync("no-session-so-nothing-was-sent", "k1", Answers(SubmitFails(AdapterErrorClass.TransientNetwork, InvoiceSubmissionOutcomePolicy.SignInUnavailableCode)));
        await w.SubmitAsync("no-credit-left", "k2", Answers(SubmitFails(AdapterErrorClass.Validation, InvoiceSubmissionOutcomePolicy.InsufficientCreditCode)));
        await w.SubmitAsync("an-answer-that-cannot-be-read", "k3", Answers(SubmitFails(AdapterErrorClass.ContractViolation, InvoiceSubmissionOutcomePolicy.UnreadableAnswerCode)));
        await w.SubmitAsync("a-refusal-that-cannot-be-saved", "k4", new() { Submits = [SubmitFails(AdapterErrorClass.Validation, "GOLDEN_REFUSED")], FailSaves = { [3] = () => new TimeoutException("golden: the save failed") } }, expectThrow: true);
        await w.SubmitAsync("again-after-the-missing-session", "k1", Answers(Issued(91)), correlation: "no-session-so-nothing-was-sent");
        await w.SubmitAsync("again-after-a-definite-refusal", "j5", Answers(Issued(92)));
        await w.SubmitAsync("again-after-the-unsaved-refusal", "k4", Answers(Issued(93)));
        return w;
    }

    // An answer that leaves the result open but names the invoice: its reference is kept and read; another reference than the UUID sent
    // raises the connection's lasting warning with the same save.
    private async Task<World> SubmitUncertainAnswers()
    {
        var w = await SubmitWorld("TRENDYOL", Unsent("l", 5));
        await w.ReadyAsync("l1", "l2", "l3", "l5");
        await w.ReadyAsync("l4", rows =>
        {
            rows.Invoice.InvoiceNumber = "GLD2030000000777";
            rows.Invoice.EttnUuid = Ettn(7);
        });
        Func<InvoiceSubmission, AdapterResult<InvoiceSubmissionResult>> Open(Func<InvoiceSubmission, InvoiceSubmissionResult> partial) =>
            SubmitFails(AdapterErrorClass.ContractViolation, InvoiceSubmissionOutcomePolicy.UnreadableAnswerCode, partial: partial);
        await w.SubmitAsync("it-names-the-uuid-that-was-sent", "l1", Answers(Open(submission => new(SentUuid(submission), null, SentUuid(submission), "UNKNOWN", "remote-open"))));
        await w.SubmitAsync("run-again", "l1", Answers(Issued(1)));
        await w.SubmitAsync("it-names-another-reference", "l2", Answers(Open(_ => new("the-provider-s-own-2", "GLD2030000000002", Ettn(2), "UNKNOWN", null))));
        await w.SubmitAsync("it-names-a-blank-reference", "l3", Answers(Open(_ => new(" ", "GLD2030000000003", null, "UNKNOWN", null))));
        await w.SubmitAsync("the-number-and-ettn-it-held-stay", "l4", Answers(Open(_ => new("the-provider-s-own-4", "GLD2030000000004", Ettn(4), "UNKNOWN", null))));
        var conflict = SubmitFails(AdapterErrorClass.BusinessConflict, "GOLDEN_CONFLICT", TimeSpan.FromMinutes(3), submission => new(SentUuid(submission), "GLD2030000000005", null, "CONFLICT", null));
        await w.SubmitAsync("a-conflict-that-names-it", "l5", Answers(conflict));
        return w;
    }

    // The answer never came: the request broke or the worker stopped, so the invoice is uncertain and its UUID is read. A run that died
    // with its request on its way left the attempt open: the next run settles that and sends nothing.
    private async Task<World> SubmitLostAnswers()
    {
        var w = await SubmitWorld("TRENDYOL", Unsent("m", 7));
        await w.ReadyAsync(Codes("m", 1, 7));
        static SubmitPorts Throws(Func<Exception> exception) => new() { SubmitThrows = exception };
        await w.SubmitAsync("the-request-broke", "m1", Throws(() => new HttpRequestException("golden: the answer was lost")));
        await w.SubmitAsync("run-again", "m1", Answers(Issued(1)), correlation: "the-request-broke");
        await w.SubmitAsync("the-request-timed-out", "m2", Throws(() => new TaskCanceledException("golden: the request timed out")));
        var stopping = Throws(() => new OperationCanceledException("golden: the worker stops"));
        stopping.WhileSubmitting = () => { stopping.StopWorker(); return Task.CompletedTask; };
        await w.SubmitAsync("the-worker-stopped", "m3", stopping);
        await w.SubmitAsync("the-uncertainty-cannot-be-saved", "m4", new() { SubmitThrows = () => new HttpRequestException("golden"), FailSaves = { [3] = () => new TimeoutException("golden: the save failed") } }, expectThrow: true);
        await w.SubmitAsync("the-next-run-finds-the-attempt-open", "m4", Answers(Issued(4)));
        await w.AddAttemptAsync("m5", 1, "FAILED", Start.AddHours(-3), null, "EFATURAM_RATE_LIMITED");
        await w.AddAttemptAsync("m5", 2, "STARTED", Start.AddHours(-2), Ettn(5));
        await w.SubmitAsync("an-open-attempt-with-a-uuid", "m5", Answers(Issued(5)));
        await w.AddAttemptAsync("m6", 1, "STARTED", Start.AddHours(-2), null);
        await w.SubmitAsync("an-open-attempt-without-a-uuid", "m6", Answers(Issued(6)));
        await w.AddAttemptAsync("m7", 1, "STARTED", Start.AddHours(-3), Ettn(7));
        await w.AddAttemptAsync("m7", 2, "FAILED", Start.AddHours(-2), null, "EFATURAM_RATE_LIMITED");
        // Only the last attempt is looked at: an older one left open does not stop the next (pinned as it is).
        await w.SubmitAsync("an-older-open-attempt", "m7", Answers(Issued(7)));
        return w;
    }

    // The provider issued the invoice and the save fails: it is tried again after 1, 2, 4 and 8 seconds, from the stored invoice. A
    // fault that is none of the database's leaves the job at once, and the next run finds the attempt open. A commit that had happened
    // and only its answer was lost is found by the next try, which ends the job as done (16 Dec 2026; before, the save's outbox row, still in
    // the context, met its stored self at every try and the exception left the job after the fifth); the next run finds the invoice issued.
    private async Task<World> SubmitSaveRetries()
    {
        var w = await SubmitWorld("TRENDYOL", Unsent("n", 4));
        await w.ReadyAsync(Codes("n", 1, 4));
        static void Waited(SubmitPorts port, int firstSave, params int[] seconds)
        {
            for (var index = 0; index < seconds.Length; index++)
                // The lower bound is the rule (it waited); the upper one only catches a wait of another order, so a slow machine passes.
                Assert.InRange(Stopwatch.GetElapsedTime(port.SavedAt[firstSave - 1 + index], port.SavedAt[firstSave + index]).TotalSeconds, seconds[index] - 0.05, seconds[index] + 120);
        }

        var once = new SubmitPorts { Submits = [Issued(1)], FailSaves = { [3] = () => new TimeoutException("golden: a timeout") } };
        await w.SubmitAsync("the-second-try-is-saved", "n1", once);
        Waited(once, 3, 1);
        var twice = new SubmitPorts
        {
            Submits = [Issued(2, "the-provider-s-own-2")],
            FailSaves = { [3] = () => new InvalidOperationException("golden: the connection is broken"), [4] = () => new Npgsql.NpgsqlException("golden: the server went away") }
        };
        await w.SubmitAsync("the-third-try-is-saved", "n2", twice);
        Waited(twice, 3, 1, 2);
        await w.SubmitAsync("a-fault-that-is-not-the-database-s", "n3", new() { Submits = [Issued(3)], FailSaves = { [3] = () => new NotSupportedException("golden: not a database fault") } }, expectThrow: true);
        await w.SubmitAsync("the-next-run-finds-the-attempt-open", "n3", Answers(Issued(3)), correlation: "a-fault-that-is-not-the-database-s");
        var lost = new SubmitPorts { Submits = [Issued(4)], LoseCommitOfSave = 3 };
        await w.SubmitAsync("the-commit-had-happened", "n4", lost);
        Waited(lost, 3, 1);
        await w.SubmitAsync("the-next-run-finds-it-issued", "n4", Answers(Issued(4)), correlation: "the-commit-had-happened");
        return w;
    }

    // A read that fails after the request left stands in no one's way: the status read of an issued, named or uncertain invoice is queued
    // without its lookups, in the save of what the provider answered (16 Dec 2026; before, the failure left the job and the next run
    // found the attempt open, or dropped the read of a lost answer), and the connection's warning waits for the next answer.
    private async Task<World> SubmitFailingLookups()
    {
        const string jobs = "integration.jobs", issues = "ops.operational_issues";
        var w = await SubmitWorld("TRENDYOL", Unsent("u", 5));
        await w.ReadyAsync(Codes("u", 1, 5));
        await w.SubmitAsync("an-issued-invoice-s-status-read-cannot-be-queued", "u1", new() { Submits = [Issued(1)], FailReadsOf = jobs });
        await w.SubmitAsync("the-next-run-finds-it-issued", "u1", Answers(Issued(1)), correlation: "an-issued-invoice-s-status-read-cannot-be-queued");
        await w.SubmitAsync("a-lost-answer-s-read-cannot-be-queued", "u2", new() { SubmitThrows = () => new HttpRequestException("golden: the answer was lost"), FailReadsOf = jobs });
        var named = SubmitFails(AdapterErrorClass.Remote5xx, "GOLDEN_OPEN", partial: _ => new("the-provider-s-own-3", "GLD2030000000003", Ettn(3), "UNKNOWN", null));
        await w.SubmitAsync("a-named-invoice-s-status-read-cannot-be-queued", "u3", new() { Submits = [named], FailReadsOf = jobs });
        await w.SubmitAsync("the-warning-cannot-be-read", "u4", new() { Submits = [Issued(4, "the-provider-s-own-4")], FailReadsOf = issues });
        var other = SubmitFails(AdapterErrorClass.Remote5xx, "GOLDEN_OPEN", partial: _ => new("the-provider-s-own-5", "GLD2030000000005", Ettn(5), "UNKNOWN", null));
        await w.SubmitAsync("the-warning-of-a-named-invoice-cannot-be-read", "u5", new() { Submits = [other], FailReadsOf = issues });
        return w;
    }

    // Another writer changed the invoice while the request was on its way: the issued invoice is stored over the change only while it
    // still waits for it; else only the attempt keeps the provider's reference and the job asks for a review.
    private async Task<World> SubmitChangedDuringTheRequest()
    {
        var w = await SubmitWorld("TRENDYOL", Unsent("p", 9));
        await w.ReadyAsync(Codes("p", 1, 9));
        async Task Changed(string label, string code, int number, Func<Task> change, string? reference = null, bool expectThrow = false)
        {
            var port = Answers(Issued(number, reference));
            port.WhileSubmitting = change;
            await w.SubmitAsync(label, code, port, expectThrow: expectThrow);
        }
        Func<Task> Set(string code, Action<Invoice> change) => () => w.ChangeInvoiceAsync(code, change);
        await Changed("only-its-version", "p1", 1, () => w.BumpInvoiceAsync("p1"));
        await Changed("to-an-unknown-result", "p2", 2, Set("p2", invoice => { invoice.Status = InvoiceStatus.UnknownResult; invoice.LastErrorCode = "GOLDEN_UNCERTAIN"; invoice.Version++; }));
        await Changed("to-a-review", "p3", 3, Set("p3", invoice => { invoice.Status = InvoiceStatus.ManualReview; invoice.LastErrorCode = "OWNER_REVIEW"; invoice.Version++; }));
        await Changed("to-a-review-under-another-reference", "p4", 4, Set("p4", invoice => { invoice.Status = InvoiceStatus.ManualReview; invoice.Version++; }), "the-provider-s-own-4");
        await Changed("to-another-reference", "p5", 5, Set("p5", invoice => { invoice.ExternalReference = "another-reference"; invoice.Version++; }));
        await Changed("to-the-same-result", "p6", 6, Set("p6", invoice =>
        {
            invoice.Status = InvoiceStatus.Accepted;
            invoice.ExternalReference = InvoiceProviderIdentityPolicy.UuidFor(invoice.Id).ToString("D");
            invoice.Version++;
        }));
        // A refusal has no second try: the save fails on the version and the exception leaves the job.
        var refused = Answers(SubmitFails(AdapterErrorClass.Validation, "GOLDEN_REFUSED"));
        refused.WhileSubmitting = () => w.BumpInvoiceAsync("p7");
        await w.SubmitAsync("its-version-before-a-refusal", "p7", refused, expectThrow: true);
        var open = Answers(SubmitFails(AdapterErrorClass.Remote5xx, "GOLDEN_OPEN"));
        open.WhileSubmitting = () => w.BumpInvoiceAsync("p8");
        await w.SubmitAsync("its-version-before-an-open-answer", "p8", open, expectThrow: true);
        // Nothing of the panel removes an invoice that is being sent; were it gone, the job still asks for a review.
        await Changed("it-is-gone", "p9", 9, () => w.EditAsync(async db =>
        {
            var id = w.Cases["p9"].InvoiceId;
            await db.InvoiceSubmissionAttempts.Where(x => x.InvoiceId == id).ExecuteDeleteAsync();
            await db.InvoicePartySnapshots.Where(x => x.InvoiceId == id).ExecuteDeleteAsync();
            await db.InvoiceLines.Where(x => x.InvoiceId == id).ExecuteDeleteAsync();
            await db.Invoices.Where(x => x.Id == id).ExecuteDeleteAsync();
        }));
        return w;
    }

    // The provider answers with a number or an ETTN another invoice holds: the invoice keeps the reference alone and waits for the
    // owner, also when the clash shows only at the second try or the invoice had moved on; it is never sent again.
    private async Task<World> SubmitIdentityConflicts()
    {
        var w = await SubmitWorld("TRENDYOL", [.. Unsent("q", 5), Invoiced("q9", InvoiceStatus.Completed)]);
        await w.ReadyAsync(Codes("q", 1, 5));
        await w.ChangeInvoiceAsync("q9", invoice => invoice.EttnUuid = Ettn(9));
        var taken = w.Cases["q9"].InvoiceNumber;
        await w.SubmitAsync("the-ettn-is-taken", "q1", Answers(Issued(1, ettn: Ettn(9))));
        await w.SubmitAsync("run-again", "q1", Answers(Issued(1)));
        await w.SubmitAsync("the-number-is-taken", "q2", Answers(Issued(2, invoiceNumber: taken)));
        await w.SubmitAsync("taken-after-a-failed-save", "q3", new() { Submits = [Issued(3, "the-provider-s-own-3", Ettn(9))], FailSaves = { [3] = () => new TimeoutException("golden") } });
        await w.SubmitAsync("the-conflict-cannot-be-saved", "q4", new() { Submits = [Issued(4, invoiceNumber: taken)], FailSaves = { [4] = () => new TimeoutException("golden") } }, expectThrow: true);
        var moved = Answers(Issued(5, ettn: Ettn(9)));
        moved.WhileSubmitting = () => w.ChangeInvoiceAsync("q5", invoice => { invoice.Status = InvoiceStatus.UnknownResult; invoice.Version++; });
        await w.SubmitAsync("taken-and-changed-meanwhile", "q5", moved);
        return w;
    }

    // The provider keeps the invoice under its own reference: a lasting warning of the connection, raised once, counted after, opened
    // again when it was closed; a warning that cannot be saved changes nothing of the submission.
    private async Task<World> SubmitUuidMismatch()
    {
        var w = await SubmitWorld("TRENDYOL", Unsent("r", 5));
        await w.ReadyAsync(Codes("r", 1, 5));
        await w.SubmitAsync("the-warning-cannot-be-saved", "r1", new() { Submits = [Issued(1, "the-provider-s-own-1")], FailSaves = { [4] = () => new DbUpdateException("golden: the database refused") } });
        await w.SubmitAsync("the-first-warning", "r2", Answers(Issued(2, "the-provider-s-own-2")));
        await w.SubmitAsync("the-second-warning", "r3", Answers(Issued(3, "the-provider-s-own-3")));
        await w.EditAsync(async db => (await db.OperationalIssues.SingleAsync(x => x.TenantId == w.TenantId)).Status = IssueStatus.Resolved);
        await w.SubmitAsync("a-closed-warning-opens-again", "r4", Answers(submission => AdapterResult<InvoiceSubmissionResult>.Success(new("the-provider-s-own-4", null, null, "ACCEPTED", null))));
        // The same UUID in another form is no mismatch.
        await w.SubmitAsync("the-uuid-in-capitals", "r5", Answers(submission => AdapterResult<InvoiceSubmissionResult>.Success(new(SentUuid(submission).ToUpperInvariant(), "GLD2030000000005", null, "ACCEPTED", null))));
        return w;
    }

    // Two workers on one submission, forced by what the other does while this one reads or sends: one request in every order.
    private async Task<World> SubmitTwoWorkers()
    {
        var w = await SubmitWorld("TRENDYOL", Unsent("t", 6));
        await w.ReadyAsync("t1", "t3", "t4", "t5");
        await w.ReadyAsync("t2", rows => rows.Invoice.IssuedAt = Start);
        await w.ReadyAsync("t6", rows => rows.Invoice.IssuedAt = Start.AddDays(-2));
        async Task Frozen(string label, string code, Func<Task> other, string reads = "NotInvoiced")
        {
            var port = new SubmitPorts { Reads = [Says(reads)], Submits = [Issued(9)] };
            port.WhileReading = _ => other();
            await w.SubmitAsync(label, code, port, expectThrow: true);
        }
        // The read's own save meets the package the other run moved; a read that says nothing (UNVERIFIED) saves no package, so the STARTED
        // save itself is what stops the request.
        await Frozen("woken-after-the-other-issued-it", "t1", () => w.SubmitAsync("the-other-worker-issues", "t1", Answers(Issued(1))));
        await Frozen("woken-with-the-day-s-stamp", "t2", () => w.SubmitAsync("the-other-worker-issues-it-the-same-day", "t2", new() { Reads = [Says("UNVERIFIED")], Submits = [Issued(2)] }), "UNVERIFIED");
        await Frozen("the-invoice-changed-before-the-request", "t3", () => w.BumpInvoiceAsync("t3"));
        var sending = Answers(Issued(4));
        sending.WhileSubmitting = () => w.SubmitAsync("the-other-worker-takes-over", "t4", Answers(Issued(4)));
        await w.SubmitAsync("the-request-is-on-its-way", "t4", sending);
        var refused = Answers(SubmitFails(AdapterErrorClass.Validation, "GOLDEN_REFUSED"));
        refused.WhileSubmitting = () => w.SubmitAsync("the-other-worker-takes-the-refused-one-over", "t5", Answers(Issued(5)));
        await w.SubmitAsync("the-refused-request-is-on-its-way", "t5", refused, expectThrow: true);
        // The other run's attempt is open and the invoice was stamped on an earlier day: the stop for the owner fails on the version too.
        await Frozen("woken-on-a-later-day-under-the-other-s-request", "t6", () => w.AddAttemptAsync("t6", 1, "STARTED", Start, null).ContinueWith(_ => w.BumpInvoiceAsync("t6"), TaskScheduler.Default).Unwrap(), "UNVERIFIED");
        return w;
    }

    // The worker stops while the request is on its way and the answer still comes: an issued invoice is stored all the same, as is an
    // open answer and (since 16 Dec 2026, by a second save: the first takes the job's own token) a refusal. Stopped before the request,
    // nothing is sent.
    private async Task<World> SubmitWorkerStops()
    {
        var w = await SubmitWorld("TRENDYOL", Unsent("v", 6));
        await w.ReadyAsync(Codes("v", 1, 6));
        async Task Stopped(string label, string code, Func<InvoiceSubmission, AdapterResult<InvoiceSubmissionResult>> answer)
        {
            var port = Answers(answer);
            port.WhileSubmitting = () => { port.StopWorker(); return Task.CompletedTask; };
            await w.SubmitAsync(label, code, port);
        }
        await Stopped("the-issued-invoice-is-stored", "v1", Issued(1));
        await Stopped("the-issued-invoice-and-its-warning-are-stored", "v2", Issued(2, "the-provider-s-own-2"));
        await Stopped("the-open-answer-is-stored", "v3", SubmitFails(AdapterErrorClass.Remote5xx, "GOLDEN_OPEN"));
        await Stopped("the-open-answer-s-reference-is-stored", "v4", SubmitFails(AdapterErrorClass.Remote5xx, "GOLDEN_OPEN", partial: submission => new(SentUuid(submission), null, null, "UNKNOWN", null)));
        await Stopped("the-refusal-is-stored", "v5", SubmitFails(AdapterErrorClass.Validation, "GOLDEN_REFUSED"));
        var reading = Answers(Issued(6));
        reading.WhileReading = _ => { reading.StopWorker(); return Task.CompletedTask; };
        await w.SubmitAsync("stopped-before-the-request", "v6", reading, expectThrow: true);
        return w;
    }

    // ---- the document ----

    private static SubmitPorts Document(Func<AdapterResult<RemoteInvoiceDocument>> answer) => new() { Documents = [answer] };

    private static Spec Documentless(string code, InvoiceStatus status = InvoiceStatus.Accepted, string? lastError = null) => new(code) { InvoiceStatus = status, InvoiceLastErrorCode = lastError, Pdf = false };

    // The document is stored with its file and the accepted invoice goes on to the marketplace; the same document again stores nothing
    // but a link it lacked; a retry keys its delivery; an invoice in review keeps its reason; a failed read is recorded.
    private async Task<World> DocumentFetch()
    {
        var w = await SubmitWorld("TRENDYOL", Documentless("w1", lastError: "EARLIER_ERROR"), Documentless("w2"), Documentless("w3", InvoiceStatus.MarketplaceFailed, "EARLIER_ERROR"),
            Documentless("w4", InvoiceStatus.ManualReview, "OWNER_REVIEW"), Documentless("w5"), Documentless("w6", InvoiceStatus.ManualReview, "OWNER_REVIEW"), Documentless("w7"), Documentless("w8"), Documentless("w9"));
        w.Run.Settings["FeatureFlags:ExternalWrites"] = w.Run.Settings["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = "true";
        await w.ChangeConnectionAsync(w.ConnectionId, connection => connection.SettingsJson = """{"ExternalWritesEnabled":true}""");
        await w.ChangeInvoiceAsync("w1", invoice => invoice.EttnUuid = Ettn(1));
        await w.FetchAsync("stored", "w1", Document(Pdf("document 1", fileName: "../outside/fatura 1.pdf")));
        await w.FetchAsync("the-same-document-again", "w1", Document(Pdf("document 1", "https://efaturam.example.test/permanent/another")));
        await w.FetchAsync("a-newer-document", "w1", Document(Pdf("document 1, newer")));
        await w.FetchAsync("stored-without-a-link", "w2", Document(Pdf("document 2", null)));
        await w.FetchAsync("the-link-comes-later", "w2", Document(Pdf("document 2")));
        await w.FetchAsync("a-retry-of-a-failed-delivery", "w3", Document(Pdf("document 3")), "\"deliveryRetryKey\":\"delivery-retry:manual:golden\"");
        await w.FetchAsync("a-failed-delivery-without-a-retry", "w3", Document(Pdf("document 3")));
        await w.FetchAsync("in-review", "w4", Document(Pdf("document 4")));
        await w.FetchAsync("in-review-again", "w4", Document(Pdf("document 4")));
        await w.FetchAsync("the-read-fails", "w5", Document(() =>
            AdapterResult<RemoteInvoiceDocument>.Failure(new(AdapterErrorClass.Remote5xx, "GOLDEN_DOCUMENT_UNREADABLE", "golden: unreadable", null, TimeSpan.FromSeconds(40), "remote-document-read"))));
        await w.FetchAsync("the-read-fails-in-review", "w6", Document(() => AdapterResult<RemoteInvoiceDocument>.Failure(new(AdapterErrorClass.NotFound, "GOLDEN_DOCUMENT_MISSING", "golden: missing", null, null, null))));
        await w.FetchAsync("the-file-cannot-be-stored", "w7", new() { Documents = [Pdf("document 7")], FileThrows = () => new IOException("golden: the disk is full") }, expectThrow: true);
        var changed = Document(Pdf("document 8"));
        changed.WhileFetching = () => w.BumpInvoiceAsync("w8");
        await w.FetchAsync("the-invoice-changed-meanwhile", "w8", changed, expectThrow: true);
        var stopped = Document(Pdf("document 9"));
        stopped.WhileFetching = () => { stopped.StopWorker(); return Task.CompletedTask; };
        await w.FetchAsync("the-worker-stopped-meanwhile", "w9", stopped, expectThrow: true);
        return w;
    }

    private async Task<World> DocumentFetchRefusals()
    {
        var w = await SubmitWorld("TRENDYOL", Documentless("x1"), Documentless("x2"), Documentless("x3", InvoiceStatus.Rejected));
        await w.ChangeInvoiceAsync("x2", invoice => invoice.ExternalReference = " ");
        await w.InvoiceJobAsync("another-connection", InvoicingJobTypes.InvoiceDocumentFetch, w.PayloadWithoutPackage("x1"), Document(Pdf("never read")), connectionId: w.ConnectionId);
        await w.FetchAsync("no-provider-reference", "x2", Document(Pdf("never read")));
        await w.InvoiceJobAsync("not-json", InvoicingJobTypes.InvoiceDocumentFetch, "{not json", Document(Pdf("never read")));
        await w.InvoiceJobAsync("not-an-object", InvoicingJobTypes.InvoiceDocumentFetch, "[]", Document(Pdf("never read")), expectThrow: true);
        await w.InvoiceJobAsync("no-such-invoice", InvoicingJobTypes.InvoiceDocumentFetch, $"{{\"invoiceId\":\"{w.TenantId}\"}}", Document(Pdf("never read")));
        // Whatever the invoice's status, its document is stored; only an accepted one goes on (pinned as it is).
        await w.FetchAsync("a-refused-invoice", "x3", Document(Pdf("document 3")));
        return w;
    }

    // ---- the stage probe ----

    private async Task<World> StageWorld(params Spec[] specs)
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", specs, providerEnvironment: "STAGE");
        await w.ChangeConnectionAsync(w.ProviderId, connection => connection.ExternalStoreId = "Ravencia - Ravencia");
        await w.ChangeConnectionAsync(w.ConnectionId, connection => connection.Environment = "STAGE");
        return w;
    }

    private static readonly string[] ProbedCapabilities = [InvoicingCapabilities.InvoiceSubmit, InvoicingCapabilities.InvoiceStatusRead, InvoicingCapabilities.InvoiceDocumentRead];

    // The probe sends, reads and fetches the document of one test invoice, each step only where it is still needed (the submission marked
    // as the probe's), then records the three capabilities it has, with the document's checksum.
    private async Task<World> StageProbeChain()
    {
        var w = await StageWorld(Unsent("y1"), Documentless("y2", InvoiceStatus.Submitted), Documentless("y3"), Invoiced("y4", InvoiceStatus.Accepted));
        await w.ReadyAsync("y1");
        await w.AddCapabilitiesAsync(w.ProviderId, ProbedCapabilities);
        await w.ProbeAsync("the-whole-chain", "y1", new() { Submits = [Issued(1)], Statuses = [RemoteAccepted], Documents = [Pdf("stage document 1")] });
        await w.ProbeAsync("run-again", "y1", new());
        await w.ProbeAsync("from-the-status-read", "y2", new() { Statuses = [RemoteAccepted], Documents = [Pdf("stage document 2")] });
        await w.EditAsync(db => db.PlatformCapabilities.Where(x => x.TenantId == w.TenantId && x.Code == InvoicingCapabilities.InvoiceStatusRead).ExecuteDeleteAsync());
        await w.ProbeAsync("from-the-document-with-one-capability-gone", "y3", new() { Documents = [Pdf("stage document 3")] });
        await w.ProbeAsync("nothing-left-to-do", "y4", new());
        return w;
    }

    // What ends a probe: not a stage connection, not the fixed test store, not an e-Archive of this connection; a step's own stop
    // (its result is the probe's); an invoice that is not accepted after the steps; a document that is not a PDF.
    private async Task<World> StageProbeStops()
    {
        var w = await StageWorld([.. Unsent("z", 9), Documentless("z10"), Documentless("z11"), Invoiced("z12", InvoiceStatus.ManualReview, "OWNER_REVIEW")]);
        foreach (var code in Codes("z", 1, 9)) await w.ReadyAsync(code, rows => { if (code == "z3") rows.Invoice.InvoiceType = "TEMELFATURA"; });
        await w.AddCapabilitiesAsync(w.ProviderId, ProbedCapabilities);
        await w.ChangeInvoiceAsync("z9", invoice => invoice.ExternalReference = "a-reference-without-a-submission");
        await w.ChangeConnectionAsync(w.ProviderId, connection => connection.Environment = "PRODUCTION");
        await w.ProbeAsync("a-production-connection", "z1", new());
        await w.ChangeConnectionAsync(w.ProviderId, connection => connection.Environment = "stage");
        await w.ChangeConnectionAsync(w.ProviderId, connection => connection.ExternalStoreId = "ravencia - ravencia");
        await w.ProbeAsync("another-test-store", "z1", new());
        await w.ChangeConnectionAsync(w.ProviderId, connection => connection.ExternalStoreId = "Ravencia - Ravencia");
        await w.InvoiceJobAsync("another-connection", InvoicingJobTypes.StageCapabilityProbe, w.PayloadWithoutPackage("z2"), new(), connectionId: w.ConnectionId);
        await w.ProbeAsync("an-e-invoice", "z3", new());
        await w.InvoiceJobAsync("no-such-invoice", InvoicingJobTypes.StageCapabilityProbe, $"{{\"invoiceId\":\"{w.TenantId}\"}}", new());
        await w.ProbeAsync("the-submission-is-refused", "z4", Answers(SubmitFails(AdapterErrorClass.Validation, "GOLDEN_REFUSED")));
        await w.ProbeAsync("the-submission-stays-open", "z5", new() { SubmitThrows = () => new HttpRequestException("golden: the answer was lost") });
        await w.ProbeAsync("the-marketplace-holds-an-invoice", "z6", Reading(Says("Invoiced")));
        await w.ProbeAsync("accepted-for-creation-and-still-pending", "z7", new() { Submits = [Issued(7)], Statuses = [RemotePending] });
        static AdapterResult<RemoteInvoiceDocument> Unreadable() => AdapterResult<RemoteInvoiceDocument>.Failure(GoldenMarketplace.Error(AdapterErrorClass.Remote5xx, "GOLDEN_DOCUMENT_UNREADABLE"));
        await w.ProbeAsync("the-document-cannot-be-read", "z8", new() { Submits = [Issued(8)], Statuses = [RemoteAccepted], Documents = [Unreadable] });
        await w.ProbeAsync("a-waiting-invoice-with-a-reference", "z9", new());
        await w.ProbeAsync("a-document-that-is-no-pdf", "z10", Document(() => AdapterResult<RemoteInvoiceDocument>.Success(new("XML", "application/xml", "fatura.xml", "<x/>"u8.ToArray(), null))));
        await w.ChangeInvoiceAsync("z11", invoice => invoice.ExternalReference = null);
        // The document step refuses (no reference) and its answer is not used: the probe ends as its own refusal.
        await w.ProbeAsync("the-document-step-s-refusal-is-dropped", "z11", new());
        await w.ProbeAsync("in-review", "z12", new());
        return w;
    }
}
