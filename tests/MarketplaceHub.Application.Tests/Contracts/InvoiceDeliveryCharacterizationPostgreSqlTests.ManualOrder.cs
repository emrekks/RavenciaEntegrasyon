using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The safety net for moving the manual-order delivery out of InvoicingJobProcessor (slice I-e, 16 Dec 2026): the
// MANUAL_ORDER_INVOICE_DELIVERY job, which sends a document the owner uploaded for an order (not a panel invoice) to the
// order's marketplace. Invented stores (one marketplace, a few orders with one package and one uploaded document each)
// run through the invoicing processor on a real PostgreSQL with the scripted marketplace port of the delivery
// characterization (the real marketplaces are never reached; the provider port must never be called). Every step pins
// the job's result, every marketplace call with its idempotency key, flags and body (the request hash too: it holds no id),
// what each SaveChanges held and whether it ran in a transaction, and how many times the job's clock was read; the end pins
// every row of the tenant. The goldens were written by the code before the move and must not change.
public sealed partial class InvoiceDeliveryCharacterizationPostgreSqlTests
{
    private static readonly string[] ManualScenarioNames =
    [
        "trendyol-delivered", "hepsiburada-delivered", "shopify-delivered", "n11-delivered", "pazarama-delivered", "pttavm-delivered",
        "n11-local-invoice-and-plain-reads", "payload-and-record-refusals", "stops-before-the-read", "unsupported-platform", "trendyol-precheck",
        "trendyol-send-outcomes", "trendyol-readback"
    ];

    public static TheoryData<string> ManualScenarios => new(ManualScenarioNames);

    [PostgreSqlTheory]
    [MemberData(nameof(ManualScenarios))]
    public async Task AManualOrderScenarioSendsAndStoresTheSameThings(string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var w = await ManualScenario(scenario);
        await w.MatchesAsync($"ManualOrderInvoiceDeliveries/{scenario}.golden.json");
    }

    private Task<ManualWorld> ManualScenario(string scenario) => scenario switch
    {
        "trendyol-delivered" => ManualTrendyolDelivered(),
        "hepsiburada-delivered" => ManualHepsiburadaDelivered(),
        "shopify-delivered" => ManualShopifyDelivered(),
        "n11-delivered" => ManualN11Delivered(),
        "pazarama-delivered" => ManualPazaramaDelivered(),
        "pttavm-delivered" => ManualPttAvmDelivered(),
        "n11-local-invoice-and-plain-reads" => ManualN11LocalInvoiceAndPlainReads(),
        "payload-and-record-refusals" => ManualPayloadAndRecordRefusals(),
        "stops-before-the-read" => ManualStopsBeforeTheRead(),
        "unsupported-platform" => ManualUnsupportedPlatform(),
        "trendyol-precheck" => ManualTrendyolPrecheck(),
        "trendyol-send-outcomes" => ManualTrendyolSendOutcomes(),
        "trendyol-readback" => ManualTrendyolReadback(),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null)
    };

    // ---- the store of one scenario ----

    private static string ManualUrl(string code) => $"https://documents.example.test/manual/{code}/invoice.pdf";

    private static string ManualNumberOf(int index) => $"MAN2030{index:D9}";

    // One order with one package and the document the owner uploaded for it, as the scenario starts; when asked, the delivery
    // state an earlier run (or the endpoint that queued the job: QUEUED) left.
    private sealed class ManualSpec(string code)
    {
        public string Code { get; } = code;
        public string? OrderNumber { get; init; }
        public string? ExternalOrderId { get; init; }
        public string OrderStatus { get; init; } = "DELIVERED";
        public string? StoreFront { get; init; }
        public string CustomerSnapshot { get; init; } = "{\"customerFirstName\":\"Golden\"}";
        public ShipmentPackageStatus PackageStatus { get; init; } = ShipmentPackageStatus.Delivered;
        public MarketplaceInvoiceStatus PackageInvoiceStatus { get; init; } = MarketplaceInvoiceStatus.Unknown;
        public string? PackageInvoiceNumber { get; init; }
        public string? PackageInvoiceUrl { get; init; }
        public string? ManualInvoiceStatus { get; init; }
        public string DocumentStatus { get; init; } = "ACTIVE";
        public string? DocumentUrl { get; init; }
        public bool NoNumber { get; init; }
        public bool NoIssuedAt { get; init; }
        public bool DocumentOfOtherOrder { get; init; }
        public bool DocumentOfOtherConnection { get; init; }
        public bool PackageOfOtherConnection { get; init; }
        public string? State { get; init; }
        public string? StateError { get; init; }
        public string? StateReference { get; init; }
        public string? StateKey { get; init; }
        public bool StateOfAnotherDocumentVersion { get; init; }
        public int StateAttempts { get; init; } = 1;
        public (string Id, decimal Ordered, decimal Cancelled)[] Lines { get; init; } = [];
    }

    private sealed record ManualIds(ManualSpec Spec, Guid OrderId, Guid PackageId, string PackageExternalId, Guid DocumentId, string? InvoiceNumber, string DocumentUrl);

    private sealed class ManualWorld
    {
        private PostgreSqlTenantIsolationFixture fixture = null!;
        public GoldenRun Run = null!;
        public readonly Dictionary<string, ManualIds> Cases = new(StringComparer.Ordinal);
        public ReadCountingClock Clock { get; } = new(Start);
        public Guid TenantId => Run.Tenant.Id;
        public Guid ConnectionId => Run.Connection.Id;
        public Guid OtherConnectionId;

        public static async Task<ManualWorld> CreateAsync(PostgreSqlTenantIsolationFixture fixture, string platform, ManualSpec[] specs)
        {
            var w = new ManualWorld { fixture = fixture, Run = new GoldenRun(fixture, platform) };
            await w.Run.SeedAsync(db =>
            {
                var other = new PlatformConnection { Id = w.Run.NewId(), TenantId = w.TenantId, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = "other store", ExternalStoreId = "store-other", Status = "ACTIVE", ApiVersion = "V1" };
                w.OtherConnectionId = other.Id;
                w.Run.Known[other.Id] = "other-connection";
                w.Run.Known[other.PublicId] = "other-connection-public";
                db.PlatformConnections.Add(other);
                var spare = GoldenSeeds.NewOrder(w.Run, "spare-order", Start.AddDays(-4));
                db.Orders.Add(spare);
                var index = 0;
                foreach (var spec in specs)
                {
                    index++;
                    var code = spec.Code;
                    var order = GoldenSeeds.NewOrder(w.Run, spec.ExternalOrderId ?? code, Start.AddDays(-3));
                    order.OrderNumber = spec.OrderNumber ?? spec.ExternalOrderId ?? code;
                    order.DerivedStatus = spec.OrderStatus;
                    order.StoreFrontCode = spec.StoreFront;
                    order.CustomerSnapshotJson = spec.CustomerSnapshot; order.Derived();
                    w.Run.Known[order.Id] = $"order-{code}";
                    db.Orders.Add(order);
                    var package = GoldenSeeds.NewPackage(w.Run, order, $"PKG-{code}", Start.AddDays(-1));
                    package.Status = spec.PackageStatus;
                    package.MarketplaceInvoiceStatus = spec.PackageInvoiceStatus;
                    package.MarketplaceInvoiceNumber = spec.PackageInvoiceNumber;
                    package.MarketplaceInvoiceUrl = spec.PackageInvoiceUrl;
                    package.ManualInvoiceStatus = spec.ManualInvoiceStatus;
                    if (spec.PackageOfOtherConnection) package.ConnectionId = other.Id;
                    w.Run.Known[package.Id] = $"package-{code}";
                    db.ShipmentPackages.Add(package);
                    foreach (var (lineId, ordered, cancelled) in spec.Lines)
                        db.OrderLines.Add(new OrderLine { Id = w.Run.NewId(), TenantId = w.TenantId, OrderId = order.Id, ExternalLineId = lineId, Sku = $"SKU-{lineId}", TitleSnapshot = "line", OrderedQuantity = ordered, CancelledQuantity = cancelled, UnitPrice = 10m, RawStatus = "Created" });
                    var number = spec.NoNumber ? null : ManualNumberOf(index);
                    var url = spec.DocumentUrl ?? ManualUrl(code);
                    DateTimeOffset? issuedAt = spec.NoIssuedAt ? null : Start.AddHours(-2);
                    var document = new ManualOrderInvoiceDocument
                    {
                        Id = w.Run.NewId(),
                        TenantId = w.TenantId,
                        OrderId = spec.DocumentOfOtherOrder ? spare.Id : order.Id,
                        ConnectionId = spec.DocumentOfOtherConnection || spec.PackageOfOtherConnection ? other.Id : w.ConnectionId,
                        InvoiceNumber = number,
                        IssuedAt = issuedAt,
                        IdempotencyKey = $"manual-golden:{code}",
                        DocumentType = "URL",
                        DocumentUrl = url,
                        Status = spec.DocumentStatus,
                        CreatedAt = Start.AddHours(-1),
                        UpdatedAt = Start.AddHours(-1),
                        Version = 1
                    };
                    w.Run.Known[document.Id] = $"document-{code}";
                    db.ManualOrderInvoiceDocuments.Add(document);
                    if (spec.State is not null)
                    {
                        var state = new ManualOrderInvoiceDeliveryState
                        {
                            Id = w.Run.NewId(),
                            TenantId = w.TenantId,
                            DocumentId = document.Id,
                            ConnectionId = package.ConnectionId,
                            PackageId = package.Id,
                            IdempotencyKey = spec.StateKey ?? $"manual-invoice-delivery:{document.Id:N}:{package.Id:N}",
                            // The document's identity as the delivery keeps it: its link, number and date.
                            RequestHash = spec.StateOfAnotherDocumentVersion ? Hash("an-earlier-document-version") : Hash($"{url}\n{number}\n{issuedAt:O}"),
                            Status = spec.State,
                            AttemptCount = spec.StateAttempts,
                            ExternalReference = spec.StateReference,
                            ErrorCode = spec.StateError,
                            CreatedAt = Start.AddMinutes(-30),
                            UpdatedAt = Start.AddMinutes(-30),
                            Version = 1
                        };
                        w.Run.Known[state.Id] = $"state-{code}";
                        db.ManualOrderInvoiceDeliveryStates.Add(state);
                    }
                    w.Cases[code] = new ManualIds(spec, order.Id, package.Id, package.ExternalPackageId, document.Id, number, url);
                }
            });
            return w;
        }

        private static AppDbContext Context(params IInterceptor[] interceptors) =>
            TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).AddInterceptors(interceptors).Options, new FrozenClock(Start));

        public string Payload(string code, string? extra = null) =>
            $"{{\"manualOrderInvoiceDocumentId\":\"{Cases[code].DocumentId}\",\"packageId\":\"{Cases[code].PackageId}\"{(extra is null ? "" : "," + extra)}}}";

        // One run of a MANUAL_ORDER_INVOICE_DELIVERY job through the processor, recorded like a step of the delivery characterization.
        public async Task StepAsync(string label, string payloadJson, GoldenInvoicePorts ports, Guid? connectionId = null, bool expectThrow = false, CancellationToken cancellationToken = default)
        {
            var trace = new SaveTrace();
            await using var db = Context(trace);
            var reads = Clock.Reads;
            var processor = InvoicingJobProcessorGraph.Create(db, ports, ports, null!, Clock, new ConfigurationBuilder().AddInMemoryCollection(Run.Settings).Build(), new EphemeralDataProtectionProvider());
            JobExecutionResult? result = null;
            string? thrown = null;
            try
            {
                result = await processor.ProcessAsync(TenantId, connectionId ?? ConnectionId, InvoicingJobTypes.ManualOrderInvoiceDelivery, payloadJson, $"mod-{label}", cancellationToken);
            }
            catch (Exception exception) when (expectThrow)
            {
                thrown = exception.GetType().Name;
            }
            Assert.True(expectThrow == (thrown is not null), $"{label}: thrown={thrown}");
            Run.Runs.Add(new { Step = $"{Run.Runs.Count + 1}. {label}", Result = result, Thrown = thrown, Calls = ports.Calls.ToList(), Saves = trace.Saves, ClockReads = Clock.Reads - reads });
            ports.Calls.Clear();
        }

        public async Task MatchesAsync(string golden)
        {
            await using var check = fixture.CreateContext();
            JobGolden.Matches(golden, new { Runs = Run.Runs, Tables = await JobGolden.TablesAsync(check, TenantId, Run.Known) }, Run.Known);
        }
    }

    // ---- the answers the scripted marketplace gives ----

    // The marketplace shows an invoice with this number and link.
    private static Func<ExternalInvoiceDeliveryReference, AdapterResult<InvoiceDeliveryStatus>> Shows(string? number, string? link) =>
        _ => AdapterResult<InvoiceDeliveryStatus>.Success(new("remote-read", "Invoiced", true, number, link));

    private static Func<InvoiceDeliveryCommand, AdapterResult<InvoiceDeliveryResult>> AcceptVerified(ManualIds ids) =>
        command => AdapterResult<InvoiceDeliveryResult>.Success(new(command.ExternalPackageId, "SUBMITTED", true, ids.InvoiceNumber, ids.DocumentUrl));

    private static Func<InvoiceDeliveryCommand, AdapterResult<InvoiceDeliveryResult>> SendFailsAfter(AdapterErrorClass errorClass, string code, TimeSpan retryAfter) =>
        _ => AdapterResult<InvoiceDeliveryResult>.Failure(new AdapterError(errorClass, code, $"golden: {code}", 429, retryAfter, null));

    // ---- one marketplace each ----

    // Trendyol: a first delivery without a state row (the job makes it), a delivery the endpoint queued (QUEUED) for a
    // micro-export storefront order, one whose state carries a key of its own, and the job run again once the delivery is
    // confirmed: whatever the marketplace would answer (the invoice, none, a failed read), nothing is read, sent or written.
    private async Task<ManualWorld> ManualTrendyolDelivered()
    {
        var w = await ManualWorld.CreateAsync(fixture, "TRENDYOL", [
            new ManualSpec("t1"), new ManualSpec("t2") { StoreFront = "AZ", State = "QUEUED", StateAttempts = 0 }, new ManualSpec("t3") { State = "QUEUED", StateAttempts = 0, StateKey = "manual-golden-own-key:t3" }]);
        await w.StepAsync("deliver-without-a-state", w.Payload("t1"), SendOnce());
        await w.StepAsync("again-the-invoice-is-shown", w.Payload("t1"), Ports([Proof()]));
        await w.StepAsync("again-no-invoice-is-shown", w.Payload("t1"), Ports([Fresh]));
        await w.StepAsync("again-the-read-is-down", w.Payload("t1"), Ports([ReadFails(AdapterErrorClass.TransientNetwork, "GOLDEN_MANUAL_READ_DOWN")]));
        await w.StepAsync("again-after-the-read-was-down", w.Payload("t1"), SendOnce());
        await w.StepAsync("deliver-queued-micro-export", w.Payload("t2"), SendOnce());
        await w.StepAsync("deliver-under-the-state-key", w.Payload("t3"), SendOnce());
        return w;
    }

    // Hepsiburada also gets the date as text, the content type and the order number; a send that proves the invoice itself
    // (SameAttemptVerified) is not read back.
    private async Task<ManualWorld> ManualHepsiburadaDelivered()
    {
        var w = await ManualWorld.CreateAsync(fixture, "HEPSIBURADA", [new ManualSpec("h1") { OrderNumber = "4480000999" }, new ManualSpec("h2") { State = "QUEUED", StateAttempts = 0 }]);
        await w.StepAsync("deliver", w.Payload("h1"), SendOnce());
        await w.StepAsync("verified-by-the-send", w.Payload("h2"), Ports([Fresh], [AcceptVerified(w.Cases["h2"])]));
        return w;
    }

    // Shopify takes the order's gid and needs the invoice number.
    private async Task<ManualWorld> ManualShopifyDelivered()
    {
        var w = await ManualWorld.CreateAsync(fixture, "SHOPIFY", [
            new ManualSpec("s1") { ExternalOrderId = "7000001" }, new ManualSpec("s2") { ExternalOrderId = "gid://shopify/Order/7000002" }, new ManualSpec("s3"),
            new ManualSpec("s4") { ExternalOrderId = "7000004", NoNumber = true }, new ManualSpec("s5") { ExternalOrderId = "7000005", NoNumber = true, State = "QUEUED", StateAttempts = 0 }]);
        await w.StepAsync("deliver-numeric-order-id", w.Payload("s1"), SendOnce());
        await w.StepAsync("deliver-gid-order-id", w.Payload("s2"), SendOnce());
        await w.StepAsync("deliver-order-id-without-gid", w.Payload("s3"), SendOnce());
        await w.StepAsync("no-number-no-state", w.Payload("s4"), Ports());
        await w.StepAsync("no-number-queued", w.Payload("s5"), Ports());
        return w;
    }

    // n11 cannot read an invoice back before the write (UNVERIFIED) and needs the number: a send it proves itself is confirmed,
    // one it only accepts stays uncertain, and the uncertain one is sent again by the next run (a new link replaces the old).
    private async Task<ManualWorld> ManualN11Delivered()
    {
        var w = await ManualWorld.CreateAsync(fixture, "N11", [
            new ManualSpec("n1"), new ManualSpec("n2") { State = "QUEUED", StateAttempts = 0 }, new ManualSpec("n3") { NoNumber = true, State = "QUEUED", StateAttempts = 0 }]);
        await w.StepAsync("verified-by-the-send", w.Payload("n1"), Ports([Unverified], [AcceptVerified(w.Cases["n1"])]));
        await w.StepAsync("accepted-not-readable", w.Payload("n2"), Ports([Unverified, Unverified], [Accept()]));
        await w.StepAsync("uncertain-sent-again", w.Payload("n2"), Ports([Unverified], [AcceptVerified(w.Cases["n2"])]));
        await w.StepAsync("no-number", w.Payload("n3"), Ports());
        return w;
    }

    // Pazarama takes its own order id from the order's snapshot and does not need a number.
    private async Task<ManualWorld> ManualPazaramaDelivered()
    {
        var w = await ManualWorld.CreateAsync(fixture, "PAZARAMA", [
            new ManualSpec("z1") { CustomerSnapshot = "{\"pazaramaOrderId\":\"pz-order-1\"}" }, new ManualSpec("z2") { CustomerSnapshot = "not json", NoNumber = true },
            new ManualSpec("z3") { State = "UNKNOWN", StateError = "MANUAL_INVOICE_DELIVERY_TIMEOUT" }]);
        await w.StepAsync("deliver", w.Payload("z1"), Ports([Unverified], [AcceptVerified(w.Cases["z1"])]));
        await w.StepAsync("deliver-without-the-order-guid-or-number", w.Payload("z2"), Ports([Unverified, NoReadback], [Accept()]));
        await w.StepAsync("uncertain-sent-again", w.Payload("z3"), Ports([Unverified], [AcceptVerified(w.Cases["z3"])]));
        return w;
    }

    // PTT AVM attaches the invoice to the order lines that were not cancelled, and its read tells whether its lines hold an API
    // invoice: an earlier uncertain send its lines now show is this delivery, one they do not show is sent again, and an
    // invoice shown without an earlier send of ours is someone else's.
    private async Task<ManualWorld> ManualPttAvmDelivered()
    {
        var w = await ManualWorld.CreateAsync(fixture, "PTTAVM", [
            new ManualSpec("p1") { Lines = [("L2", 1m, 1m), ("L1", 1m, 0m), ("L3", 2m, 1m)] },
            new ManualSpec("p2") { State = "UNKNOWN", StateError = "MANUAL_INVOICE_DELIVERY_RESULT_UNKNOWN", Lines = [("L1", 1m, 0m)] },
            new ManualSpec("p3") { State = "STARTED", Lines = [("L1", 1m, 0m)] },
            new ManualSpec("p4") { State = "UNKNOWN", StateError = "MANUAL_INVOICE_DELIVERY_TIMEOUT", Lines = [("L1", 1m, 0m)] },
            new ManualSpec("p5") { Lines = [("L1", 1m, 0m)] },
            new ManualSpec("p6") { State = "QUEUED", StateAttempts = 0, Lines = [("L1", 1m, 0m)] }]);
        await w.StepAsync("deliver", w.Payload("p1"), Ports([Unverified], [AcceptVerified(w.Cases["p1"])]));
        await w.StepAsync("uncertain-now-shown", w.Payload("p2"), Ports([Read("Invoiced")]));
        await w.StepAsync("started-now-shown", w.Payload("p3"), Ports([Read("Invoiced")]));
        await w.StepAsync("uncertain-not-shown-sent-again", w.Payload("p4"), Ports([Unverified, Read("Invoiced")], [Accept()]));
        await w.StepAsync("shown-without-a-send-of-ours", w.Payload("p5"), Ports([Read("Invoiced")]));
        await w.StepAsync("shown-for-a-queued-delivery", w.Payload("p6"), Ports([Read("Invoiced")]));
        return w;
    }

    // n11 again: what the panel itself knows about the package stops the send (an invoice seen there, one in process, a
    // hand-set "uploaded"), and a plain read (not UNVERIFIED) is taken as any marketplace's.
    private async Task<ManualWorld> ManualN11LocalInvoiceAndPlainReads()
    {
        var w = await ManualWorld.CreateAsync(fixture, "N11", [
            new ManualSpec("l1") { PackageInvoiceStatus = MarketplaceInvoiceStatus.Invoiced },
            new ManualSpec("l2") { PackageInvoiceStatus = MarketplaceInvoiceStatus.Received, State = "QUEUED", StateAttempts = 0 },
            new ManualSpec("l3") { ManualInvoiceStatus = "UPLOADED", State = "UNKNOWN", StateError = "MANUAL_INVOICE_DELIVERY_TIMEOUT" },
            new ManualSpec("l4") { State = "UNKNOWN", StateError = "MANUAL_INVOICE_DELIVERY_TIMEOUT" },
            new ManualSpec("l5"),
            new ManualSpec("l6") { PackageInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced, ManualInvoiceStatus = "NOT_UPLOADED" },
            new ManualSpec("l7") { OrderStatus = "CANCELLED", State = "UNKNOWN", StateError = "MANUAL_INVOICE_DELIVERY_TIMEOUT" }]);
        await w.StepAsync("an-invoice-is-shown-locally", w.Payload("l1"), Ports([Unverified]));
        await w.StepAsync("an-invoice-is-in-process-locally", w.Payload("l2"), Ports([Unverified]));
        await w.StepAsync("marked-uploaded-by-hand", w.Payload("l3"), Ports([Unverified]));
        await w.StepAsync("plain-read-uncertain-stays-in-review", w.Payload("l4"), Ports([Fresh]));
        await w.StepAsync("plain-read-first-send", w.Payload("l5"), Ports([Fresh, Unverified], [AcceptVerified(w.Cases["l5"])]));
        await w.StepAsync("inspection-asked-is-sent-all-the-same", w.Payload("l6", "\"inspectionOnly\":true"), Ports([Unverified], [AcceptVerified(w.Cases["l6"])]));
        await w.StepAsync("cancelled-uncertain-is-not-sent-again", w.Payload("l7"), Ports([Unverified]));
        return w;
    }

    // ---- refusals and stops ----

    // A payload or a record the job cannot work with: the run is refused without a call and without a write.
    private async Task<ManualWorld> ManualPayloadAndRecordRefusals()
    {
        var w = await ManualWorld.CreateAsync(fixture, "TRENDYOL", [
            new ManualSpec("ok"), new ManualSpec("d1") { DocumentStatus = "REPLACED" }, new ManualSpec("d2") { PackageStatus = ShipmentPackageStatus.Cancelled },
            new ManualSpec("d3") { DocumentOfOtherOrder = true }, new ManualSpec("d4") { DocumentOfOtherConnection = true }, new ManualSpec("d5") { PackageOfOtherConnection = true },
            new ManualSpec("d6") { DocumentUrl = "http://documents.example.test/manual/d6/invoice.pdf" }, new ManualSpec("d7") { DocumentUrl = " " },
            new ManualSpec("d8") { DocumentUrl = "https://127.0.0.1/manual/d8/invoice.pdf" }, new ManualSpec("d9") { DocumentUrl = "https://documents.example.test/manual/d9/invoice.pdf?token=1", State = "QUEUED", StateAttempts = 0 }]);
        var ok = w.Cases["ok"];
        await w.StepAsync("not-json", "{not json", Ports());
        await w.StepAsync("no-document-id", $"{{\"packageId\":\"{ok.PackageId}\"}}", Ports());
        await w.StepAsync("document-id-not-text", $"{{\"manualOrderInvoiceDocumentId\":7,\"packageId\":\"{ok.PackageId}\"}}", Ports());
        await w.StepAsync("document-id-not-an-id", $"{{\"manualOrderInvoiceDocumentId\":\"seven\",\"packageId\":\"{ok.PackageId}\"}}", Ports());
        await w.StepAsync("no-package-id", $"{{\"manualOrderInvoiceDocumentId\":\"{ok.DocumentId}\"}}", Ports());
        await w.StepAsync("package-id-not-text", $"{{\"manualOrderInvoiceDocumentId\":\"{ok.DocumentId}\",\"packageId\":null}}", Ports());
        await w.StepAsync("package-id-not-an-id", $"{{\"manualOrderInvoiceDocumentId\":\"{ok.DocumentId}\",\"packageId\":\"seven\"}}", Ports());
        // A payload that is JSON but not an object is not refused: the exception leaves the job (pinned as it is).
        await w.StepAsync("payload-not-an-object", "[]", Ports(), expectThrow: true);
        await w.StepAsync("unknown-document", $"{{\"manualOrderInvoiceDocumentId\":\"{w.OtherConnectionId}\",\"packageId\":\"{ok.PackageId}\"}}", Ports());
        await w.StepAsync("unknown-package", $"{{\"manualOrderInvoiceDocumentId\":\"{ok.DocumentId}\",\"packageId\":\"{w.OtherConnectionId}\"}}", Ports());
        await w.StepAsync("document-of-another-package-s-order", $"{{\"manualOrderInvoiceDocumentId\":\"{ok.DocumentId}\",\"packageId\":\"{w.Cases["d1"].PackageId}\"}}", Ports());
        await w.StepAsync("document-replaced", w.Payload("d1"), Ports());
        await w.StepAsync("package-cancelled", w.Payload("d2"), Ports());
        await w.StepAsync("document-of-another-order", w.Payload("d3"), Ports());
        await w.StepAsync("document-of-another-connection", w.Payload("d4"), Ports());
        await w.StepAsync("package-of-another-connection", w.Payload("d5"), Ports());
        await w.StepAsync("job-of-another-connection", w.Payload("ok"), Ports(), connectionId: w.OtherConnectionId);
        await w.StepAsync("link-not-https", w.Payload("d6"), Ports());
        await w.StepAsync("link-blank", w.Payload("d7"), Ports());
        await w.StepAsync("link-to-a-private-address", w.Payload("d8"), Ports());
        // A link with a query is a public https address like any other: the delivery goes on to its read (unscripted here).
        await w.StepAsync("link-with-a-query-goes-on-to-the-read", w.Payload("d9"), Ports());
        return w;
    }

    // What stops a delivery before the marketplace is asked: a cancelled order (but not the read-back of an uncertain send or
    // an inspection), another version of the document than the uncertain send's, and a document without its date.
    private async Task<ManualWorld> ManualStopsBeforeTheRead()
    {
        var w = await ManualWorld.CreateAsync(fixture, "TRENDYOL", [
            new ManualSpec("c1") { OrderStatus = "CANCELLED" }, new ManualSpec("c2") { OrderStatus = "CANCELLED", State = "QUEUED", StateAttempts = 0 },
            new ManualSpec("c3") { OrderStatus = "CANCELLED", State = "UNKNOWN", StateError = "MANUAL_INVOICE_DELIVERY_TIMEOUT" }, new ManualSpec("c4") { OrderStatus = "CANCELLED" },
            new ManualSpec("c5") { OrderStatus = "PARTIALLY_CANCELLED" },
            new ManualSpec("v1") { State = "UNKNOWN", StateError = "MANUAL_INVOICE_DELIVERY_TIMEOUT", StateOfAnotherDocumentVersion = true },
            new ManualSpec("v2") { State = "QUEUED", StateAttempts = 0, StateOfAnotherDocumentVersion = true },
            new ManualSpec("i1") { NoIssuedAt = true }, new ManualSpec("i2") { NoIssuedAt = true, State = "QUEUED", StateAttempts = 0 }]);
        await w.StepAsync("cancelled-no-state", w.Payload("c1"), Ports());
        await w.StepAsync("cancelled-queued", w.Payload("c2"), Ports());
        await w.StepAsync("cancelled-uncertain-is-read-back", w.Payload("c3"), Ports([Shows(w.Cases["c3"].InvoiceNumber, w.Cases["c3"].DocumentUrl)]));
        await w.StepAsync("cancelled-inspection-is-read", w.Payload("c4", "\"inspectionOnly\":true"), Ports([Fresh]));
        await w.StepAsync("partly-cancelled-is-sent", w.Payload("c5"), SendOnce());
        await w.StepAsync("another-document-version-uncertain", w.Payload("v1"), Ports());
        await w.StepAsync("another-document-version-queued", w.Payload("v2"), Ports());
        await w.StepAsync("no-date-no-state", w.Payload("i1"), Ports());
        await w.StepAsync("no-date-queued", w.Payload("i2"), Ports());
        return w;
    }

    // A marketplace without an invoice link service for uploaded documents.
    private async Task<ManualWorld> ManualUnsupportedPlatform()
    {
        var w = await ManualWorld.CreateAsync(fixture, "CICEKSEPETI", [new ManualSpec("u1"), new ManualSpec("u2") { State = "QUEUED", StateAttempts = 0 }]);
        await w.StepAsync("no-state", w.Payload("u1"), Ports());
        await w.StepAsync("queued", w.Payload("u2"), Ports());
        return w;
    }

    // What the read before the send finds on Trendyol: a failed read, an invoice (ours by its number or its link, or not
    // ours), an answer that is not a clear "no invoice", and "no invoice" after an earlier send that may have landed.
    private async Task<ManualWorld> ManualTrendyolPrecheck()
    {
        var w = await ManualWorld.CreateAsync(fixture, "TRENDYOL", [
            new ManualSpec("r1"), new ManualSpec("r2") { State = "QUEUED", StateAttempts = 0 },
            new ManualSpec("f1"), new ManualSpec("f2") { State = "QUEUED", StateAttempts = 0 }, new ManualSpec("f3"),
            new ManualSpec("f4") { PackageInvoiceStatus = MarketplaceInvoiceStatus.Invoiced, PackageInvoiceNumber = "OLD-NUMBER", PackageInvoiceUrl = "https://old.example.test/invoice.pdf" },
            new ManualSpec("f5") { NoNumber = true, State = "QUEUED", StateAttempts = 0 }, new ManualSpec("f6") { NoNumber = true }, new ManualSpec("f7"), new ManualSpec("f8"),
            new ManualSpec("q1"), new ManualSpec("q2") { State = "QUEUED", StateAttempts = 0 }, new ManualSpec("q3"),
            new ManualSpec("a1"), new ManualSpec("a2") { State = "UNKNOWN", StateError = "MANUAL_INVOICE_DELIVERY_TIMEOUT" }, new ManualSpec("a3") { State = "STARTED" },
            new ManualSpec("a4") { State = "MANUAL_REVIEW", StateError = "MANUAL_INVOICE_DELIVERY_ABSENCE_REQUIRES_REVIEW", StateReference = "remote-read" },
            new ManualSpec("a5") { State = "FAILED", StateError = "GOLDEN_MANUAL_REFUSED", StateAttempts = 2 }, new ManualSpec("a6") { State = "RETRYABLE_FAILURE", StateError = "GOLDEN_MANUAL_RATE_LIMITED" },
            new ManualSpec("r3") { State = "QUEUED", StateAttempts = 0 }, new ManualSpec("r4") { State = "UNKNOWN", StateError = "MANUAL_INVOICE_DELIVERY_TIMEOUT" }]);
        await w.StepAsync("read-fails-no-state", w.Payload("r1"), Ports([ReadFails(AdapterErrorClass.TransientNetwork, "GOLDEN_MANUAL_READ_DOWN")]));
        await w.StepAsync("read-fails-queued", w.Payload("r2"), Ports([ReadFails(AdapterErrorClass.Authentication, "GOLDEN_MANUAL_READ_REFUSED")]));
        await w.StepAsync("shown-another-number", w.Payload("f1"), Ports([Shows("OTHER-NUMBER", null)]));
        await w.StepAsync("shown-our-number-another-link", w.Payload("f2"), Ports([Shows(w.Cases["f2"].InvoiceNumber, "https://elsewhere.example.test/invoice.pdf")]));
        await w.StepAsync("shown-without-number-or-link", w.Payload("f3"), Ports([Shows(null, null)]));
        await w.StepAsync("shown-our-number-no-link", w.Payload("f4"), Ports([Shows($" {w.Cases["f4"].InvoiceNumber} ", null)]));
        await w.StepAsync("shown-our-link-document-without-number", w.Payload("f5"), Ports([Shows("REMOTE-NUMBER", w.Cases["f5"].DocumentUrl.ToUpperInvariant() + "/")]));
        await w.StepAsync("shown-a-number-only-document-without-number", w.Payload("f6"), Ports([Shows("REMOTE-NUMBER", null)]));
        await w.StepAsync("shown-our-number-in-another-case", w.Payload("f7"), Ports([Shows(w.Cases["f7"].InvoiceNumber!.ToLowerInvariant(), null)]));
        await w.StepAsync("shown-our-link-another-number", w.Payload("f8"), Ports([Shows("OTHER-NUMBER", w.Cases["f8"].DocumentUrl)]));
        await w.StepAsync("in-process", w.Payload("q1"), Ports([Read("Received")]));
        await w.StepAsync("rejected-queued", w.Payload("q2"), Ports([Read("Rejected")]));
        await w.StepAsync("unreadable-status", w.Payload("q3"), Ports([Read("SOMETHING_ELSE", true, w.Cases["q3"].InvoiceNumber, w.Cases["q3"].DocumentUrl)]));
        await w.StepAsync("inspection-finds-none", w.Payload("a1", "\"inspectionOnly\":true"), Ports([Fresh]));
        await w.StepAsync("uncertain-finds-none", w.Payload("a2"), Ports([Fresh]));
        await w.StepAsync("started-finds-none", w.Payload("a3"), Ports([Fresh]));
        await w.StepAsync("in-review-finds-none", w.Payload("a4"), Ports([Fresh]));
        await w.StepAsync("inspection-flag-not-true-is-sent", w.Payload("a1", "\"inspectionOnly\":\"true\""), SendOnce());
        await w.StepAsync("refused-before-is-sent-again", w.Payload("a5"), SendOnce());
        await w.StepAsync("retryable-is-sent-again", w.Payload("a6"), SendOnce());
        // Nothing was sent: the read that failed for a moment is tried again and the document goes. A send whose result is uncertain stays in review.
        await w.StepAsync("read-down-before-any-send", w.Payload("r3"), Ports([ReadFails(AdapterErrorClass.TransientNetwork, "GOLDEN_MANUAL_READ_DOWN")]));
        await w.StepAsync("sent-once-the-read-is-back", w.Payload("r3"), SendOnce());
        await w.StepAsync("read-down-after-an-uncertain-send", w.Payload("r4"), Ports([ReadFails(AdapterErrorClass.TransientNetwork, "GOLDEN_MANUAL_READ_DOWN")]));
        return w;
    }

    // What the send itself ends in: a rate limit (retried, with the marketplace's wait or thirty seconds), an uncertain answer,
    // a refusal, a timeout, any other exception, and a cancellation while the link is on its way.
    private async Task<ManualWorld> ManualTrendyolSendOutcomes()
    {
        var w = await ManualWorld.CreateAsync(fixture, "TRENDYOL", [
            new ManualSpec("o1") { State = "QUEUED", StateAttempts = 0 }, new ManualSpec("o2"), new ManualSpec("o3"), new ManualSpec("o4") { State = "QUEUED", StateAttempts = 0 },
            new ManualSpec("o5"), new ManualSpec("o6"), new ManualSpec("o7") { State = "QUEUED", StateAttempts = 0 }, new ManualSpec("o8"), new ManualSpec("o9"), new ManualSpec("o10")]);
        await w.StepAsync("rate-limited", w.Payload("o1"), Ports([Fresh], [SendFails(AdapterErrorClass.RateLimit, "GOLDEN_MANUAL_RATE_LIMITED")]));
        await w.StepAsync("rate-limited-retried", w.Payload("o1"), SendOnce());
        await w.StepAsync("rate-limited-with-a-wait", w.Payload("o2"), Ports([Fresh], [SendFailsAfter(AdapterErrorClass.RateLimit, "GOLDEN_MANUAL_RATE_LIMITED", TimeSpan.FromSeconds(90))]));
        await w.StepAsync("network-error", w.Payload("o3"), Ports([Fresh], [SendFails(AdapterErrorClass.TransientNetwork, "GOLDEN_MANUAL_NETWORK")]));
        await w.StepAsync("remote-5xx", w.Payload("o4"), Ports([Fresh], [SendFails(AdapterErrorClass.Remote5xx, "GOLDEN_MANUAL_5XX")]));
        await w.StepAsync("conflict", w.Payload("o5"), Ports([Fresh], [SendFails(AdapterErrorClass.BusinessConflict, "GOLDEN_MANUAL_CONFLICT")]));
        await w.StepAsync("refused", w.Payload("o6"), Ports([Fresh], [SendFails(AdapterErrorClass.Validation, "GOLDEN_MANUAL_REFUSED")]));
        await w.StepAsync("not-supported", w.Payload("o7"), Ports([Fresh], [SendFails(AdapterErrorClass.NotSupported, "GOLDEN_MANUAL_NOT_SUPPORTED")]));
        var timeout = Ports([Fresh]);
        timeout.SendThrows = () => new TaskCanceledException("golden: the request timed out");
        await w.StepAsync("timeout", w.Payload("o8"), timeout);
        var broken = Ports([Fresh]);
        broken.SendThrows = () => new InvalidOperationException("golden: the adapter broke");
        await w.StepAsync("exception", w.Payload("o9"), broken);
        using var stop = new CancellationTokenSource();
        var cancelled = Ports([Fresh]);
        cancelled.WhileSending = () => { stop.Cancel(); return Task.CompletedTask; };
        cancelled.SendThrows = () => new OperationCanceledException(stop.Token);
        await w.StepAsync("cancelled-while-sending", w.Payload("o10"), cancelled, cancellationToken: stop.Token);
        return w;
    }

    // What the read after an accepted send finds: the invoice (ours), a failed read, none, or another invoice; and what a
    // confirmed delivery writes on a package that held other references.
    private async Task<ManualWorld> ManualTrendyolReadback()
    {
        var w = await ManualWorld.CreateAsync(fixture, "TRENDYOL", [
            new ManualSpec("b1") { PackageInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced, PackageInvoiceNumber = "OLD-NUMBER", PackageInvoiceUrl = "https://old.example.test/invoice.pdf" },
            new ManualSpec("b2"), new ManualSpec("b3") { State = "QUEUED", StateAttempts = 0 }, new ManualSpec("b4"), new ManualSpec("b5"),
            new ManualSpec("b6") { PackageInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced, PackageInvoiceUrl = "https://old.example.test/invoice.pdf" }]);
        await w.StepAsync("read-back-ours-replaces-old-references", w.Payload("b1"), SendOnce());
        await w.StepAsync("read-back-fails", w.Payload("b2"), Ports([Fresh, ReadFails(AdapterErrorClass.TransientNetwork, "GOLDEN_MANUAL_READ_DOWN")], [Accept()]));
        await w.StepAsync("read-back-finds-none", w.Payload("b3"), Ports([Fresh, Fresh], [Accept()]));
        await w.StepAsync("read-back-finds-another", w.Payload("b4"), Ports([Fresh, Shows("OTHER-NUMBER", null)], [Accept()]));
        await w.StepAsync("read-back-in-process", w.Payload("b5"), Ports([Fresh, Read("Received", false, w.Cases["b5"].InvoiceNumber, w.Cases["b5"].DocumentUrl)], [Accept()]));
        await w.StepAsync("read-back-by-number-drops-the-old-link", w.Payload("b6"), Ports([Fresh, Shows(w.Cases["b6"].InvoiceNumber, null)], [Accept()]));
        return w;
    }
}
