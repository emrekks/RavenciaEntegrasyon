using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The safety net for moving the cancellation and the status read out of InvoicingJobProcessor (slice I-g, 16 Dec 2026): the
// INVOICE_CANCELLATION job (it cancels a fiscal invoice at the provider) and the INVOICE_RECONCILE job (it reads one, and settles a
// submission whose answer was lost), on the same invented stores as the delivery scenarios, with a scripted provider port and a
// marketplace port that must never be called (E-Faturam is never reached). Every step pins the job's result (or the exception it let
// out), in one list and in their order every provider call (idempotency key, deadline, body) and every save (its transaction, the rows
// and, of a changed row, which columns), and how many times the clock was read; the end pins every row of the tenant: the invoice,
// its attempts, the jobs queued and closed, the links to take back, the audit trace of the request. The goldens must not change.
// The world's part (the runs, the rows left by earlier runs, the ports) is in CancelReconcile.World.
public sealed partial class InvoiceDeliveryCharacterizationPostgreSqlTests
{
    private static readonly string[] CancelReconcileScenarioNames =
    [
        "cancel-answers", "cancel-already-cancelled", "cancel-other-statuses", "cancel-failures", "cancel-refusals", "cancel-in-flight", "cancel-two-workers",
        "reconcile-pending-cancellation", "reconcile-submitted", "reconcile-refused-invoice", "reconcile-past-acceptance", "reconcile-owner-review", "reconcile-read-failures",
        "reconcile-uncertain-submission", "reconcile-superseded-attempt", "reconcile-refusals", "reconcile-two-workers", "reconcile-in-the-stage-probe"
    ];

    public static TheoryData<string> CancelReconcileScenarios => new(CancelReconcileScenarioNames);

    [PostgreSqlTheory]
    [MemberData(nameof(CancelReconcileScenarios))]
    public async Task ACancellationOrAStatusReadSendsAndStoresTheSameThings(string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var w = await CancelReconcileScenario(scenario);
        await w.MatchesAsync($"InvoiceCancellations/{scenario}.golden.json");
    }

    private Task<World> CancelReconcileScenario(string scenario) => scenario switch
    {
        "cancel-answers" => CancelAnswers(),
        "cancel-already-cancelled" => CancelAlreadyCancelled(),
        "cancel-other-statuses" => CancelOtherStatuses(),
        "cancel-failures" => CancelFailures(),
        "cancel-refusals" => CancelRefusals(),
        "cancel-in-flight" => CancelInFlight(),
        "cancel-two-workers" => CancelTwoWorkers(),
        "reconcile-pending-cancellation" => ReconcilePendingCancellation(),
        "reconcile-submitted" => ReconcileSubmitted(),
        "reconcile-refused-invoice" => ReconcileRefusedInvoice(),
        "reconcile-past-acceptance" => ReconcilePastAcceptance(),
        "reconcile-owner-review" => ReconcileOwnerReview(),
        "reconcile-read-failures" => ReconcileReadFailures(),
        "reconcile-uncertain-submission" => ReconcileUncertainSubmission(),
        "reconcile-superseded-attempt" => ReconcileSupersededAttempt(),
        "reconcile-refusals" => ReconcileRefusals(),
        "reconcile-two-workers" => ReconcileTwoWorkers(),
        "reconcile-in-the-stage-probe" => ReconcileInTheStageProbe(),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null)
    };

    // ---- the answers the scripted provider gives ----

    private static Func<ExternalInvoiceReference, AdapterResult<InvoiceRemoteStatus>> Status(string canonical, string raw = "205", string? number = null, string? ettn = null, bool terminal = true) =>
        reference => AdapterResult<InvoiceRemoteStatus>.Success(new(reference.ExternalReference, raw, canonical, number, ettn, terminal));

    private static Func<ExternalInvoiceReference, AdapterResult<InvoiceRemoteStatus>> StatusFails(AdapterErrorClass errorClass, string code = "GOLDEN_STATUS_UNREADABLE", TimeSpan? retryAfter = null) =>
        _ => AdapterResult<InvoiceRemoteStatus>.Failure(new(errorClass, code, $"golden: {code}", null, retryAfter, "remote-read"));

    private static readonly Func<ExternalInvoiceReference, AdapterResult<InvoiceRemoteStatus>> RemoteAccepted = Status("ACCEPTED");
    private static readonly Func<ExternalInvoiceReference, AdapterResult<InvoiceRemoteStatus>> RemoteCancelled = Status("CANCELLED", "400");
    private static readonly Func<ExternalInvoiceReference, AdapterResult<InvoiceRemoteStatus>> RemotePending = Status("PENDING", "100", terminal: false);

    private static Func<InvoiceCancellation, AdapterResult<InvoiceCancellationResult>> CancelAnswer(string canonical, string raw = "CANCELLATION_SUBMITTED") =>
        command => AdapterResult<InvoiceCancellationResult>.Success(new(command.ExternalReference, raw, canonical, canonical == "CANCELLED"));

    private static Func<InvoiceCancellation, AdapterResult<InvoiceCancellationResult>> CancelFails(AdapterErrorClass errorClass, string code, TimeSpan? retryAfter = null) =>
        _ => AdapterResult<InvoiceCancellationResult>.Failure(new(errorClass, code, $"golden: {code}", null, retryAfter, "remote-cancel"));

    private static GoldenProvider Provider(Func<ExternalInvoiceReference, AdapterResult<InvoiceRemoteStatus>>[]? statuses = null,
        Func<InvoiceCancellation, AdapterResult<InvoiceCancellationResult>>[]? cancels = null) => new() { Statuses = [.. statuses ?? []], Cancels = [.. cancels ?? []] };

    private static GoldenProvider CancelOnce() => Provider([RemoteAccepted], [CancelAnswer("PENDING")]);

    private static GoldenProvider CancelledAtOnce() => Provider([RemoteAccepted], [CancelAnswer("CANCELLED", "CANCELLED")]);

    private static Spec Cancelling(string code, string? state = null) => new(code)
    {
        InvoiceStatus = InvoiceStatus.CancellationPending,
        State = state,
        StateReference = state is null ? null : $"PKG-{code}",
        StateLink = state is null ? null : ProviderUrl(code)
    };

    private static Spec Invoiced(string code, InvoiceStatus status, string? lastError = null) => new(code) { InvoiceStatus = status, InvoiceLastErrorCode = lastError };

    // ---- the cancellation ----

    // The provider takes the request: "pending" queues a status read of its own per request (the same request run again queues no
    // second one, a later request does), also for an invoice whose link the marketplace holds; "cancelled" at once takes the link
    // back and closes the delivery jobs that wait or stopped.
    private async Task<World> CancelAnswers()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [Cancelling("a1", "CONFIRMED"), Cancelling("a2", "CONFIRMED"), Cancelling("a3"), Cancelling("a4", "RETRYABLE_FAILURE")]);
        await w.AddDeliveryJobsAsync("a1", JobStatus.ManualReview, JobStatus.RetryScheduled);
        await w.AddDeliveryJobsAsync("a2", JobStatus.ManualReview, JobStatus.Blocked, JobStatus.Pending);
        await w.CancelAsync("pending-after-delivery", "a1", CancelOnce());
        await w.CancelAsync("the-same-request-again", "a1", CancelOnce(), correlation: "pending-after-delivery");
        await w.CancelAsync("a-later-request", "a1", CancelOnce());
        await w.CancelAsync("cancelled-at-once-after-delivery", "a2", CancelledAtOnce());
        await w.CancelAsync("cancelled-at-once-never-delivered", "a3", CancelledAtOnce());
        await w.CancelAsync("an-unknown-answer-waits", "a4", Provider([RemoteAccepted], [CancelAnswer("SOMETHING_NEW", "SOMETHING_NEW")]));
        return w;
    }

    // Already cancelled at the provider (a lost answer, a retry, the portal): closed here, nothing is requested.
    private async Task<World> CancelAlreadyCancelled()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [Cancelling("b1", "CONFIRMED"), Cancelling("b2"), Invoiced("b3", InvoiceStatus.CancellationRejected, "REMOTE_STATUS_300")]);
        await w.AddDeliveryJobsAsync("b1", JobStatus.Dead, JobStatus.RetryScheduled);
        await w.ChangeInvoiceAsync("b3", invoice => invoice.InvoiceNumber = null);
        await w.CancelAsync("delivered-link-comes-off", "b1", Provider([RemoteCancelled]));
        await w.CancelAsync("run-again", "b1", Provider([RemoteCancelled]));
        await w.CancelAsync("never-delivered", "b2", Provider([RemoteCancelled]));
        await w.CancelAsync("the-answer-s-number-is-not-kept", "b3", Provider([Status("CANCELLED", "400", "DAP2030999999993", Ettn(3))]));
        return w;
    }

    // A status that cannot be read, or says anything but cancelled, changes nothing: the request decides. It is sent only while the
    // owner's request stands (16 Dec 2026): a completed invoice, or one in review for another reason, is read and nothing more.
    private async Task<World> CancelOtherStatuses()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [
            Cancelling("c1"), Cancelling("c2"), Cancelling("c3"), Cancelling("c4"), Invoiced("c5", InvoiceStatus.Completed), Invoiced("c6", InvoiceStatus.ManualReview, "OWNER_REVIEW")]);
        await w.CancelAsync("status-unreadable", "c1", Provider([StatusFails(AdapterErrorClass.TransientNetwork)], [CancelAnswer("PENDING")]));
        await w.CancelAsync("status-not-found", "c2", Provider([StatusFails(AdapterErrorClass.NotFound)], [CancelAnswer("CANCELLED", "CANCELLED")]));
        await w.CancelAsync("status-refused", "c3", Provider([Status("REJECTED", "300")], [CancelAnswer("PENDING")]));
        await w.CancelAsync("status-pending", "c4", Provider([RemotePending], [CancelAnswer("PENDING")]));
        await w.CancelAsync("a-completed-invoice", "c5", CancelOnce());
        await w.CancelAsync("an-invoice-in-review", "c6", CancelOnce());
        return w;
    }

    // Every class of failed request: what the invoice becomes, the job's result and its pause; then the retry of one.
    private async Task<World> CancelFailures()
    {
        var classes = Enum.GetValues<AdapterErrorClass>();
        var w = await World.CreateAsync(fixture, "TRENDYOL", [.. classes.Select((_, index) => Cancelling($"d{index + 1}")), Cancelling("e1", "CONFIRMED"), Cancelling("e2")]);
        await w.AddDeliveryJobsAsync("e1", JobStatus.ManualReview, JobStatus.Pending);
        for (var index = 0; index < classes.Length; index++)
            await w.CancelAsync($"fails-{classes[index]}", $"d{index + 1}", Provider([RemoteAccepted], [CancelFails(classes[index], $"GOLDEN_{classes[index]}")]));
        await w.CancelAsync("a-conflict-with-a-pause", "e1", Provider([RemoteAccepted], [CancelFails(AdapterErrorClass.BusinessConflict, "GOLDEN_CONFLICT", TimeSpan.FromMinutes(17))]));
        await w.CancelAsync("rate-limited-with-a-pause", "e2", Provider([RemoteAccepted], [CancelFails(AdapterErrorClass.RateLimit, "GOLDEN_RATE_LIMIT", TimeSpan.FromSeconds(45))]));
        await w.CancelAsync("the-retry-after-the-conflict", "e1", CancelOnce(), correlation: "a-conflict-with-a-pause");
        await w.CancelAsync("a-new-request-after-a-refusal", "d5", CancelOnce());
        return w;
    }

    // What cannot be cancelled, and requests that cannot be read: nothing is asked of the provider.
    private async Task<World> CancelRefusals()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [Cancelling("f1"), Cancelling("f2"), Cancelling("f3")]);
        await w.ChangeInvoiceAsync("f2", invoice => invoice.InvoiceType = "TEMELFATURA");
        await w.ChangeInvoiceAsync("f3", invoice => invoice.ExternalReference = " ");
        await w.ProviderJobAsync("another-connection", InvoicingJobTypes.InvoiceCancellation, w.PayloadWithoutPackage("f1"), Provider(), connectionId: w.ConnectionId);
        await w.CancelAsync("not-an-e-archive", "f2", Provider());
        await w.CancelAsync("no-provider-reference", "f3", Provider());
        await UnreadableProviderRequests(w, InvoicingJobTypes.InvoiceCancellation);
        return w;
    }

    private static async Task UnreadableProviderRequests(World w, string jobType)
    {
        await w.ProviderJobAsync("not-json", jobType, "{not json", Provider());
        // A request that is JSON but not an object (and below, an id that is a number) is not refused: the exception leaves the job (pinned as it is).
        await w.ProviderJobAsync("not-an-object", jobType, "[]", Provider(), expectThrow: true);
        await w.ProviderJobAsync("no-invoice-id", jobType, "{}", Provider());
        await w.ProviderJobAsync("invoice-id-not-an-id", jobType, "{\"invoiceId\":\"seven\"}", Provider());
        await w.ProviderJobAsync("invoice-id-a-number", jobType, "{\"invoiceId\":7}", Provider(), expectThrow: true);
        await w.ProviderJobAsync("no-such-invoice", jobType, $"{{\"invoiceId\":\"{w.TenantId}\"}}", Provider());
    }

    // A run that died with its request on its way (the exception leaves the job): the next run waits and sends nothing while the
    // request may be in flight, then (ten minutes) asks again. A request whose outcome was saved holds nothing back.
    private async Task<World> CancelInFlight()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [Cancelling("g1"), Cancelling("g2"), Cancelling("g3")]);
        var lost = Provider([RemoteAccepted]);
        lost.CancelThrows = () => new HttpRequestException("golden: the answer was lost");
        await w.CancelAsync("the-answer-was-lost", "g1", lost, expectThrow: true);
        await w.CancelAsync("in-flight-nothing-is-sent", "g1", CancelOnce(), correlation: "the-answer-was-lost");
        w.Clock.Advance(TimeSpan.FromMinutes(10));
        await w.CancelAsync("after-ten-minutes", "g1", CancelOnce(), correlation: "the-answer-was-lost");
        var stopped = Provider([RemoteAccepted]);
        stopped.CancelThrows = () => new OperationCanceledException("golden: the worker stops");
        await w.CancelAsync("the-worker-stops", "g2", stopped, expectThrow: true);
        await w.CancelAsync("in-flight-but-already-cancelled", "g2", Provider([RemoteCancelled]));
        var unread = Provider();
        unread.StatusThrows = () => new HttpRequestException("golden: the read broke");
        await w.CancelAsync("the-first-read-breaks", "g3", unread, expectThrow: true);
        await w.CancelAsync("nothing-was-requested-so-it-goes", "g3", CancelOnce());
        return w;
    }

    // Two workers on one cancellation, forced by what the other does while this one reads or sends: one request in every order.
    private async Task<World> CancelTwoWorkers()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [Cancelling("h1"), Cancelling("h2"), Cancelling("h3"), Cancelling("h4", "CONFIRMED"), Cancelling("h5")]);
        var frozen = CancelOnce();
        frozen.WhileReading = _ => w.CancelAsync("the-other-worker-requests", "h1", CancelOnce());
        await w.CancelAsync("woken-after-the-other-s-request", "h1", frozen);
        var sending = CancelOnce();
        sending.WhileCancelling = () => w.CancelAsync("the-other-worker-takes-over", "h2", CancelOnce());
        await w.CancelAsync("the-first-request-is-on-its-way", "h2", sending);
        var changed = CancelOnce();
        changed.WhileReading = _ => w.BumpInvoiceAsync("h3");
        await w.CancelAsync("the-invoice-changed-before-the-request", "h3", changed, expectThrow: true);
        var closed = CancelOnce();
        closed.WhileReading = _ => w.CancelAsync("the-other-worker-finds-it-cancelled", "h4", Provider([RemoteCancelled]));
        await w.CancelAsync("the-invoice-was-closed-before-the-request", "h4", closed, expectThrow: true);
        var late = CancelOnce();
        late.WhileCancelling = () => w.BumpInvoiceAsync("h5");
        await w.CancelAsync("the-invoice-changed-during-the-request", "h5", late, expectThrow: true);
        return w;
    }

    // ---- the status read ----

    // A cancellation that waits: accepted and pending keep it waiting; then it is cancelled (the link comes off, the delivery jobs
    // close), refused, unreadable or unknown.
    private async Task<World> ReconcilePendingCancellation()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [Cancelling("r1", "SUBMITTED"), Cancelling("r2"), Cancelling("r3"), Cancelling("r4"), Cancelling("r5")]);
        await w.AddDeliveryJobsAsync("r1", JobStatus.ManualReview, JobStatus.Pending);
        await w.AddDeliveryJobsAsync("r2", JobStatus.Blocked);
        await w.ChangeInvoiceAsync("r5", invoice =>
        {
            invoice.InvoiceNumber = null;
            invoice.LastErrorCode = "EARLIER_ERROR";
        });
        await w.ReconcileAsync("still-accepted", "r1", Provider([RemoteAccepted]));
        await w.ReconcileAsync("still-pending", "r1", Provider([RemotePending]));
        await w.ReconcileAsync("cancelled", "r1", Provider([RemoteCancelled]));
        await w.ReconcileAsync("cancellation-refused", "r2", Provider([Status("REJECTED", "300")]));
        await w.ReconcileAsync("read-failed", "r3", Provider([StatusFails(AdapterErrorClass.Remote5xx)]));
        await w.ReconcileAsync("unknown-status", "r4", Provider([Status("UNMAPPED", "777")]));
        await w.ReconcileAsync("accepted-fills-the-number", "r5", Provider([Status("ACCEPTED", number: "DAP2030999999995", ettn: Ettn(5))]));
        return w;
    }

    // A submitted invoice: accepted (its document is fetched, once), pending (10, 30, 60 seconds, then two minutes), refused,
    // cancelled, a final "pending", an unknown status; one with an unknown result and a reference goes on the same way.
    private async Task<World> ReconcileSubmitted()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [
            .. Enumerable.Range(1, 10).Select(number => Invoiced($"s{number}", InvoiceStatus.Submitted)), Invoiced("s11", InvoiceStatus.UnknownResult, "GOLDEN_UNCERTAIN")]);
        await w.AddDeliveryJobsAsync("s7", JobStatus.Dead, JobStatus.RetryScheduled);
        await w.ChangeInvoiceAsync("s1", invoice =>
        {
            invoice.InvoiceNumber = null;
            invoice.LastErrorCode = "EARLIER_ERROR";
        });
        await w.ChangeInvoiceAsync("s2", invoice => invoice.IssuedAt = Start);
        await w.ChangeInvoiceAsync("s3", invoice => invoice.IssuedAt = Start.AddSeconds(-45));
        await w.ChangeInvoiceAsync("s4", invoice => invoice.IssuedAt = Start.AddMinutes(-3));
        await w.ChangeInvoiceAsync("s6", invoice => invoice.IssuedAt = null);
        await w.ReconcileAsync("accepted", "s1", Provider([Status("ACCEPTED", number: "DAP2030999999991", ettn: Ettn(1))]));
        await w.ReconcileAsync("accepted-again-keeps-the-number", "s1", Provider([Status("ACCEPTED", number: "DAP2030999999992", ettn: Ettn(2))]));
        await w.ReconcileAsync("pending-for-seconds", "s2", Provider([RemotePending]));
        await w.ReconcileAsync("pending-for-a-minute", "s3", Provider([RemotePending]));
        await w.ReconcileAsync("pending-for-three-minutes", "s4", Provider([RemotePending]));
        await w.ReconcileAsync("pending-for-hours", "s5", Provider([RemotePending]));
        await w.ReconcileAsync("pending-without-an-issue-time", "s6", Provider([RemotePending]));
        await w.ReconcileAsync("refused", "s7", Provider([Status("REJECTED", "300")]));
        await w.ReconcileAsync("cancelled", "s8", Provider([RemoteCancelled]));
        await w.ReconcileAsync("pending-but-final", "s9", Provider([Status("PENDING", "101", terminal: true)]));
        await w.ReconcileAsync("unknown-status", "s10", Provider([Status("UNMAPPED", "777")]));
        await w.ReconcileAsync("uncertain-with-a-reference", "s11", Provider([RemoteAccepted]));
        return w;
    }

    // A refused invoice read again: the order's own one goes on as accepted, or to the owner when the order got another document; a
    // replaced one that is no longer refused is the owner's at once, with a notice; the same refusal or a cancellation is recorded.
    private async Task<World> ReconcileRefusedInvoice()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [.. Enumerable.Range(1, 9).Select(number => new Spec($"t{number}")
        {
            InvoiceStatus = InvoiceStatus.Rejected,
            InvoiceLastErrorCode = "REMOTE_STATUS_300",
            ManualInvoiceStatus = number == 3 ? "UPLOADED" : null
        })]);
        for (var number = 5; number <= 8; number++) await w.ChangeInvoiceAsync($"t{number}", invoice => invoice.SequencePurpose = "REPLACED");
        await w.AddManualDocumentAsync("t2", "ACTIVE");
        await w.AddManualDocumentAsync("t4", "REMOVED");
        await w.ReconcileAsync("accepted-now", "t1", Provider([RemoteAccepted]));
        await w.ReconcileAsync("accepted-now-with-a-manual-document", "t2", Provider([RemoteAccepted]));
        await w.ReconcileAsync("accepted-now-marked-uploaded", "t3", Provider([RemoteAccepted]));
        await w.ReconcileAsync("accepted-now-the-manual-document-is-gone", "t4", Provider([RemoteAccepted]));
        await w.ReconcileAsync("replaced-and-accepted-now", "t5", Provider([RemoteAccepted]));
        await w.ReconcileAsync("replaced-and-pending-now", "t6", Provider([RemotePending]));
        await w.ReconcileAsync("replaced-and-still-refused", "t7", Provider([Status("REJECTED", "301")]));
        await w.ReconcileAsync("replaced-and-cancelled", "t8", Provider([RemoteCancelled]));
        await w.ReconcileAsync("pending-now", "t9", Provider([RemotePending]));
        return w;
    }

    // Accepted, but the invoice is past acceptance: never sent back; only a missing number or ETTN is kept, else nothing is saved.
    private async Task<World> ReconcilePastAcceptance()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [
            Invoiced("u1", InvoiceStatus.Completed), Invoiced("u2", InvoiceStatus.Completed), Invoiced("u3", InvoiceStatus.MarketplaceFailed, "EARLIER_ERROR"),
            Invoiced("u4", InvoiceStatus.AdjustmentRequired), Invoiced("u5", InvoiceStatus.CancellationRejected, "REMOTE_STATUS_300"), Invoiced("u6", InvoiceStatus.Completed),
            Invoiced("u7", InvoiceStatus.Submitted), Invoiced("u8", InvoiceStatus.Completed), Invoiced("u9", InvoiceStatus.MarketplacePending)]);
        await w.ChangeInvoiceAsync("u1", invoice => invoice.InvoiceNumber = null);
        await w.ChangeInvoiceAsync("u6", invoice => invoice.EttnUuid = Ettn(6));
        await w.ReconcileAsync("number-was-missing", "u1", Provider([Status("ACCEPTED", number: "DAP2030999999991")]));
        await w.ReconcileAsync("nothing-was-missing", "u2", Provider([RemoteAccepted]));
        await w.ReconcileAsync("delivery-had-failed", "u3", Provider([Status("ACCEPTED", ettn: Ettn(3))]));
        await w.ReconcileAsync("waits-for-an-adjustment", "u4", Provider([RemoteAccepted]));
        await w.ReconcileAsync("cancellation-was-refused", "u5", Provider([RemoteAccepted]));
        await w.ReconcileAsync("completed-and-cancelled-there", "u6", Provider([RemoteCancelled]));
        // Only "accepted" is held back: pending and refused move even a completed invoice (pinned as it is).
        await w.ReconcileAsync("completed-and-pending-there", "u8", Provider([RemotePending]));
        await w.ReconcileAsync("on-its-way-and-refused-there", "u9", Provider([Status("REJECTED", "300")]));
        // Another invoice holds the ETTN the provider answers: the database refuses the save and the exception leaves the job.
        await w.ReconcileAsync("the-ettn-of-another-invoice", "u7", Provider([Status("ACCEPTED", ettn: Ettn(6))]), expectThrow: true);
        return w;
    }

    // An invoice in the owner's review keeps its status and reason, whatever the provider says; a number it lacked is kept.
    private async Task<World> ReconcileOwnerReview()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [.. Enumerable.Range(1, 4).Select(number => Invoiced($"v{number}", InvoiceStatus.ManualReview, "OWNER_REVIEW"))]);
        await w.AddDeliveryJobsAsync("v2", JobStatus.Pending);
        await w.ChangeInvoiceAsync("v1", invoice => invoice.InvoiceNumber = null);
        await w.ReconcileAsync("number-was-missing", "v1", Provider([Status("ACCEPTED", number: "DAP2030999999991", ettn: Ettn(1))]));
        await w.ReconcileAsync("nothing-was-missing", "v2", Provider([RemoteAccepted]));
        await w.ReconcileAsync("cancelled-there", "v3", Provider([RemoteCancelled]));
        await w.ReconcileAsync("read-failed", "v4", Provider([StatusFails(AdapterErrorClass.Remote5xx)]));
        return w;
    }

    // A failed read of every class, the reasons it does not overwrite, and a read that breaks.
    private async Task<World> ReconcileReadFailures()
    {
        var classes = Enum.GetValues<AdapterErrorClass>();
        var w = await World.CreateAsync(fixture, "TRENDYOL", [
            .. classes.Select((_, index) => Invoiced($"w{index + 1}", InvoiceStatus.Submitted)), Invoiced("x1", InvoiceStatus.Rejected, "REMOTE_STATUS_300"),
            Invoiced("x2", InvoiceStatus.UnknownResult, InvoiceSubmissionOutcomePolicy.UnreadableAnswerCode), Invoiced("x3", InvoiceStatus.UnknownResult, "GOLDEN_UNCERTAIN"),
            Invoiced("x4", InvoiceStatus.Submitted)]);
        for (var index = 0; index < classes.Length; index++)
            await w.ReconcileAsync($"fails-{classes[index]}", $"w{index + 1}", Provider([StatusFails(classes[index], $"GOLDEN_{classes[index]}", index % 2 == 0 ? null : TimeSpan.FromSeconds(90))]));
        await w.ReconcileAsync("a-refused-invoice-keeps-its-reason", "x1", Provider([StatusFails(AdapterErrorClass.Remote5xx)]));
        await w.ReconcileAsync("an-unread-answer-keeps-its-reason", "x2", Provider([StatusFails(AdapterErrorClass.Remote5xx)]));
        await w.ReconcileAsync("another-uncertainty-does-not", "x3", Provider([StatusFails(AdapterErrorClass.Remote5xx)]));
        var broken = Provider();
        broken.StatusThrows = () => new HttpRequestException("golden: the read broke");
        await w.ReconcileAsync("the-read-breaks", "x4", broken, expectThrow: true);
        return w;
    }

    // A submission whose answer was lost (no reference), read by the UUID its attempt sent: found (and read on as a submitted
    // invoice), found but issued on an unknown day, not found yet, not found for good (under its code, or the one of a connection
    // that does not keep our UUID), unreadable, or nothing to read.
    private async Task<World> ReconcileUncertainSubmission()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [.. Enumerable.Range(1, 9).Select(number => Invoiced($"y{number}", InvoiceStatus.UnknownResult, "GOLDEN_UNCERTAIN"))]);
        for (var number = 1; number <= 9; number++) await w.ForgetReferenceAsync($"y{number}");
        var sent = Start.AddHours(-2);
        await w.AddAttemptAsync("y1", 1, "UNKNOWN", sent, Ettn(1));
        await w.AddAttemptAsync("y2", 1, "UNKNOWN", sent.AddDays(-1), Ettn(2));
        await w.AddAttemptAsync("y2", 2, "UNKNOWN", sent, Ettn(2));
        await w.AddAttemptAsync("y3", 1, "UNKNOWN", Start, Ettn(3));
        await w.AddAttemptAsync("y4", 1, "UNKNOWN", sent, Ettn(4));
        await w.AddAttemptAsync("y5", 1, "UNKNOWN", sent, Ettn(5));
        await w.AddAttemptAsync("y6", 1, "STARTED", sent, Ettn(6));
        await w.AddAttemptAsync("y7", 1, "UNKNOWN", sent, "an-earlier-reference");
        await w.AddAttemptAsync("y9", 1, "FAILED", sent.AddDays(-1), Ettn(9), "GOLDEN_REFUSED");
        await w.AddAttemptAsync("y9", 2, "UNKNOWN", sent, Ettn(9));
        var missing = StatusFails(AdapterErrorClass.NotFound, InvoiceProviderIdentityPolicy.NotFoundAtProviderCode);
        await w.ReconcileAsync("found-and-accepted", "y1", Provider([Status("PENDING", "100", "DAP2030999999991", terminal: false), RemoteAccepted]));
        await w.ReconcileAsync("found-issued-on-an-unknown-day", "y2", Provider([Status("ACCEPTED", number: "DAP2030999999992")]));
        await w.ReconcileAsync("not-found-yet", "y3", Provider([missing]));
        await w.ReconcileAsync("not-found", "y4", Provider([missing]));
        await w.ReconcileAsync("not-found-again", "y4", Provider([missing]));
        await w.ReconcileAsync("unreadable", "y5", Provider([StatusFails(AdapterErrorClass.RateLimit, retryAfter: TimeSpan.FromSeconds(30))]));
        await w.ReconcileAsync("the-attempt-is-still-open", "y6", Provider());
        await w.ReconcileAsync("the-attempt-kept-no-uuid", "y7", Provider());
        await w.ReconcileAsync("no-attempt", "y8", Provider());
        await w.ReconcileAsync("found-and-the-second-read-fails", "y9", Provider([RemoteAccepted, StatusFails(AdapterErrorClass.Remote5xx)]));
        await w.AddUuidMismatchIssueAsync();
        await w.ReconcileAsync("not-found-where-the-uuid-is-not-kept", "y5", Provider([missing]));
        return w;
    }

    // An attempt left open by a run that lost to a later, accepted one closes (in a transaction) before the read, also when the read
    // then fails; an invoice that is not in an issued state keeps it.
    private async Task<World> ReconcileSupersededAttempt()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [Invoiced("z1", InvoiceStatus.Submitted), Invoiced("z2", InvoiceStatus.Completed), Cancelling("z3")]);
        for (var number = 1; number <= 3; number++)
        {
            await w.AddAttemptAsync($"z{number}", 1, "STARTED", Start.AddHours(-3), null);
            await w.AddAttemptAsync($"z{number}", 2, "SUCCEEDED", Start.AddHours(-2), $"remote-z{number}");
            await w.AddAttemptAsync($"z{number}", 3, "STARTED", Start.AddHours(-1), null);
        }
        await w.ReconcileAsync("accepted", "z1", Provider([RemoteAccepted]));
        await w.ReconcileAsync("read-failed", "z2", Provider([StatusFails(AdapterErrorClass.Remote5xx)]));
        await w.ReconcileAsync("a-pending-cancellation-keeps-it", "z3", Provider([RemoteAccepted]));
        return w;
    }

    private async Task<World> ReconcileRefusals()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [Invoiced("f1", InvoiceStatus.Submitted), Invoiced("f2", InvoiceStatus.Submitted), Invoiced("f3", InvoiceStatus.UnknownResult)]);
        await w.ChangeInvoiceAsync("f2", invoice => invoice.ExternalReference = "");
        await w.ForgetReferenceAsync("f3");
        await w.ProviderJobAsync("another-connection", InvoicingJobTypes.InvoiceReconcile, w.PayloadWithoutPackage("f1"), Provider(), connectionId: w.ConnectionId);
        await w.ReconcileAsync("no-provider-reference", "f2", Provider());
        await w.ProviderJobAsync("uncertain-of-another-connection", InvoicingJobTypes.InvoiceReconcile, w.PayloadWithoutPackage("f3"), Provider(), connectionId: w.ConnectionId);
        await UnreadableProviderRequests(w, InvoicingJobTypes.InvoiceReconcile);
        return w;
    }

    // The invoice changes while the provider is read: the save fails on its version and the exception leaves the job; a read that has
    // nothing to save ends as before.
    private async Task<World> ReconcileTwoWorkers()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [
            Invoiced("i1", InvoiceStatus.Submitted), Cancelling("i2", "CONFIRMED"), Invoiced("i3", InvoiceStatus.UnknownResult, "GOLDEN_UNCERTAIN"), Invoiced("i4", InvoiceStatus.Completed)]);
        await w.ForgetReferenceAsync("i3");
        await w.AddAttemptAsync("i3", 1, "UNKNOWN", Start.AddHours(-2), Ettn(3));
        var accepted = Provider([RemoteAccepted]);
        accepted.WhileReading = _ => w.ReconcileAsync("the-other-worker-accepts", "i1", Provider([RemoteAccepted]));
        await w.ReconcileAsync("accepted-after-the-other", "i1", accepted, expectThrow: true);
        var cancelled = Provider([RemoteCancelled]);
        cancelled.WhileReading = _ => w.ReconcileAsync("the-other-worker-closes", "i2", Provider([RemoteCancelled]));
        await w.ReconcileAsync("cancelled-after-the-other", "i2", cancelled, expectThrow: true);
        var found = Provider([RemoteAccepted]);
        found.WhileReading = _ => w.ReconcileAsync("the-other-worker-finds-it", "i3", Provider([RemoteAccepted, RemoteAccepted]));
        await w.ReconcileAsync("found-after-the-other", "i3", found, expectThrow: true);
        var nothing = Provider([RemoteAccepted]);
        nothing.WhileReading = _ => w.BumpInvoiceAsync("i4");
        await w.ReconcileAsync("nothing-to-save-after-a-change", "i4", nothing);
        return w;
    }

    // The stage probe runs the status read as one of its steps: its refusal is dropped (the probe's own answer stands), its pending
    // answer ends the probe, an accepted invoice with a document completes it.
    private async Task<World> ReconcileInTheStageProbe()
    {
        var w = await World.CreateAsync(fixture, "TRENDYOL", [.. Enumerable.Range(1, 4).Select(number => Invoiced($"k{number}", InvoiceStatus.Submitted))], providerEnvironment: "STAGE");
        await w.EditAsync(async db => (await db.PlatformConnections.SingleAsync(x => x.Id == w.ProviderId)).ExternalStoreId = "Ravencia - Ravencia");
        await w.ForgetReferenceAsync("k1");
        await w.ProviderJobAsync("the-read-s-refusal-is-dropped", InvoicingJobTypes.StageCapabilityProbe, w.PayloadWithoutPackage("k1"), Provider());
        await w.ProviderJobAsync("pending-ends-the-probe", InvoicingJobTypes.StageCapabilityProbe, w.PayloadWithoutPackage("k2"), Provider([RemotePending]));
        await w.ProviderJobAsync("refused-there", InvoicingJobTypes.StageCapabilityProbe, w.PayloadWithoutPackage("k3"), Provider([Status("REJECTED", "300")]));
        await w.ProviderJobAsync("accepted-completes-the-probe", InvoicingJobTypes.StageCapabilityProbe, w.PayloadWithoutPackage("k4"), Provider([RemoteAccepted]));
        return w;
    }
}
