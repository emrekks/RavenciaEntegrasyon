using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The safety net for splitting InvoicingJobProcessor.DeliverSinglePackage (10 Dec 2026), the method that sends an issued invoice's
// link to a marketplace. Invented stores (one marketplace, one to seven invoices of one to two packages each) run through the
// MARKETPLACE_INVOICE_DELIVERY job of the invoicing processor on a real PostgreSQL with a scripted marketplace port and a
// provider port that must never be called (the real marketplaces and E-Faturam are never reached). Every step pins the job's
// result (or the exception it let out), every marketplace call with its idempotency key, flags and body (the link and its
// kind: E-Faturam's permanent URL for Trendyol, Hepsiburada and Shopify, the panel's document-bound link for n11, Pazarama and
// PTT AVM), what each SaveChanges held and whether it ran in a transaction, and how many times the job's clock was read; the
// end pins every row of the tenant (JobGolden.TablesAsync). The goldens were written by the code before the split and must not
// change. The panel link's protected token differs on every run and is masked.
// Not covered here: the reopened-package branches (a package the seller reopened after a cancelled invoice), the legacy
// payload-hash adoption of a state written before the identity key, a ManualReview invoice whose one-time Hepsiburada delivery
// is authorized, and the manual-order delivery job (other tests pin them).
[Collection("postgres-integration")]
public sealed partial class InvoiceDeliveryCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;

    private static readonly string[] ScenarioNames =
    [
        "trendyol-delivered", "trendyol-same-attempt-verified", "hepsiburada-delivered", "shopify-delivered", "n11-panel-link", "pazarama-panel-link", "pttavm-panel-link",
        "provider-link-refusals", "panel-link-setting", "trendyol-rejected", "trendyol-rate-limit-retry", "trendyol-unknown-recovery", "trendyol-unknown-decisions",
        "hepsiburada-unknown-readback", "hepsiburada-precheck-refusals", "trendyol-precheck-findings", "trendyol-confirmation-outcomes", "trendyol-already-delivered",
        "trendyol-stops", "trendyol-partial-return-delivers", "trendyol-multi-package", "trendyol-writes-closed", "trendyol-cancel-race", "trendyol-version-conflict",
        "trendyol-send-exceptions", "trendyol-identity-change", "trendyol-environment-mismatch", "hepsiburada-one-time", "trendyol-rejections", "n11-uncertain-resend",
        "pttavm-uncertain-read", "shopify-unknown-recovery"
    ];

    public static TheoryData<string> Scenarios => new(ScenarioNames);

    [PostgreSqlTheory]
    [MemberData(nameof(Scenarios))]
    public async Task AScenarioSendsAndStoresTheSameThings(string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var w = await Scenario(scenario);
        await w.MatchesAsync($"InvoiceDeliveries/{scenario}.golden.json");
    }

    private Task<World> Scenario(string scenario) => scenario switch
    {
        "trendyol-delivered" => TrendyolDelivered(),
        "trendyol-same-attempt-verified" => TrendyolSameAttemptVerified(),
        "hepsiburada-delivered" => HepsiburadaDelivered(),
        "shopify-delivered" => ShopifyDelivered(),
        "n11-panel-link" => N11PanelLink(),
        "pazarama-panel-link" => PazaramaPanelLink(),
        "pttavm-panel-link" => PttAvmPanelLink(),
        "provider-link-refusals" => ProviderLinkRefusals(),
        "panel-link-setting" => PanelLinkSetting(),
        "trendyol-rejected" => TrendyolRejected(),
        "trendyol-rate-limit-retry" => TrendyolRateLimitRetry(),
        "trendyol-unknown-recovery" => TrendyolUnknownRecovery(),
        "trendyol-unknown-decisions" => TrendyolUnknownDecisions(),
        "hepsiburada-unknown-readback" => HepsiburadaUnknownReadback(),
        "hepsiburada-precheck-refusals" => HepsiburadaPrecheckRefusals(),
        "trendyol-precheck-findings" => TrendyolPrecheckFindings(),
        "trendyol-confirmation-outcomes" => TrendyolConfirmationOutcomes(),
        "trendyol-already-delivered" => TrendyolAlreadyDelivered(),
        "trendyol-stops" => TrendyolStops(),
        "trendyol-partial-return-delivers" => TrendyolPartialReturnDelivers(),
        "trendyol-multi-package" => TrendyolMultiPackage(),
        "trendyol-writes-closed" => TrendyolWritesClosed(),
        "trendyol-cancel-race" => TrendyolCancelRace(),
        "trendyol-version-conflict" => TrendyolVersionConflict(),
        "trendyol-send-exceptions" => TrendyolSendExceptions(),
        "trendyol-identity-change" => TrendyolIdentityChange(),
        "trendyol-environment-mismatch" => TrendyolEnvironmentMismatch(),
        "hepsiburada-one-time" => HepsiburadaOneTime(),
        "trendyol-rejections" => TrendyolRejections(),
        "n11-uncertain-resend" => N11UncertainResend(),
        "pttavm-uncertain-read" => PttAvmUncertainRead(),
        "shopify-unknown-recovery" => ShopifyUnknownRecovery(),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null)
    };

    // ---- the answers the scripted marketplace gives ----

    private static Func<ExternalInvoiceDeliveryReference, AdapterResult<InvoiceDeliveryStatus>> Read(string raw, bool terminal = true, string? number = null, string? link = null, bool authoritative = false) =>
        _ => AdapterResult<InvoiceDeliveryStatus>.Success(new("remote-read", raw, terminal, number, link, authoritative));

    // The read after a send: the marketplace shows the invoice with the number and the link the panel asked about.
    private static Func<ExternalInvoiceDeliveryReference, AdapterResult<InvoiceDeliveryStatus>> Proof(string raw = "Invoiced") =>
        reference => AdapterResult<InvoiceDeliveryStatus>.Success(new(reference.ExternalReference, raw, true, reference.InvoiceNumber, reference.InvoiceLink));

    private static Func<ExternalInvoiceDeliveryReference, AdapterResult<InvoiceDeliveryStatus>> ReadFails(AdapterErrorClass errorClass, string code) =>
        _ => AdapterResult<InvoiceDeliveryStatus>.Failure(GoldenMarketplace.Error(errorClass, code));

    private static readonly Func<ExternalInvoiceDeliveryReference, AdapterResult<InvoiceDeliveryStatus>> Fresh = Read("NotInvoiced");

    private static readonly Func<ExternalInvoiceDeliveryReference, AdapterResult<InvoiceDeliveryStatus>> Unverified = Read("UNVERIFIED");

    private static readonly Func<ExternalInvoiceDeliveryReference, AdapterResult<InvoiceDeliveryStatus>> NoReadback = ReadFails(AdapterErrorClass.NotSupported, "GOLDEN_NO_DELIVERY_QUERY");

    private static Func<InvoiceDeliveryCommand, AdapterResult<InvoiceDeliveryResult>> Accept(string raw = "SUBMITTED") =>
        command => AdapterResult<InvoiceDeliveryResult>.Success(new(command.ExternalPackageId, raw));

    private static Func<InvoiceDeliveryCommand, AdapterResult<InvoiceDeliveryResult>> SendFails(AdapterErrorClass errorClass, string code) =>
        _ => AdapterResult<InvoiceDeliveryResult>.Failure(GoldenMarketplace.Error(errorClass, code));

    private static Func<InvoiceDeliveryCommand, AdapterResult<InvoiceDeliveryResult>> AcceptVerified(CaseIds ids, string? number = null) =>
        command => AdapterResult<InvoiceDeliveryResult>.Success(new(command.ExternalPackageId, "SUBMITTED", true, number ?? ids.InvoiceNumber, ids.PdfUrl));

    private static GoldenInvoicePorts Ports(Func<ExternalInvoiceDeliveryReference, AdapterResult<InvoiceDeliveryStatus>>[]? reads = null, Func<InvoiceDeliveryCommand, AdapterResult<InvoiceDeliveryResult>>[]? sends = null) =>
        new() { Reads = [.. reads ?? []], Sends = [.. sends ?? []] };

    private static GoldenInvoicePorts SendOnce() => Ports([Fresh, Proof()], [Accept()]);

    // ---- one marketplace each ----

    // E-Faturam's permanent URL is what Trendyol gets: a domestic order, a micro-export storefront order (its "micro" mark), and the
    // job run again once the delivery is confirmed (nothing is sent again).
    private async Task<World> TrendyolDelivered()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [new Spec("t1"), new Spec("t2") { StoreFront = "AZ" }]);
        await w.StepAsync("deliver-domestic", w.Payload("t1"), SendOnce());
        await w.StepAsync("deliver-again", w.Payload("t1"), Ports());
        await w.StepAsync("deliver-micro-export", w.Payload("t2"), SendOnce());
        return w;
    }

    // The adapter's answer already proves the invoice for the same attempt (SameAttemptVerified): no confirmation read follows. A
    // proof with another number is not one: the confirmation read decides.
    private async Task<World> TrendyolSameAttemptVerified()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [new Spec("v1"), new Spec("v2")]);
        await w.StepAsync("verified-by-the-send", w.Payload("v1"), Ports([Fresh], [AcceptVerified(w.Cases["v1"])]));
        await w.StepAsync("verified-for-another-number", w.Payload("v2"), Ports([Fresh, Proof()], [AcceptVerified(w.Cases["v2"], "OTHER-NUMBER")]));
        return w;
    }

    private async Task<World> HepsiburadaDelivered()
    {
        var w = await World.CreateAsync(fixture, "HEPSIBURADA", [new Spec("h1") { OrderNumber = "4480000999" }, new Spec("h2")]);
        await w.StepAsync("deliver", w.Payload("h1"), SendOnce());
        await w.StepAsync("deliver-and-read-back-by-number", w.Payload("h2"), Ports([Fresh, Read("Invoiced", true, w.Cases["h2"].InvoiceNumber)], [Accept()]));
        return w;
    }

    private async Task<World> ShopifyDelivered()
    {
        var w = await World.CreateAsync(fixture, "SHOPIFY", [new Spec("s1") { ExternalOrderId = "7000001" }, new Spec("s2") { ExternalOrderId = "gid://shopify/Order/7000002" }, new Spec("s3")]);
        await w.StepAsync("deliver-numeric-order-id", w.Payload("s1"), SendOnce());
        await w.StepAsync("deliver-gid-order-id", w.Payload("s2"), SendOnce());
        await w.StepAsync("deliver-order-id-without-gid", w.Payload("s3"), SendOnce());
        return w;
    }

    // n11 reads only the invoices sent through its API (UNVERIFIED) and takes a link ending in a document extension: it gets the
    // panel's document-bound link, which the delivery stores as a MARKETPLACE_DELIVERY document.
    private async Task<World> N11PanelLink()
    {
        var existing = $"{PublicBaseUrl}/api/v1/public/invoice-documents/EXISTINGTOKEN/content";
        var w = await World.CreateAsync(fixture, "N11", [
            new Spec("n1"), new Spec("n2") { Pdf = false }, new Spec("n3") { PanelDocumentUrl = existing }, new Spec("n4") { PanelDocumentUrl = "https://panel.example.test/other/path" },
            new Spec("n5") { PackageInvoiceStatus = MarketplaceInvoiceStatus.Invoiced }]);
        await w.StepAsync("deliver-new-panel-link", w.Payload("n1"), Ports([Unverified, NoReadback], [Accept()]));
        await w.StepAsync("submitted-waits-for-the-order-read", w.Payload("n1"), Ports());
        await w.StepAsync("no-pdf-no-link", w.Payload("n2"), Ports());
        await w.StepAsync("deliver-existing-panel-link", w.Payload("n3"), Ports([Unverified, Proof()], [Accept()]));
        await w.StepAsync("existing-link-of-another-shape", w.Payload("n4"), Ports());
        await w.StepAsync("an-invoice-is-already-shown", w.Payload("n5"), Ports([Unverified]));
        return w;
    }

    private async Task<World> PazaramaPanelLink()
    {
        var w = await World.CreateAsync(fixture, "PAZARAMA", [new Spec("z1") { CustomerSnapshot = "{\"pazaramaOrderId\":\"pz-order-1\"}" }, new Spec("z2") { CustomerSnapshot = "not json" }]);
        await w.StepAsync("deliver", w.Payload("z1"), Ports([Unverified, NoReadback], [Accept()]));
        await w.StepAsync("deliver-without-the-order-guid", w.Payload("z2"), Ports([Unverified, NoReadback], [Accept()]));
        return w;
    }

    // PTT AVM attaches the invoice to the order lines that were not cancelled.
    private async Task<World> PttAvmPanelLink()
    {
        var w = await World.CreateAsync(fixture, "PTTAVM", [new Spec("p1") { Lines = [("L2", 1m, 1m), ("L1", 1m, 0m), ("L3", 2m, 1m)] }]);
        await w.StepAsync("deliver", w.Payload("p1"), Ports([Unverified, Proof()], [Accept()]));
        return w;
    }

    // E-Faturam's URL missing or unusable: nothing is sent and the panel link is not put in its place; once the URL is there again
    // the owner's resend sends it.
    private async Task<World> ProviderLinkRefusals()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [
            new Spec("r1") { PdfUrl = "" }, new Spec("r2") { PdfUrl = "http://efaturam.example.test/documents/r2/invoice" }, new Spec("r3") { Pdf = false },
            new Spec("r4") { PdfUrl = "https://efaturam.example.test:8443/documents/r4/invoice" }]);
        await w.StepAsync("url-missing", w.Payload("r1"), Ports([Fresh]));
        await w.StepAsync("url-not-https", w.Payload("r2"), Ports([Fresh]));
        await w.StepAsync("no-document", w.Payload("r3"), Ports([Fresh]));
        await w.StepAsync("url-with-a-port", w.Payload("r4"), Ports([Fresh]));
        await w.StepAsync("url-back-resend", w.Payload("r1"), SendOnce(), setup: () => w.EditAsync(async db =>
            await db.InvoiceDocuments.Where(x => x.TenantId == w.TenantId && x.InvoiceId == w.Cases["r1"].InvoiceId).ExecuteUpdateAsync(set => set.SetProperty(x => x.PermanentUrl, ProviderUrl("r1")))));
        return w;
    }

    // The setting says Panel: even Trendyol gets the panel's link.
    private async Task<World> PanelLinkSetting()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [new Spec("l1")], invoiceLinkSetting: "Panel");
        await w.StepAsync("deliver", w.Payload("l1"), SendOnce());
        return w;
    }

    private async Task<World> TrendyolRejected()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [new Spec("x1")]);
        await w.StepAsync("refused", w.Payload("x1"), Ports([Fresh], [SendFails(AdapterErrorClass.Validation, "TRENDYOL_INVOICE_LINK_BODY_INVALID")]));
        await w.StepAsync("refused-delivery-stays-refused", w.Payload("x1"), Ports());
        return w;
    }

    // A rate limit refuses the request before it runs: retried under the same key, then delivered.
    private async Task<World> TrendyolRateLimitRetry()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [new Spec("y1")]);
        await w.StepAsync("rate-limited", w.Payload("y1"), Ports([Fresh], [SendFails(AdapterErrorClass.RateLimit, "TRENDYOL_RATE_LIMITED")]));
        await w.StepAsync("retried", w.Payload("y1"), SendOnce(), setup: () => { w.Clock.Advance(TimeSpan.FromSeconds(30)); return Task.CompletedTask; });
        return w;
    }

    // A server error after the request: the delivery is uncertain and waits for the order read; once the read shows no invoice, it is sent again.
    private async Task<World> TrendyolUnknownRecovery()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [new Spec("u1")]);
        await w.StepAsync("unknown", w.Payload("u1"), Ports([Fresh], [SendFails(AdapterErrorClass.Remote5xx, "TRENDYOL_5XX")]));
        await w.StepAsync("waits-for-the-order-read", w.Payload("u1"), Ports());
        await w.StepAsync("read-shows-no-invoice-sent-again", w.Payload("u1"), SendOnce(), setup: () => w.EditAsync(async db =>
            await db.ShipmentPackages.Where(x => x.TenantId == w.TenantId && x.Id == w.Cases["u1"].PackageIds[0]).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.MarketplaceInvoiceStatus, MarketplaceInvoiceStatus.NotInvoiced).SetProperty(x => x.MarketplaceInvoiceObservedAt, Start.AddDays(1)).SetProperty(x => x.Version, x => x.Version + 1))));
        return w;
    }

    // The order read after an uncertain delivery decides: this invoice there, another one, a refusal, none, nothing clear, and a crash after STARTED.
    private async Task<World> TrendyolUnknownDecisions()
    {
        var observed = Start.AddMinutes(-30);
        Spec Uncertain(string code, MarketplaceInvoiceStatus shown, string? number = null, string? state = "UNKNOWN") =>
            new(code) { State = state, StateReference = $"PKG-{code}", PackageInvoiceStatus = shown, PackageObservedAt = observed, PackageInvoiceNumber = number };
        var w = await World.CreateAsync(fixture, "TRENDYOL", [
            Uncertain("d1", MarketplaceInvoiceStatus.Invoiced, NumberOf(1)), Uncertain("d2", MarketplaceInvoiceStatus.Invoiced, "ANOTHER-NUMBER"), Uncertain("d3", MarketplaceInvoiceStatus.Rejected),
            Uncertain("d4", MarketplaceInvoiceStatus.NotInvoiced), Uncertain("d5", MarketplaceInvoiceStatus.Unknown), Uncertain("d6", MarketplaceInvoiceStatus.NotInvoiced, state: "STARTED")]);
        await w.StepAsync("shows-this-invoice", w.Payload("d1"), Ports());
        await w.StepAsync("shows-another-invoice", w.Payload("d2"), Ports());
        await w.StepAsync("shows-a-refusal", w.Payload("d3"), Ports());
        await w.StepAsync("shows-no-invoice", w.Payload("d4"), SendOnce());
        await w.StepAsync("shows-nothing-clear", w.Payload("d5"), Ports());
        await w.StepAsync("crashed-after-started", w.Payload("d6"), Ports());
        return w;
    }

    // Hepsiburada reads the order live before it decides on an uncertain delivery.
    private async Task<World> HepsiburadaUnknownReadback()
    {
        Spec Uncertain(string code, string? error = null, int failures = 0, InvoiceStatus status = InvoiceStatus.MarketplacePending, string? lastError = null) =>
            new(code) { State = "UNKNOWN", StateReference = $"PKG-{code}", StateError = error, RemoteErrorAttempts = failures, InvoiceStatus = status, InvoiceLastErrorCode = lastError };
        var w = await World.CreateAsync(fixture, "HEPSIBURADA", [
            Uncertain("b1"), Uncertain("b2", InvoiceDeliveryRecoveryPolicy.HepsiburadaAcceptedButReadbackMissingErrorCode), Uncertain("b3", failures: 3),
            Uncertain("b4", failures: 3, lastError: InvoiceMarketplaceRetryPolicy.RepeatedRemoteFailure), Uncertain("b5"), Uncertain("b6")]);
        await w.StepAsync("status-unknown-waits", w.Payload("b1"), Ports([Read("Unknown")]));
        await w.StepAsync("accepted-and-now-shown", w.Payload("b2"), Ports([Read("Invoiced")]));
        await w.StepAsync("third-server-error-goes-to-review", w.Payload("b3"), Ports([Fresh]));
        await w.StepAsync("owner-resend-after-repeated-errors", w.Payload("b4", extra: "\"manualDeliveryRetry\":true"), Ports([Fresh, Fresh, Proof()], [Accept()]));
        await w.StepAsync("no-invoice-sent-again", w.Payload("b5"), Ports([Fresh, Fresh, Proof()], [Accept()]));
        await w.StepAsync("readback-fails", w.Payload("b6"), Ports([ReadFails(AdapterErrorClass.Remote5xx, "HB_5XX")]));
        return w;
    }

    private async Task<World> HepsiburadaPrecheckRefusals()
    {
        var w = await World.CreateAsync(fixture, "HEPSIBURADA", [new Spec("c1"), new Spec("c2")]);
        await w.StepAsync("line-invoice-info-missing", w.Payload("c1"), Ports([ReadFails(AdapterErrorClass.ContractViolation, HepsiburadaInvoiceInfoPolicy.LineInvoiceInfoMissingCode)]));
        await w.StepAsync("precheck-fails", w.Payload("c2"), Ports([ReadFails(AdapterErrorClass.Remote5xx, "HB_5XX")]));
        return w;
    }

    // What the read right before the send finds: this invoice already there, another one, a status that is no answer, an invoice marked uploaded by hand.
    private async Task<World> TrendyolPrecheckFindings()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [
            new Spec("f1"), new Spec("f2"), new Spec("f3"), new Spec("f4") { ManualInvoiceStatus = "UPLOADED" }, new Spec("f5"), new Spec("f6"), new Spec("f7")]);
        await w.StepAsync("already-delivered-with-proof", w.Payload("f1"), Ports([Read("Invoiced", true, w.Cases["f1"].InvoiceNumber, w.Cases["f1"].PdfUrl)]));
        await w.StepAsync("another-invoice-there", w.Payload("f2"), Ports([Read("Invoiced", true, "OTHER-NO", "https://other.example.test/x")]));
        await w.StepAsync("no-clear-status", w.Payload("f3"), Ports([Read("SomethingElse")]));
        await w.StepAsync("marked-uploaded-by-hand", w.Payload("f4"), Ports());
        await w.StepAsync("precheck-rate-limited", w.Payload("f5"), Ports([ReadFails(AdapterErrorClass.RateLimit, "TRENDYOL_RATE_LIMITED")]));
        await w.StepAsync("a-document-is-in-process", w.Payload("f6"), Ports([Read("Received", false)]));
        await w.StepAsync("a-refusal-is-shown", w.Payload("f7"), Ports([Read("Rejected")]));
        return w;
    }

    // What the read after the send says, and the runs that follow it.
    private async Task<World> TrendyolConfirmationOutcomes()
    {
        Spec Plain(string code, InvoiceStatus status = InvoiceStatus.MarketplacePending, string? state = null, string? reference = null) =>
            new(code) { InvoiceStatus = status, State = state, StateReference = reference ?? (state is null ? null : $"PKG-{code}") };
        var w = await World.CreateAsync(fixture, "TRENDYOL", [
            Plain("k1"), Plain("k2"), Plain("k3"), Plain("k4"), Plain("k5"), Plain("k6"), Plain("k7"), Plain("k8"),
            Plain("k9", state: "SUBMITTED", reference: ""), Plain("k10", InvoiceStatus.Accepted, "CONFIRMATION_RETRYABLE"), Plain("k11", InvoiceStatus.Submitted, "CONFIRMATION_RETRYABLE")]);
        await w.StepAsync("no-delivery-query", w.Payload("k1"), Ports([Fresh, NoReadback], [Accept()]));
        await w.StepAsync("submitted-waits-for-the-order-read", w.Payload("k1"), Ports());
        await w.StepAsync("confirmation-read-fails", w.Payload("k2"), Ports([Fresh, ReadFails(AdapterErrorClass.Remote5xx, "TRENDYOL_5XX")], [Accept()]));
        await w.StepAsync("confirmation-repeated", w.Payload("k2"), Ports([Proof()]));
        await w.StepAsync("still-processing", w.Payload("k3"), Ports([Fresh, Read("Pending", false)], [Accept()]));
        await w.StepAsync("refused-by-the-marketplace", w.Payload("k4"), Ports([Fresh, Read("Rejected")], [Accept()]));
        await w.StepAsync("generic-invoiced-without-proof", w.Payload("k5"), Ports([Fresh, Read("Invoiced")], [Accept()]));
        await w.StepAsync("another-invoice-in-the-metafields", w.Payload("k6"), Ports([Fresh, Read("INVOICE_MISMATCH")], [Accept()]));
        await w.StepAsync("confirmation-says-not-invoiced", w.Payload("k7"), Ports([Fresh, Fresh], [Accept()]));
        await w.StepAsync("confirmation-says-unverified", w.Payload("k8"), Ports([Fresh, Unverified], [Accept()]));
        await w.StepAsync("submitted-without-reference", w.Payload("k9"), Ports());
        await w.StepAsync("confirmation-retry-moves-the-invoice-back", w.Payload("k10"), Ports([Proof()]));
        await w.StepAsync("confirmation-retry-of-a-submitted-invoice", w.Payload("k11"), Ports([Proof()]));
        return w;
    }

    private async Task<World> TrendyolAlreadyDelivered()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [
            new Spec("a1") { InvoiceStatus = InvoiceStatus.Completed, State = "CONFIRMED", StateReference = "PKG-a1", StateLink = ProviderUrl("a1") },
            new Spec("a2") { InvoiceStatus = InvoiceStatus.Completed },
            new Spec("a3") { InvoiceStatus = InvoiceStatus.Completed, State = "RETRYABLE_FAILURE", StateReference = "PKG-a3" }]);
        await w.StepAsync("confirmed-nothing-is-sent", w.Payload("a1"), Ports());
        await w.StepAsync("completed-without-a-delivery-record", w.Payload("a2"), Ports());
        await w.StepAsync("completed-with-an-unconfirmed-record", w.Payload("a3"), Ports());
        return w;
    }

    // The stops before anything is read: the invoice's own status, the order cancelled as a whole, a link in removal, a refused delivery.
    private async Task<World> TrendyolStops()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [
            new Spec("e1") { InvoiceStatus = InvoiceStatus.AdjustmentRequired }, new Spec("e2") { InvoiceStatus = InvoiceStatus.Cancelled }, new Spec("e3") { InvoiceStatus = InvoiceStatus.Rejected },
            new Spec("e4") { InvoiceStatus = InvoiceStatus.ManualReview }, new Spec("e5") { OrderStatus = "CANCELLED" }, new Spec("e6") { State = "REVOCATION_REQUIRED", StateReference = "PKG-e6" },
            new Spec("e7") { State = "LINK_REMOVED", StateReference = "PKG-e7" }, new Spec("e8") { State = "FAILED", StateReference = "PKG-e8", StateError = "TRENDYOL_INVOICE_LINK_BODY_INVALID" },
            new Spec("e9") { InvoiceStatus = InvoiceStatus.ManualReview, InvoiceLastErrorCode = "PLATFORM_INVOICE_ALREADY_PRESENT" }]);
        foreach (var code in new[] { "e1", "e2", "e3", "e4", "e5", "e6", "e7", "e8" })
            await w.StepAsync($"stop-{code}", w.Payload(code), Ports());
        await w.StepAsync("review-is-not-left-by-an-owner-retry-flag", w.Payload("e9", extra: "\"manualDeliveryRetry\":true"), Ports());
        return w;
    }

    // An order partly returned or partly cancelled still gets its invoice's link; so does one returned as a whole (only the invoice's own status stops a delivery).
    private async Task<World> TrendyolPartialReturnDelivers()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [new Spec("q1") { OrderStatus = "PARTIALLY_RETURNED" }, new Spec("q2") { OrderStatus = "PARTIALLY_CANCELLED" }, new Spec("q3") { OrderStatus = "RETURNED" }]);
        await w.StepAsync("partially-returned", w.Payload("q1"), SendOnce());
        await w.StepAsync("partially-cancelled", w.Payload("q2"), SendOnce());
        await w.StepAsync("returned-as-a-whole", w.Payload("q3"), SendOnce());
        return w;
    }

    // Two packages of one order: one named by the job, both by an invoice without a package, one by an invoice bound to its package, and a refusal of the second.
    private async Task<World> TrendyolMultiPackage()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [
            new Spec("m1") { Packages = 2 }, new Spec("m2") { Packages = 2 }, new Spec("m3") { Packages = 2, InvoiceOnFirstPackage = true }, new Spec("m4") { Packages = 2 }]);
        await w.StepAsync("second-package-only", w.Payload("m1", 1), SendOnce());
        await w.StepAsync("first-package-after-it", w.Payload("m1", 0), SendOnce());
        await w.StepAsync("both-packages-of-an-invoice-without-package", w.PayloadWithoutPackage("m2"), Ports([Fresh, Proof(), Fresh, Proof()], [Accept(), Accept()]));
        await w.StepAsync("invoice-bound-to-its-package", w.PayloadWithoutPackage("m3"), SendOnce());
        await w.StepAsync("second-package-refused", w.PayloadWithoutPackage("m4"), Ports([Fresh, Proof(), Fresh], [Accept(), SendFails(AdapterErrorClass.Validation, "TRENDYOL_INVOICE_LINK_BODY_INVALID")]));
        return w;
    }

    // The connection's write switches are closed: the adapter refuses the send and says so; a refusal of this class is final for the delivery.
    private async Task<World> TrendyolWritesClosed()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [new Spec("o1")]);
        await w.StepAsync("writes-closed", w.Payload("o1"), Ports([Fresh], [SendFails(AdapterErrorClass.NotSupported, "EXTERNAL_WRITES_DISABLED")]));
        await w.StepAsync("writes-closed-again", w.Payload("o1"), Ports());
        return w;
    }

    // The owner cancels the invoice while its delivery runs: before the send (nothing is sent), during the send (the link is marked for removal once the
    // cancellation ended; a pending one marks it itself) and during a refused send.
    private async Task<World> TrendyolCancelRace()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [new Spec("g1"), new Spec("g2"), new Spec("g3"), new Spec("g4")]);
        Task Set(string code, InvoiceStatus status) => w.EditAsync(async db => await db.Invoices.Where(x => x.TenantId == w.TenantId && x.Id == w.Cases[code].InvoiceId)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, status).SetProperty(x => x.Version, x => x.Version + 1)));
        var before = Ports([Fresh], [Accept()]);
        before.WhileReading = _ => Set("g1", InvoiceStatus.CancellationPending);
        await w.StepAsync("cancelled-before-the-send", w.Payload("g1"), before);
        var during = Ports([Fresh], [Accept()]);
        during.WhileSending = () => Set("g2", InvoiceStatus.Cancelled);
        await w.StepAsync("cancelled-during-the-send", w.Payload("g2"), during);
        var pending = Ports([Fresh], [Accept()]);
        pending.WhileSending = () => Set("g3", InvoiceStatus.CancellationPending);
        await w.StepAsync("cancelling-during-the-send", w.Payload("g3"), pending);
        var refused = Ports([Fresh], [SendFails(AdapterErrorClass.Validation, "TRENDYOL_INVOICE_LINK_BODY_INVALID")]);
        refused.WhileSending = () => Set("g4", InvoiceStatus.Cancelled);
        await w.StepAsync("cancelled-during-a-refused-send", w.Payload("g4"), refused);
        return w;
    }

    // Another writer changes the invoice or the package while the job holds its copy: the save fails with a concurrency exception and the job lets it out.
    private async Task<World> TrendyolVersionConflict()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [new Spec("w1"), new Spec("w2"), new Spec("w3")]);
        Task BumpInvoice(string code) => w.EditAsync(async db => await db.Invoices.Where(x => x.TenantId == w.TenantId && x.Id == w.Cases[code].InvoiceId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Version, x => x.Version + 1)));
        var sending = Ports([Fresh], [Accept()]);
        sending.WhileSending = () => BumpInvoice("w1");
        await w.StepAsync("invoice-changed-during-the-send", w.Payload("w1"), sending, expectThrow: true);
        var packageRead = Ports([Fresh], [Accept()]);
        packageRead.WhileReading = _ => w.EditAsync(async db => await db.ShipmentPackages.Where(x => x.TenantId == w.TenantId && x.Id == w.Cases["w2"].PackageIds[0])
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Version, x => x.Version + 1)));
        await w.StepAsync("package-changed-during-the-read", w.Payload("w2"), packageRead, expectThrow: true);
        var refused = Ports([Fresh], [SendFails(AdapterErrorClass.Validation, "TRENDYOL_INVOICE_LINK_BODY_INVALID")]);
        refused.WhileSending = () => BumpInvoice("w3");
        await w.StepAsync("invoice-changed-during-a-refused-send", w.Payload("w3"), refused, expectThrow: true);
        return w;
    }

    // A send that times out, one that throws, one cut by the job's own cancellation.
    private async Task<World> TrendyolSendExceptions()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [new Spec("z1"), new Spec("z2"), new Spec("z3")]);
        var timeout = Ports([Fresh]);
        timeout.SendThrows = () => new OperationCanceledException("golden: timeout");
        await w.StepAsync("timeout", w.Payload("z1"), timeout);
        var broken = Ports([Fresh]);
        broken.SendThrows = () => new InvalidOperationException("golden: broken");
        await w.StepAsync("exception", w.Payload("z2"), broken);
        using var cancellation = new CancellationTokenSource();
        var cancelled = Ports([Fresh]);
        cancelled.SendThrows = () =>
        {
            cancellation.Cancel();
            return new OperationCanceledException(cancellation.Token);
        };
        await w.StepAsync("job-cancelled", w.Payload("z3"), cancelled, expectThrow: true, cancellationToken: cancellation.Token);
        return w;
    }

    // An earlier delivery of the package is on record under another invoice number: the delivery stops in review; the owner's resend (or a revoked record) takes the new identity.
    private async Task<World> TrendyolIdentityChange()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [
            new Spec("i1") { State = "RETRYABLE_FAILURE", StateReference = "PKG-i1", StateOtherIdentity = true, StateLink = ProviderUrl("i1") },
            new Spec("i2") { State = "RETRYABLE_FAILURE", StateReference = "PKG-i2", StateOtherIdentity = true, StateLink = ProviderUrl("i2"), InvoiceLastErrorCode = InvoiceMarketplaceRetryPolicy.DeliveryIdentityChanged },
            new Spec("i3") { State = "REVOKED", StateReference = "PKG-i3", StateOtherIdentity = true }]);
        await w.StepAsync("identity-changed-stops", w.Payload("i1"), Ports([Fresh]));
        await w.StepAsync("owner-resend-takes-the-new-identity", w.Payload("i2", extra: "\"manualDeliveryRetry\":true"), SendOnce());
        await w.StepAsync("revoked-record-is-sent-again", w.Payload("i3"), SendOnce());
        return w;
    }

    private async Task<World> TrendyolEnvironmentMismatch()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [new Spec("n1")], providerEnvironment: "STAGE");
        await w.StepAsync("stage-provider-production-marketplace", w.Payload("n1"), Ports([Fresh]));
        return w;
    }

    // The one-time Hepsiburada delivery the owner authorized for one fixed invoice (a stage document), and the same request for an order that is not the target.
    private async Task<World> HepsiburadaOneTime()
    {
        var invoiceId = Guid.Parse("01a125c4-a478-74a8-8865-943228b09515");
        var w = await World.CreateAsync(fixture, "HEPSIBURADA", [
            new Spec("ot1") { OrderNumber = "4030000001", InvoiceId = invoiceId, InvoiceStatus = InvoiceStatus.MarketplaceFailed, InvoiceLastErrorCode = InvoiceMarketplaceRetryPolicy.RepeatedRemoteFailure }, new Spec("ot2")], providerEnvironment: "STAGE");
        var sourceJobId = w.Run.NewId();
        w.Run.Known[sourceJobId] = "source-job";
        await w.EditAsync(db =>
        {
            db.IntegrationJobs.Add(new IntegrationJob
            {
                Id = sourceJobId,
                TenantId = w.TenantId,
                ConnectionId = w.ConnectionId,
                JobType = InvoicingJobTypes.MarketplaceDelivery,
                PayloadJson = w.Payload("ot1"),
                PayloadVersion = 1,
                PayloadHash = "h",
                JobDedupKey = "golden-one-time-source",
                EffectIdempotencyKey = "golden-one-time-source",
                Status = JobStatus.ManualReview,
                AvailableAt = Start,
                CorrelationId = "golden",
                CreatedAt = Start,
                Version = 1,
                LastErrorCode = InvoiceMarketplaceRetryPolicy.RepeatedRemoteFailure
            }.Stamped());
            return Task.CompletedTask;
        });
        string OneTime(string order) => $"\"oneTimeInvoiceDelivery\":{{\"orderNumber\":\"{order}\",\"sourceJobId\":\"{sourceJobId}\"}}";
        await w.StepAsync("authorized-stage-document", w.Payload("ot1", extra: OneTime("4030000001")), SendOnce());
        await w.StepAsync("order-is-not-a-target", w.Payload("ot2", extra: OneTime("4030000002")), Ports());
        return w;
    }

    // The refusals that stop the delivery without naming a cause: a package of another order, one that does not exist, an invoice that does not exist, a request that cannot be read.
    private async Task<World> TrendyolRejections()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [new Spec("j1"), new Spec("j2")]);
        var other = w.Cases["j2"].PackageIds[0];
        await w.StepAsync("package-of-another-order", $"{{\"invoiceId\":\"{w.Cases["j1"].InvoiceId}\",\"packageId\":\"{other}\"}}", Ports());
        await w.StepAsync("package-does-not-exist", $"{{\"invoiceId\":\"{w.Cases["j1"].InvoiceId}\",\"packageId\":\"{Guid.CreateVersion7(Start.AddDays(5))}\"}}", Ports());
        await w.StepAsync("invoice-does-not-exist", $"{{\"invoiceId\":\"{Guid.CreateVersion7(Start.AddDays(6))}\",\"packageId\":\"{other}\"}}", Ports());
        await w.StepAsync("one-time-request-cannot-be-read", w.Payload("j1", extra: "\"oneTimeInvoiceDelivery\":{\"orderNumber\":4}"), Ports());
        return w;
    }

    // n11, Pazarama and PTT AVM send an uncertain delivery again on the automatic schedule (a resend replaces the link): scheduled, too early, due, owner-asked, used up.
    private async Task<World> N11UncertainResend()
    {
        var panel = $"{PublicBaseUrl}/api/v1/public/invoice-documents/KNOWNTOKEN/content";
        var w = await World.CreateAsync(fixture, "N11", [
            new Spec("w1"), new Spec("w2") { State = "UNKNOWN", StateReference = "PKG-w2", StateLink = panel, PanelDocumentUrl = panel, DeliveryRetryAttempts = 5 },
            new Spec("w3") { DeliveryRetryAttempts = 5 },
            new Spec("w4") { State = "UNKNOWN", StateReference = "PKG-w4", StateLink = panel, PanelDocumentUrl = panel, StateError = InvoiceDeliveryAutoRetryPolicy.OwnerRetryCode }]);
        await w.StepAsync("send-is-uncertain", w.Payload("w1"), Ports([Unverified], [SendFails(AdapterErrorClass.Remote5xx, "N11_5XX")]));
        await w.StepAsync("too-early-to-resend", w.Payload("w1"), Ports());
        await w.StepAsync("due-resend", w.Payload("w1"), Ports([Unverified, Proof()], [Accept()]), setup: () => { w.Clock.Advance(TimeSpan.FromMinutes(20)); return Task.CompletedTask; });
        await w.StepAsync("resends-used-up", w.Payload("w2"), Ports());
        await w.StepAsync("send-is-uncertain-and-used-up", w.Payload("w3"), Ports([Unverified], [SendFails(AdapterErrorClass.TransientNetwork, "N11_TIMEOUT")]));
        await w.StepAsync("owner-asked-resend", w.Payload("w4"), Ports([Unverified, Proof()], [Accept()]));
        return w;
    }

    // PTT AVM reads the order per line before it decides on an uncertain delivery.
    private async Task<World> PttAvmUncertainRead()
    {
        var panel = $"{PublicBaseUrl}/api/v1/public/invoice-documents/KNOWNTOKEN/content";
        Spec Uncertain(string code) => new(code) { State = "UNKNOWN", StateReference = $"PKG-{code}", StateLink = panel, PanelDocumentUrl = panel, Lines = [("L1", 1m, 0m)] };
        var w = await World.CreateAsync(fixture, "PTTAVM", [Uncertain("k1"), Uncertain("k2"), Uncertain("k3")]);
        await w.StepAsync("read-shows-the-invoice", w.Payload("k1"), Ports([Read("Invoiced")]));
        await w.StepAsync("read-shows-none-sent-again", w.Payload("k2"), Ports([Read("NotInvoiced"), Unverified, Proof()], [Accept()]));
        await w.StepAsync("read-fails", w.Payload("k3"), Ports([ReadFails(AdapterErrorClass.Remote5xx, "PTT_5XX")]));
        return w;
    }

    // Shopify reads the order's metafields back before it decides on an uncertain delivery.
    private async Task<World> ShopifyUnknownRecovery()
    {
        Spec Uncertain(string code, string state = "UNKNOWN") => new(code) { ExternalOrderId = $"700{code[^1]}", State = state, StateReference = $"PKG-{code}", StateLink = ProviderUrl(code) };
        var w = await World.CreateAsync(fixture, "SHOPIFY", [Uncertain("a1"), Uncertain("a2"), Uncertain("a3"), Uncertain("a4"), Uncertain("a5", "SUBMITTED")]);
        await w.StepAsync("readback-proves-it", w.Payload("a1"), Ports([Proof()]));
        await w.StepAsync("readback-shows-none", w.Payload("a2"), Ports([Fresh]));
        await w.StepAsync("readback-shows-another-invoice", w.Payload("a3"), Ports([Read("Invoiced", true, "ANOTHER-NUMBER", "https://other.example.test/x")]));
        await w.StepAsync("readback-fails", w.Payload("a4"), Ports([ReadFails(AdapterErrorClass.Remote5xx, "SHOPIFY_5XX")]));
        await w.StepAsync("submitted-is-confirmed", w.Payload("a5"), Ports([Proof()]));
        return w;
    }
}
