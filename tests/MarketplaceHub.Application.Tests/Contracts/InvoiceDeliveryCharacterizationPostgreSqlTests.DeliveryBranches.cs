using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The branches of the INVOICE_MARKETPLACE_DELIVERY job the first characterization left out, pinned before the delivery leaves
// InvoicingJobProcessor (slice I-f, 16 Dec 2026): a package reopened after a cancelled invoice, a state keyed by its payload's
// hash, the one-time Hepsiburada delivery (what authorizes it, what refuses it, how its send may end), the exchange re-send, the
// refusals, retries and resends of the marketplaces other than Trendyol, a run that ends with its own note before the invoice's
// second package, two workers on one delivery, unreadable requests, and the link of a delivery recorded before links were kept.
// Same world, same scripted ports, same summary as the other scenarios; written by the code before the move, must not change.
public sealed partial class InvoiceDeliveryCharacterizationPostgreSqlTests
{
    private const string OneTimeOrder = OneTimeInvoiceDeliveryPolicy.TargetOrderNumber;

    private static readonly string[] BranchScenarioNames =
    [
        "n11-reopened-package", "pazarama-reopened-package", "pttavm-reopened-package", "trendyol-payload-hash-state", "hepsiburada-one-time-states", "hepsiburada-one-time-refusals",
        "hepsiburada-one-time-stage-document", "trendyol-hepsiburada-only-requests", "hepsiburada-exchange-resend", "hepsiburada-exchange-stops", "n11-send-outcomes",
        "pazarama-uncertain-resend", "pttavm-send-outcomes", "hepsiburada-send-outcomes", "shopify-send-outcomes", "n11-note-ends-the-run", "trendyol-two-workers",
        "trendyol-unreadable-requests", "trendyol-other-invoice-statuses", "hepsiburada-provider-link-missing", "shopify-provider-link-missing"
    ];

    public static TheoryData<string> BranchScenarios => new(BranchScenarioNames);

    [PostgreSqlTheory]
    [MemberData(nameof(BranchScenarios))]
    public async Task ABranchOfTheDeliverySendsAndStoresTheSameThings(string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var w = await BranchScenario(scenario);
        await w.MatchesAsync($"InvoiceDeliveries/{scenario}.golden.json");
    }

    private Task<World> BranchScenario(string scenario) => scenario switch
    {
        "n11-reopened-package" => N11ReopenedPackage(),
        "pazarama-reopened-package" => PazaramaReopenedPackage(),
        "pttavm-reopened-package" => PttAvmReopenedPackage(),
        "trendyol-payload-hash-state" => TrendyolPayloadHashState(),
        "hepsiburada-one-time-states" => HepsiburadaOneTimeStates(),
        "hepsiburada-one-time-refusals" => HepsiburadaOneTimeRefusals(),
        "hepsiburada-one-time-stage-document" => HepsiburadaOneTimeStageDocument(),
        "trendyol-hepsiburada-only-requests" => TrendyolHepsiburadaOnlyRequests(),
        "hepsiburada-exchange-resend" => HepsiburadaExchangeResend(),
        "hepsiburada-exchange-stops" => HepsiburadaExchangeStops(),
        "n11-send-outcomes" => N11SendOutcomes(),
        "pazarama-uncertain-resend" => PazaramaUncertainResend(),
        "pttavm-send-outcomes" => PttAvmSendOutcomes(),
        "hepsiburada-send-outcomes" => HepsiburadaSendOutcomes(),
        "shopify-send-outcomes" => ShopifySendOutcomes(),
        "n11-note-ends-the-run" => N11NoteEndsTheRun(),
        "trendyol-two-workers" => TrendyolTwoWorkers(),
        "trendyol-unreadable-requests" => TrendyolUnreadableRequests(),
        "trendyol-other-invoice-statuses" => TrendyolOtherInvoiceStatuses(),
        "hepsiburada-provider-link-missing" => ProviderLinkMissing("HEPSIBURADA"),
        "shopify-provider-link-missing" => ProviderLinkMissing("SHOPIFY"),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null)
    };

    // ---- what a scenario adds to its world ----

    // A cancelled invoice of this panel left its link on the package; the seller reopened the package for a new one, which set that
    // link aside (LINK_REMOVED with the reopening's code).
    private static Task ReopenedAfterACancelledInvoice(World w, string code) => w.EditAsync(async db =>
    {
        var ids = w.Cases[code];
        var current = await db.Invoices.AsNoTracking().SingleAsync(x => x.TenantId == w.TenantId && x.Id == ids.InvoiceId);
        var cancelled = new Invoice
        {
            Id = w.Run.NewId(),
            TenantId = w.TenantId,
            OrderId = ids.OrderId,
            OrderFiscalGuarded = false,
            ProviderConnectionId = current.ProviderConnectionId,
            LegalEntityProfileId = current.LegalEntityProfileId,
            InvoicePolicyId = current.InvoicePolicyId,
            InvoiceType = "EARSIVFATURA",
            SequencePurpose = "REPLACED",
            Status = InvoiceStatus.Cancelled,
            Currency = "TRY",
            TaxExclusiveTotal = 100m,
            TaxTotal = 20m,
            PayableTotal = 120m,
            Note = "golden",
            IdempotencyKey = $"golden-cancelled:{code}",
            ExternalReference = $"remote-cancelled-{code}",
            InvoiceNumber = $"CANCELLED-{code}",
            IssuedAt = Start.AddDays(-2),
            CreatedAt = Start.AddDays(-2),
            UpdatedAt = Start.AddDays(-1),
            Version = 1
        };
        w.Run.Known[cancelled.Id] = $"cancelled-invoice-{code}";
        db.Invoices.Add(cancelled);
        var state = new MarketplaceDeliveryState
        {
            Id = w.Run.NewId(),
            TenantId = w.TenantId,
            InvoiceId = cancelled.Id,
            ConnectionId = w.ConnectionId,
            PackageId = ids.PackageIds[0],
            AttemptNumber = 2,
            ExternalIdempotencyKey = $"golden-cancelled-delivery:{code}",
            RequestHash = "h",
            DeliveryType = "LINK",
            Status = MarketplaceInvoiceLinkRevocationPolicy.Removed,
            ExternalReference = ids.PackageExternalIds[0],
            ErrorCode = MarketplaceInvoiceReopenPolicy.ReopenedCode,
            CreatedAt = Start.AddDays(-2),
            UpdatedAt = Start.AddDays(-1),
            CompletedAt = Start.AddDays(-1),
            Version = 1
        };
        w.Run.Known[state.Id] = $"cancelled-state-{code}";
        db.MarketplaceDeliveryStates.Add(state);
    });

    // The delivery job whose failure the one-time delivery answers.
    private static async Task<Guid> SourceJob(World w, string code, string? lastError = OneTimeInvoiceDeliveryPolicy.PriorNoWriteFailureCode, JobStatus status = JobStatus.Blocked,
        string jobType = InvoicingJobTypes.MarketplaceDelivery, string? payload = null, Guid? connectionId = null, string? earlierAttempt = null)
    {
        var id = w.Run.NewId();
        w.Run.Known[id] = $"source-job-{code}";
        await w.EditAsync(db =>
        {
            db.IntegrationJobs.Add(new IntegrationJob
            {
                Id = id,
                TenantId = w.TenantId,
                ConnectionId = connectionId ?? w.ConnectionId,
                JobType = jobType,
                PayloadJson = payload ?? w.Payload(code),
                PayloadVersion = 1,
                PayloadHash = "h",
                JobDedupKey = $"golden-source:{code}",
                EffectIdempotencyKey = $"golden-source:{code}",
                Status = status,
                AvailableAt = Start,
                CorrelationId = "golden",
                CreatedAt = Start,
                Version = 1,
                LastErrorCode = lastError
            }.Stamped());
            if (earlierAttempt is not null)
            {
                var attempt = new JobAttempt { Id = w.Run.NewId(), TenantId = w.TenantId, JobId = id, AttemptNumber = 1, StartedAt = Start, CompletedAt = Start, Succeeded = false, ErrorCode = earlierAttempt };
                w.Run.Known[attempt.Id] = $"source-attempt-{code}";
                db.JobAttempts.Add(attempt);
            }
            return Task.CompletedTask;
        });
        return id;
    }

    private static string OneTimeRequest(Guid sourceJobId, string order = OneTimeOrder) =>
        $"\"oneTimeInvoiceDelivery\":{{\"orderNumber\":\"{order}\",\"sourceJobId\":\"{sourceJobId}\"}}";

    // A return claim of the case's order, as the exchange re-send finds it; when asked, with the panel's own approval of it.
    private static async Task<Guid> Claim(World w, string code, string label, string? resolvedWith = ReturnCustomerRequestPolicy.Change, string? panelApproval = null)
    {
        var id = w.Run.NewId();
        w.Run.Known[id] = $"claim-{label}";
        await w.EditAsync(db =>
        {
            db.ReturnClaims.Add(new ReturnClaim
            {
                Id = id,
                TenantId = w.TenantId,
                ConnectionId = w.ConnectionId,
                OrderId = w.Cases[code].OrderId,
                ExternalClaimId = $"CLAIM-{label}",
                Status = ReturnClaimStatus.Approved,
                RawStatus = "Accepted",
                CustomerRequest = ReturnCustomerRequestPolicy.Change,
                ResolvedWith = resolvedWith,
                LastRemoteModifiedAt = Start.AddHours(-1),
                CreatedAt = Start.AddHours(-1),
                UpdatedAt = Start.AddHours(-1),
                Version = 1
            });
            if (panelApproval is not null)
            {
                var decision = new ReturnDecision
                {
                    Id = w.Run.NewId(),
                    TenantId = w.TenantId,
                    ClaimId = id,
                    Action = "APPROVE",
                    ReasonCode = panelApproval,
                    IdempotencyKey = $"golden-decision:{label}",
                    Status = "SUCCEEDED",
                    CreatedAt = Start.AddHours(-1)
                };
                w.Run.Known[decision.Id] = $"decision-{label}";
                db.ReturnDecisions.Add(decision);
            }
            return Task.CompletedTask;
        });
        return id;
    }

    private static string ExchangeRequest(Guid claimId) => $"\"exchangeResendClaimId\":\"{claimId}\"";

    private static void SetInvoiceDeliveryWrites(World w, bool open)
    {
        w.Run.Settings["FeatureFlags:ExternalWrites"] = "true";
        w.Run.Settings["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = open ? "true" : "false";
    }

    private static string? SentLink(InvoiceDeliveryCommand command)
    {
        using var body = JsonDocument.Parse(command.PayloadJson);
        return body.RootElement.GetProperty("invoiceLink").GetString();
    }

    // The send itself proves the invoice, with the link it was given (the panel's link is made by the run).
    private static Func<InvoiceDeliveryCommand, AdapterResult<InvoiceDeliveryResult>> AcceptVerifiedLink(CaseIds ids) =>
        command => AdapterResult<InvoiceDeliveryResult>.Success(new(command.ExternalPackageId, "SUBMITTED", true, ids.InvoiceNumber, SentLink(command)));

    // ---- a package reopened after a cancelled invoice ----

    // n11: the panel still shows the cancelled invoice; the reopened package gets the new link all the same, and the seller's
    // "Fatura Bekliyor" ends with it. The same package without the reopening, or no longer pending, gets none; a read that shows an
    // invoice itself stops the reopened one too.
    private async Task<World> N11ReopenedPackage()
    {
        static Spec Shown(string code, string? manual) => new(code)
        {
            PackageInvoiceStatus = MarketplaceInvoiceStatus.Invoiced,
            PackageInvoiceNumber = $"CANCELLED-{code}",
            PackageInvoiceUrl = "https://old.example.test/invoice.pdf",
            ManualInvoiceStatus = manual
        };
        var w = await World.CreateAsync(fixture, "N11", [
            Shown("o1", "PENDING"), Shown("o2", "PENDING"), Shown("o3", null), Shown("o4", "PENDING"), new Spec("o5") { ManualInvoiceStatus = "PENDING", OrderStatus = "PARTIALLY_RETURNED" }]);
        foreach (var code in new[] { "o1", "o3", "o4", "o5" }) await ReopenedAfterACancelledInvoice(w, code);
        await w.StepAsync("reopened-gets-the-new-link", w.Payload("o1"), Ports([Unverified, Proof()], [Accept()]));
        await w.StepAsync("pending-without-a-reopening", w.Payload("o2"), Ports([Unverified]));
        await w.StepAsync("reopened-but-no-longer-pending", w.Payload("o3"), Ports([Unverified]));
        await w.StepAsync("reopened-the-read-shows-an-invoice", w.Payload("o4"), Ports([Read("Invoiced")]));
        await w.StepAsync("reopened-nothing-shown", w.Payload("o5"), Ports([Unverified], [AcceptVerifiedLink(w.Cases["o5"])]));
        return w;
    }

    private async Task<World> PazaramaReopenedPackage()
    {
        var w = await World.CreateAsync(fixture, "PAZARAMA", [
            new Spec("o1") { PackageInvoiceStatus = MarketplaceInvoiceStatus.Invoiced, ManualInvoiceStatus = "PENDING", CustomerSnapshot = "{\"pazaramaOrderId\":\"pz-order-1\"}" },
            new Spec("o2") { PackageInvoiceStatus = MarketplaceInvoiceStatus.Invoiced, ManualInvoiceStatus = "PENDING" }]);
        foreach (var code in new[] { "o1", "o2" }) await ReopenedAfterACancelledInvoice(w, code);
        await w.StepAsync("reopened-gets-the-new-link", w.Payload("o1"), Ports([Unverified], [AcceptVerifiedLink(w.Cases["o1"])]));
        await w.StepAsync("reopened-the-read-shows-an-invoice", w.Payload("o2"), Ports([Read("Invoiced")]));
        return w;
    }

    // PTT AVM cannot tell a second link from the first: a reopened order whose lines still show an invoice goes to the seller panel.
    private async Task<World> PttAvmReopenedPackage()
    {
        static Spec Shown(string code) => new(code) { PackageInvoiceStatus = MarketplaceInvoiceStatus.Invoiced, ManualInvoiceStatus = "PENDING", Lines = [("L1", 1m, 0m)] };
        var w = await World.CreateAsync(fixture, "PTTAVM", [Shown("o1"), Shown("o2"), Shown("o3"), Shown("o4")]);
        foreach (var code in new[] { "o1", "o2", "o3" }) await ReopenedAfterACancelledInvoice(w, code);
        await w.StepAsync("reopened-the-lines-show-an-invoice", w.Payload("o1"), Ports([Read("Invoiced")]));
        await w.StepAsync("reopened-the-lines-show-none", w.Payload("o2"), Ports([Unverified, Proof()], [Accept()]));
        await w.StepAsync("reopened-no-clear-status", w.Payload("o3"), Ports([Read("SomethingElse")]));
        await w.StepAsync("not-reopened-the-lines-show-an-invoice", w.Payload("o4"), Ports([Read("Invoiced")]));
        return w;
    }

    // ---- the delivery's identity ----

    // A state written before the identity key holds its payload's hash: the same payload is the same delivery and takes the
    // identity key, another payload stops. The goldens mask the hash the marketplace is given, so it is asserted here.
    private async Task<World> TrendyolPayloadHashState()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [new Spec("h1"), new Spec("h2")]);
        foreach (var code in new[] { "h1", "h2" })
        {
            var ids = w.Cases[code];
            InvoiceDeliveryCommand? sent = null;
            await w.StepAsync($"rate-limited-{code}", w.Payload(code), Ports([Fresh], [command =>
            {
                sent = command;
                return SendFails(AdapterErrorClass.RateLimit, "TRENDYOL_RATE_LIMITED")(command);
            }]));
            Assert.Equal(Hash(InvoiceMarketplaceRetryPolicy.DeliveryIdentity(ids.InvoiceId, ids.PackageExternalIds[0], ids.InvoiceNumber)), sent!.RequestHash);
            var payloadHash = Hash(code == "h1" ? sent.PayloadJson : sent.PayloadJson + " ");
            await w.EditAsync(async db => await db.MarketplaceDeliveryStates.Where(x => x.TenantId == w.TenantId && x.InvoiceId == ids.InvoiceId)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.RequestHash, payloadHash)));
        }
        await w.StepAsync("same-payload-takes-the-identity", w.Payload("h1"), SendOnce());
        await w.StepAsync("another-payload-stops", w.Payload("h2"), Ports([Fresh]));
        return w;
    }

    // ---- the one-time Hepsiburada delivery ----

    // What the delivery state says to a one-time delivery the owner authorized, and how its one send may end.
    private async Task<World> HepsiburadaOneTimeStates()
    {
        static Spec Case(string code, string? state = null, string? error = null, string? reference = null) =>
            new(code) { OrderNumber = OneTimeOrder, InvoiceStatus = InvoiceStatus.MarketplaceFailed, State = state, StateError = error, StateReference = reference };
        static Spec Review(string code) =>
            new(code) { OrderNumber = OneTimeOrder, InvoiceStatus = InvoiceStatus.ManualReview, InvoiceLastErrorCode = InvoiceMarketplaceRetryPolicy.RepeatedRemoteFailure };
        var w = await World.CreateAsync(fixture, "HEPSIBURADA", [
            Case("a1"), Review("a2"), Case("a3", "FAILED", OneTimeInvoiceDeliveryPolicy.PriorNoWriteFailureCode), Case("a4", "FAILED", "HEPSIBURADA_INVOICE_REFUSED"),
            Case("a5", "FAILED", OneTimeInvoiceDeliveryPolicy.PriorNoWriteFailureCode, "PKG-a5"), Case("a6", "STARTED"), Case("a7", "UNKNOWN"),
            Case("a8", "UNKNOWN", InvoiceDeliveryRecoveryPolicy.HepsiburadaAcceptedButReadbackMissingErrorCode, "PKG-a8"), Case("a9", "SUBMITTED", reference: "PKG-a9"),
            Case("a10", "CONFIRMATION_RETRYABLE", reference: "PKG-a10"), Case("a11", "CONFIRMED", reference: "PKG-a11"), Case("a12", "RETRYABLE_FAILURE"),
            Case("b1"), Case("b2"), Case("b3"), Case("b4"), Case("b5"), Review("b6")]);
        async Task Step(string label, string code, GoldenInvoicePorts ports) => await w.StepAsync(label, w.Payload(code, extra: OneTimeRequest(await SourceJob(w, code))), ports);
        await Step("authorized", "a1", SendOnce());
        await Step("authorized-out-of-review", "a2", SendOnce());
        await Step("after-a-failure-that-wrote-nothing", "a3", SendOnce());
        await Step("after-another-failure", "a4", Ports());
        await Step("after-a-failure-with-a-reference", "a5", Ports());
        await Step("already-started", "a6", Ports());
        await Step("uncertain-and-none-shown", "a7", Ports([Fresh]));
        await Step("accepted-and-now-shown", "a8", Ports([Read("Invoiced")]));
        await Step("already-submitted", "a9", Ports());
        await Step("confirmation-repeated", "a10", Ports([Proof()]));
        await Step("already-confirmed", "a11", Ports());
        await Step("retryable-failure-is-no-ground", "a12", Ports());
        await Step("refused", "b1", Ports([Fresh], [SendFails(AdapterErrorClass.Validation, "HEPSIBURADA_INVOICE_REFUSED")]));
        await Step("rate-limited-is-not-retried", "b2", Ports([Fresh], [SendFails(AdapterErrorClass.RateLimit, "HEPSIBURADA_RATE_LIMITED")]));
        await Step("uncertain-goes-to-review", "b3", Ports([Fresh], [SendFails(AdapterErrorClass.Remote5xx, "HEPSIBURADA_REMOTE_ERROR")]));
        await Step("precheck-fails", "b4", Ports([ReadFails(AdapterErrorClass.Remote5xx, "HB_5XX")]));
        await Step("an-invoice-is-already-there", "b5", Ports([Read("Invoiced")]));
        await Step("in-review-and-proven", "b6", Ports([Read("Invoiced", true, w.Cases["b6"].InvoiceNumber)]));
        return w;
    }

    // What does not authorize a one-time delivery: nothing is read, sent or written. Two are authorized: a source job that ended
    // DELIVERY_ALREADY_FAILED after an attempt that wrote nothing is sent; one with an earlier uncertain attempt is read back, not sent.
    private async Task<World> HepsiburadaOneTimeRefusals()
    {
        static Spec Case(string code, InvoiceStatus status = InvoiceStatus.MarketplaceFailed, int attempts = 0, int packages = 1) =>
            new(code) { OrderNumber = OneTimeOrder, InvoiceStatus = status, RemoteErrorAttempts = attempts, Packages = packages };
        var w = await World.CreateAsync(fixture, "HEPSIBURADA", [
            Case("r1"), Case("r2"), Case("r3"), Case("r4"), Case("r5"), Case("r6"), Case("r7"), Case("r8"), Case("r9"), Case("r10", InvoiceStatus.MarketplacePending),
            Case("r11", attempts: 1), Case("r12", packages: 2), Case("r13")]);
        async Task Step(string label, string code, Guid source, GoldenInvoicePorts? ports = null) => await w.StepAsync(label, w.Payload(code, extra: OneTimeRequest(source)), ports ?? Ports());
        await w.StepAsync("another-authorized-order", w.Payload("r1", extra: OneTimeRequest(await SourceJob(w, "r1"), "4030000001")), Ports());
        await Step("source-job-does-not-exist", "r2", w.ConnectionId);
        await Step("source-job-of-another-type", "r3", await SourceJob(w, "r3", jobType: InvoicingJobTypes.InvoiceReconcile));
        await Step("source-job-did-not-fail", "r4", await SourceJob(w, "r4", status: JobStatus.Succeeded));
        await Step("source-job-failed-otherwise", "r5", await SourceJob(w, "r5", "HEPSIBURADA_REMOTE_ERROR"));
        await Step("already-failed-without-the-earlier-attempt", "r6", await SourceJob(w, "r6", OneTimeInvoiceDeliveryPolicy.DeliveryAlreadyFailedErrorCode));
        await Step("already-failed-after-an-attempt-that-wrote-nothing", "r7",
            await SourceJob(w, "r7", OneTimeInvoiceDeliveryPolicy.DeliveryAlreadyFailedErrorCode, JobStatus.Dead, earlierAttempt: OneTimeInvoiceDeliveryPolicy.PriorNoWriteFailureCode), SendOnce());
        await Step("source-job-of-another-invoice", "r8", await SourceJob(w, "r8", payload: w.Payload("r1")));
        await Step("source-job-without-an-invoice", "r9", await SourceJob(w, "r9", payload: "{}"));
        await Step("invoice-waits-for-the-marketplace", "r10", await SourceJob(w, "r10"));
        await Step("an-earlier-uncertain-attempt-becomes-the-state", "r11", await SourceJob(w, "r11"), Ports([Fresh]));
        await w.StepAsync("two-packages-and-none-named", w.PayloadWithoutPackage("r12", OneTimeRequest(await SourceJob(w, "r12"))), Ports());
        await Step("source-job-of-another-connection", "r13", await SourceJob(w, "r13", connectionId: w.ProviderId));
        return w;
    }

    // The other fixed stage invoice: read back while uncertain though it waits for the marketplace, then sent under its own
    // identity over a failure recorded under another, with the panel's link; another stage invoice of that order number is not it.
    private async Task<World> HepsiburadaOneTimeStageDocument()
    {
        var w = await World.CreateAsync(fixture, "HEPSIBURADA", [
            new Spec("sd1")
            {
                OrderNumber = OneTimeOrder,
                InvoiceId = Guid.Parse("01a121b0-28bf-7bc7-9e3e-0c1ca397c0ae"),
                State = "UNKNOWN",
                StateError = InvoiceDeliveryRecoveryPolicy.HepsiburadaAcceptedButReadbackMissingErrorCode,
                StateReference = "PKG-sd1",
                StateOtherIdentity = true
            },
            new Spec("sd2") { OrderNumber = OneTimeOrder, InvoiceStatus = InvoiceStatus.MarketplaceFailed }], providerEnvironment: "STAGE");
        var request = w.Payload("sd1", extra: OneTimeRequest(await SourceJob(w, "sd1")));
        await w.StepAsync("uncertain-nothing-clear", request, Ports([Read("Unknown")]));
        await w.StepAsync("failed-under-another-identity", request, SendOnce(), setup: () => w.EditAsync(async db =>
        {
            await db.MarketplaceDeliveryStates.Where(x => x.TenantId == w.TenantId && x.InvoiceId == w.Cases["sd1"].InvoiceId).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.Status, "FAILED").SetProperty(x => x.ErrorCode, OneTimeInvoiceDeliveryPolicy.PriorNoWriteFailureCode).SetProperty(x => x.ExternalReference, (string?)null));
            await db.Invoices.Where(x => x.TenantId == w.TenantId && x.Id == w.Cases["sd1"].InvoiceId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, InvoiceStatus.MarketplaceFailed));
        }));
        await w.StepAsync("another-stage-invoice", w.Payload("sd2", extra: OneTimeRequest(await SourceJob(w, "sd2"))), Ports([Fresh]));
        return w;
    }

    private async Task<World> TrendyolHepsiburadaOnlyRequests()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [
            new Spec("t1") { OrderNumber = OneTimeOrder, InvoiceStatus = InvoiceStatus.MarketplaceFailed },
            new Spec("t2") { InvoiceStatus = InvoiceStatus.Completed, State = "CONFIRMED", StateReference = "PKG-t2", StateLink = ProviderUrl("t2") }]);
        SetInvoiceDeliveryWrites(w, open: true);
        await w.StepAsync("one-time-delivery", w.Payload("t1", extra: OneTimeRequest(await SourceJob(w, "t1"))), Ports());
        await w.StepAsync("exchange-resend", w.Payload("t2", extra: ExchangeRequest(await Claim(w, "t2", "t2"))), Ports());
        return w;
    }

    // ---- the exchange re-send ----

    private static Spec Delivered(string code, string? link = null) =>
        new(code) { InvoiceStatus = InvoiceStatus.Completed, State = "CONFIRMED", StateReference = $"PKG-{code}", StateLink = link, PackageInvoiceStatus = MarketplaceInvoiceStatus.Invoiced };

    // A claim closed as an exchange sends the delivered link again (the one the delivery recorded, else the document's), and every end
    // of that send. The goldens mask the request's hash, so it is asserted here.
    private async Task<World> HepsiburadaExchangeResend()
    {
        var w = await World.CreateAsync(fixture, "HEPSIBURADA", [
            Delivered("x1", $"{PublicBaseUrl}/api/v1/public/invoice-documents/KNOWNTOKEN/content"), Delivered("x2"), Delivered("x3"), Delivered("x4"), Delivered("x5"), Delivered("x6"), Delivered("x7")]);
        SetInvoiceDeliveryWrites(w, open: true);
        var first = await Claim(w, "x1", "x1");
        InvoiceDeliveryCommand? sent = null;
        await w.StepAsync("resent-with-the-recorded-link", w.Payload("x1", extra: ExchangeRequest(first)), Ports(null, [command =>
        {
            sent = command;
            return Accept()(command);
        }]));
        Assert.Equal(Hash($"exchange-resend:{first:N}:{w.Cases["x1"].InvoiceId:N}:{w.Cases["x1"].PackageIds[0]:N}"), sent!.RequestHash);
        await w.StepAsync("run-again", w.Payload("x1", extra: ExchangeRequest(first)), Ports(null, [Accept()]));
        await w.StepAsync("approved-in-the-panel-with-the-document-link", w.Payload("x2", extra: ExchangeRequest(await Claim(w, "x2", "x2", resolvedWith: null, panelApproval: "Change"))), Ports(null, [Accept()]));
        await w.StepAsync("refused", w.Payload("x3", extra: ExchangeRequest(await Claim(w, "x3", "x3"))), Ports(null, [SendFails(AdapterErrorClass.Validation, "HEPSIBURADA_INVOICE_REFUSED")]));
        await w.StepAsync("rate-limited", w.Payload("x4", extra: ExchangeRequest(await Claim(w, "x4", "x4"))), Ports(null, [SendFails(AdapterErrorClass.RateLimit, "HEPSIBURADA_RATE_LIMITED")]));
        var broken = Ports();
        broken.SendThrows = () => new InvalidOperationException("golden: broken");
        await w.StepAsync("exception", w.Payload("x5", extra: ExchangeRequest(await Claim(w, "x5", "x5"))), broken);
        var timeout = Ports();
        timeout.SendThrows = () => new OperationCanceledException("golden: timeout");
        await w.StepAsync("timeout", w.Payload("x6", extra: ExchangeRequest(await Claim(w, "x6", "x6"))), timeout);
        using var cancellation = new CancellationTokenSource();
        var cancelled = Ports();
        cancelled.SendThrows = () =>
        {
            cancellation.Cancel();
            return new OperationCanceledException(cancellation.Token);
        };
        await w.StepAsync("job-cancelled", w.Payload("x7", extra: ExchangeRequest(await Claim(w, "x7", "x7"))), cancelled, expectThrow: true, cancellationToken: cancellation.Token);
        return w;
    }

    // What stops an exchange re-send before anything is sent.
    private async Task<World> HepsiburadaExchangeStops()
    {
        var w = await World.CreateAsync(fixture, "HEPSIBURADA", [
            Delivered("y1", ProviderUrl("y1")), new Spec("y2") { InvoiceStatus = InvoiceStatus.Cancelled, State = "CONFIRMED", StateReference = "PKG-y2" },
            new Spec("y3") { InvoiceStatus = InvoiceStatus.Completed, OrderStatus = "CANCELLED", State = "CONFIRMED", StateReference = "PKG-y3" }, new Spec("y4") { State = "UNKNOWN", StateReference = "PKG-y4" },
            new Spec("y5") { InvoiceStatus = InvoiceStatus.Completed, Pdf = false, State = "CONFIRMED", StateReference = "PKG-y5", StateLink = ProviderUrl("y5") }, new Spec("y6") { InvoiceStatus = InvoiceStatus.Completed },
            Delivered("y7", "http://efaturam.example.test/documents/y7/invoice")]);
        SetInvoiceDeliveryWrites(w, open: true);
        async Task Step(string label, string code, Guid claim) => await w.StepAsync(label, w.Payload(code, extra: ExchangeRequest(claim)), Ports());
        await Step("closed-with-a-refund", "y1", await Claim(w, "y1", "refund", ReturnCustomerRequestPolicy.Refund));
        await Step("outcome-unknown", "y1", await Claim(w, "y1", "unknown", resolvedWith: null));
        await Step("claim-does-not-exist", "y1", w.ConnectionId);
        await Step("claim-of-another-order", "y1", await Claim(w, "y2", "other-order"));
        var claim = await Claim(w, "y1", "y1");
        await w.StepAsync("no-package-named", w.PayloadWithoutPackage("y1", ExchangeRequest(claim)), Ports());
        await w.StepAsync("claim-id-not-an-id-is-an-ordinary-delivery", w.Payload("y1", extra: "\"exchangeResendClaimId\":\"seven\""), Ports());
        await Step("invoice-cancelled", "y2", await Claim(w, "y2", "y2"));
        await Step("order-cancelled", "y3", await Claim(w, "y3", "y3"));
        await Step("delivery-not-confirmed", "y4", await Claim(w, "y4", "y4"));
        await Step("no-document", "y5", await Claim(w, "y5", "y5"));
        await Step("no-delivery-record", "y6", await Claim(w, "y6", "y6"));
        await Step("link-not-https", "y7", await Claim(w, "y7", "y7"));
        SetInvoiceDeliveryWrites(w, open: false);
        await Step("writes-closed", "y1", claim);
        return w;
    }

    // ---- the sends of the other marketplaces ----

    // n11 keeps one panel link over every attempt: retried after a rate limit, refused, proven by the send itself, accepted but not readable.
    private async Task<World> N11SendOutcomes()
    {
        var w = await World.CreateAsync(fixture, "N11", [new Spec("s1"), new Spec("s2"), new Spec("s3") { OrderStatus = "PARTIALLY_RETURNED" }, new Spec("s4"), new Spec("s5")]);
        var links = new List<string?>();
        await w.StepAsync("rate-limited", w.Payload("s1"), Ports([Unverified], [command =>
        {
            links.Add(SentLink(command));
            return SendFails(AdapterErrorClass.RateLimit, "N11_RATE_LIMITED")(command);
        }]));
        await w.StepAsync("retried", w.Payload("s1"), Ports([Unverified, Proof()], [command =>
        {
            links.Add(SentLink(command));
            return Accept()(command);
        }]));
        Assert.Equal(links[0], links[1]);
        await w.StepAsync("refused", w.Payload("s2"), Ports([Unverified], [SendFails(AdapterErrorClass.Validation, "N11_INVOICE_REFUSED")]));
        await w.StepAsync("verified-by-the-send-partly-returned", w.Payload("s3"), Ports([Unverified], [AcceptVerifiedLink(w.Cases["s3"])]));
        await w.StepAsync("accepted-and-not-readable", w.Payload("s4"), Ports([Unverified, Unverified], [Accept()]));
        await w.StepAsync("accepted-and-not-readable-again", w.Payload("s4"), Ports([Unverified]));
        await w.StepAsync("precheck-fails", w.Payload("s5"), Ports([ReadFails(AdapterErrorClass.TransientNetwork, "N11_DOWN")]));
        return w;
    }

    private async Task<World> PazaramaUncertainResend()
    {
        var panel = $"{PublicBaseUrl}/api/v1/public/invoice-documents/KNOWNTOKEN/content";
        var w = await World.CreateAsync(fixture, "PAZARAMA", [
            new Spec("u1") { CustomerSnapshot = "{\"pazaramaOrderId\":\"pz-order-1\"}" }, new Spec("u2") { State = "STARTED", StateReference = "PKG-u2", StateLink = panel, PanelDocumentUrl = panel },
            new Spec("u3"), new Spec("u4") { OrderStatus = "PARTIALLY_RETURNED" }]);
        await w.StepAsync("send-is-uncertain", w.Payload("u1"), Ports([Unverified], [SendFails(AdapterErrorClass.Remote5xx, "PAZARAMA_5XX")]));
        await w.StepAsync("too-early-to-resend", w.Payload("u1"), Ports());
        await w.StepAsync("due-resend", w.Payload("u1"), Ports([Unverified], [AcceptVerifiedLink(w.Cases["u1"])]), setup: () =>
        {
            w.Clock.Advance(TimeSpan.FromMinutes(20));
            return Task.CompletedTask;
        });
        await w.StepAsync("crashed-after-started-is-resent", w.Payload("u2"), Ports([Unverified], [AcceptVerifiedLink(w.Cases["u2"])]));
        await w.StepAsync("refused", w.Payload("u3"), Ports([Unverified], [SendFails(AdapterErrorClass.Validation, "PAZARAMA_INVOICE_REFUSED")]));
        await w.StepAsync("partly-returned", w.Payload("u4"), Ports([Unverified], [AcceptVerifiedLink(w.Cases["u4"])]));
        return w;
    }

    private async Task<World> PttAvmSendOutcomes()
    {
        static Spec Case(string code, string orderStatus = "DELIVERED") => new(code) { OrderStatus = orderStatus, Lines = [("L1", 1m, 0m)] };
        var w = await World.CreateAsync(fixture, "PTTAVM", [Case("p1"), Case("p2"), Case("p3", "PARTIALLY_RETURNED"), new Spec("p4")]);
        await w.StepAsync("send-is-uncertain", w.Payload("p1"), Ports([Unverified], [SendFails(AdapterErrorClass.TransientNetwork, "PTT_TIMEOUT")]));
        await w.StepAsync("too-early-nothing-is-read", w.Payload("p1"), Ports());
        await w.StepAsync("refused", w.Payload("p2"), Ports([Unverified], [SendFails(AdapterErrorClass.Validation, "PTT_INVOICE_REFUSED")]));
        await w.StepAsync("partly-returned", w.Payload("p3"), Ports([Unverified, Proof()], [Accept()]));
        await w.StepAsync("no-lines", w.Payload("p4"), Ports([Unverified], [AcceptVerifiedLink(w.Cases["p4"])]));
        return w;
    }

    private async Task<World> HepsiburadaSendOutcomes()
    {
        var w = await World.CreateAsync(fixture, "HEPSIBURADA", [
            new Spec("s1"), new Spec("s2"), new Spec("s3"), new Spec("s4") { OrderStatus = "PARTIALLY_RETURNED" }, new Spec("s5"), new Spec("s6"), new Spec("s7") { Packages = 2 }]);
        await w.StepAsync("refused", w.Payload("s1"), Ports([Fresh], [SendFails(AdapterErrorClass.Validation, "HEPSIBURADA_INVOICE_REFUSED")]));
        await w.StepAsync("rate-limited", w.Payload("s2"), Ports([Fresh], [SendFails(AdapterErrorClass.RateLimit, "HEPSIBURADA_RATE_LIMITED")]));
        await w.StepAsync("server-error", w.Payload("s3"), Ports([Fresh], [SendFails(AdapterErrorClass.Remote5xx, "HEPSIBURADA_REMOTE_ERROR")]));
        await w.StepAsync("server-error-then-sent-again", w.Payload("s3"), Ports([Fresh, Fresh, Proof()], [Accept()]));
        await w.StepAsync("verified-by-the-send-partly-returned", w.Payload("s4"), Ports([Fresh], [AcceptVerified(w.Cases["s4"])]));
        await w.StepAsync("accepted-readback-missing", w.Payload("s5"), Ports([Fresh], [SendFails(AdapterErrorClass.BusinessConflict, InvoiceDeliveryRecoveryPolicy.HepsiburadaAcceptedButReadbackMissingErrorCode)]));
        await w.StepAsync("accepted-and-shown-later", w.Payload("s5"), Ports([Read("Invoiced")]));
        await w.StepAsync("shown-without-a-number-after-the-send", w.Payload("s6"), Ports([Fresh, Read("Invoiced")], [Accept()]));
        await w.StepAsync("both-packages", w.PayloadWithoutPackage("s7"), Ports([Fresh, Proof(), Fresh, Proof()], [Accept(), Accept()]));
        return w;
    }

    // Shopify: the sends' ends, and an accepted delivery recorded before links were kept, confirmed by the document's link.
    private async Task<World> ShopifySendOutcomes()
    {
        var w = await World.CreateAsync(fixture, "SHOPIFY", [
            new Spec("s1") { ExternalOrderId = "7001" }, new Spec("s2") { ExternalOrderId = "7002" }, new Spec("s3") { ExternalOrderId = "7003", OrderStatus = "PARTIALLY_RETURNED" },
            new Spec("s4") { ExternalOrderId = "7004", State = "SUBMITTED", StateReference = "PKG-s4" }, new Spec("s5") { ExternalOrderId = "7005", State = "SUBMITTED", StateReference = "" }, new Spec("s6") { ExternalOrderId = "7006" }]);
        await w.StepAsync("refused", w.Payload("s1"), Ports([Fresh], [SendFails(AdapterErrorClass.Validation, "SHOPIFY_INVOICE_REFUSED")]));
        await w.StepAsync("server-error", w.Payload("s2"), Ports([Fresh], [SendFails(AdapterErrorClass.Remote5xx, "SHOPIFY_5XX")]));
        await w.StepAsync("none-read-back-sent-again", w.Payload("s2"), Ports([Fresh, Fresh, Proof()], [Accept()]), setup: () => w.EditAsync(async db =>
            await db.ShipmentPackages.Where(x => x.TenantId == w.TenantId && x.Id == w.Cases["s2"].PackageIds[0]).ExecuteUpdateAsync(set => set.SetProperty(x => x.MarketplaceInvoiceObservedAt, Start.AddDays(1)))));
        await w.StepAsync("verified-by-the-send-partly-returned", w.Payload("s3"), Ports([Fresh], [AcceptVerified(w.Cases["s3"])]));
        await w.StepAsync("submitted-without-its-link", w.Payload("s4"), Ports([Proof()]));
        await w.StepAsync("submitted-without-a-reference", w.Payload("s5"), Ports());
        await w.StepAsync("another-invoice-in-the-metafields", w.Payload("s6"), Ports([Fresh, Read("INVOICE_MISMATCH")], [Accept()]));
        return w;
    }

    // ---- several packages, several workers ----

    // A run that ends with its own note ends there: the invoice's second package is not looked at, whether the note comes from the
    // uncertain first package's wait or from its send.
    private async Task<World> N11NoteEndsTheRun()
    {
        var panel = $"{PublicBaseUrl}/api/v1/public/invoice-documents/KNOWNTOKEN/content";
        var w = await World.CreateAsync(fixture, "N11", [
            new Spec("m1") { Packages = 2, State = "UNKNOWN", StateReference = "PKG-m1", StateLink = panel, PanelDocumentUrl = panel, StateUpdatedAt = Start }, new Spec("m2") { Packages = 2 }, new Spec("m3") { Packages = 2 }]);
        await w.StepAsync("first-package-waits", w.PayloadWithoutPackage("m1"), Ports());
        await w.StepAsync("first-send-is-uncertain", w.PayloadWithoutPackage("m2"), Ports([Unverified], [SendFails(AdapterErrorClass.Remote5xx, "N11_5XX")]));
        await w.StepAsync("both-packages", w.PayloadWithoutPackage("m3"), Ports([Unverified, Proof(), Unverified, Proof()], [Accept(), Accept()]));
        return w;
    }

    // Two workers on one delivery: the other one recorded its attempt while this one read the marketplace, finished the whole
    // delivery, or changed the record. The record is unique for the invoice and the package, so this one's save fails before
    // anything is sent.
    private async Task<World> TrendyolTwoWorkers()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [new Spec("c1"), new Spec("c2"), new Spec("c3") { State = "RETRYABLE_FAILURE", StateReference = "PKG-c3", StateLink = ProviderUrl("c3") }]);
        var stateId = w.Run.NewId();
        w.Run.Known[stateId] = "other-worker-state";
        var started = Ports([Fresh], [Accept()]);
        started.WhileReading = _ => w.EditAsync(db =>
        {
            var ids = w.Cases["c1"];
            db.MarketplaceDeliveryStates.Add(new MarketplaceDeliveryState
            {
                Id = stateId,
                TenantId = w.TenantId,
                InvoiceId = ids.InvoiceId,
                ConnectionId = w.ConnectionId,
                PackageId = ids.PackageIds[0],
                AttemptNumber = 1,
                ExternalIdempotencyKey = $"delivery:{ids.InvoiceId:N}:{ids.PackageIds[0]:N}",
                RequestHash = "h",
                DeliveryType = "LINK",
                Status = "STARTED",
                CreatedAt = Start,
                UpdatedAt = Start,
                Version = 1
            });
            return Task.CompletedTask;
        });
        await w.StepAsync("the-other-worker-started", w.Payload("c1"), started, expectThrow: true);
        await w.StepAsync("run-again-after-the-other-worker-started", w.Payload("c1"), Ports());
        var delivered = Ports([Fresh], [Accept()]);
        delivered.WhileReading = _ => w.StepAsync("the-other-worker-delivers", w.Payload("c2"), SendOnce());
        await w.StepAsync("the-other-worker-delivered", w.Payload("c2"), delivered, expectThrow: true);
        await w.StepAsync("run-again-after-the-other-worker-delivered", w.Payload("c2"), Ports());
        var changed = Ports([Fresh], [Accept()]);
        changed.WhileReading = _ => w.EditAsync(async db => await db.MarketplaceDeliveryStates.Where(x => x.TenantId == w.TenantId && x.InvoiceId == w.Cases["c3"].InvoiceId)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Version, x => x.Version + 1)));
        await w.StepAsync("the-other-worker-changed-the-record", w.Payload("c3"), changed, expectThrow: true);
        return w;
    }

    // ---- requests and invoices the delivery cannot work with ----

    private async Task<World> TrendyolUnreadableRequests()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [new Spec("q1"), new Spec("q2"), new Spec("q3")]);
        var invoice = w.Cases["q1"].InvoiceId;
        await w.StepAsync("not-json", "{not json", Ports());
        // A request that is JSON but not an object is not refused: the exception leaves the job (pinned as it is).
        await w.StepAsync("not-an-object", "[]", Ports(), expectThrow: true);
        await w.StepAsync("no-invoice-id", "{}", Ports());
        await w.StepAsync("invoice-id-not-an-id", "{\"invoiceId\":\"seven\"}", Ports());
        await w.StepAsync("one-time-not-an-object", $"{{\"invoiceId\":\"{invoice}\",\"oneTimeInvoiceDelivery\":7}}", Ports());
        await w.StepAsync("one-time-without-a-source-job", $"{{\"invoiceId\":\"{invoice}\",\"oneTimeInvoiceDelivery\":{{\"orderNumber\":\"{OneTimeOrder}\"}}}}", Ports());
        await w.StepAsync("one-time-source-job-not-an-id", $"{{\"invoiceId\":\"{invoice}\",\"oneTimeInvoiceDelivery\":{{\"orderNumber\":\"{OneTimeOrder}\",\"sourceJobId\":\"seven\"}}}}", Ports());
        await w.StepAsync("package-id-not-an-id-takes-the-order-s-packages", $"{{\"invoiceId\":\"{invoice}\",\"packageId\":\"seven\"}}", SendOnce());
        await w.StepAsync("no-live-package", w.PayloadWithoutPackage("q2"), Ports(), setup: () => w.EditAsync(async db =>
            await db.ShipmentPackages.Where(x => x.TenantId == w.TenantId && x.Id == w.Cases["q2"].PackageIds[0]).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, ShipmentPackageStatus.Cancelled))));
        await w.StepAsync("package-of-another-connection", w.Payload("q3"), Ports(), setup: () => w.EditAsync(async db =>
            await db.ShipmentPackages.Where(x => x.TenantId == w.TenantId && x.Id == w.Cases["q3"].PackageIds[0]).ExecuteUpdateAsync(set => set.SetProperty(x => x.ConnectionId, w.ProviderId))));
        return w;
    }

    // An invoice a background job may not move keeps its status: a proven delivery is recorded without completing it and a repeated
    // confirmation does not start. A failed one that is proven completes; an authoritative read must match number and link.
    private async Task<World> TrendyolOtherInvoiceStatuses()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [
            new Spec("i1") { InvoiceStatus = InvoiceStatus.Ready }, new Spec("i2") { InvoiceStatus = InvoiceStatus.UnknownResult, State = "CONFIRMATION_RETRYABLE", StateReference = "PKG-i2" },
            new Spec("i3") { InvoiceStatus = InvoiceStatus.MarketplaceFailed }, new Spec("i4") { InvoiceStatus = InvoiceStatus.Accepted, InvoiceLastErrorCode = "EARLIER_ERROR" }]);
        await w.StepAsync("ready-and-proven", w.Payload("i1"), Ports([Read("Invoiced", true, w.Cases["i1"].InvoiceNumber)]));
        await w.StepAsync("confirmation-not-started", w.Payload("i2"), Ports());
        await w.StepAsync("failed-and-proven", w.Payload("i3"), Ports([Read("Invoiced", true, null, w.Cases["i3"].PdfUrl)]));
        await w.StepAsync("number-matches-the-link-does-not", w.Payload("i4"), Ports([Read("Invoiced", true, w.Cases["i4"].InvoiceNumber, "https://other.example.test/x", authoritative: true)]));
        return w;
    }

    // E-Faturam's URL missing on the other marketplaces that take it: stopped, no panel link in its place.
    private async Task<World> ProviderLinkMissing(string platform)
    {
        var w = await World.CreateAsync(fixture, platform, [
            new Spec("l1") { ExternalOrderId = "7101", PdfUrl = "" }, new Spec("l2") { ExternalOrderId = "7102", Pdf = false }, new Spec("l3") { ExternalOrderId = "7103", PdfUrl = "http://efaturam.example.test/l3" }]);
        await w.StepAsync("url-missing", w.Payload("l1"), Ports([Fresh]));
        await w.StepAsync("no-document", w.Payload("l2"), Ports([Fresh]));
        await w.StepAsync("url-not-https", w.Payload("l3"), Ports([Fresh]));
        return w;
    }
}
