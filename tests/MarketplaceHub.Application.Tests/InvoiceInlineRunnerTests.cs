using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Scan 25 Nov 2026 C-6: the "Fatura Kes" answer told a lost provider answer as BAŞARISIZ and a Submitted invoice as
// accepted, and the provider status poll ran after the job was handed back to the queue.
[Collection("postgres-integration")]
public sealed class InvoiceInlineRunnerTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [Fact]
    public void A_lost_provider_answer_is_unknown_not_failed_and_a_submitted_invoice_is_not_accepted_yet()
    {
        var unknown = InvoiceInlineRunner.Describe(InvoiceStatus.UnknownResult, "EFATURAM_TIMEOUT", null);
        Assert.Equal(InvoiceInlineRunner.UnknownResultStatus, unknown.Status);
        Assert.StartsWith("Fatura kesilmiş olabilir; sonucu henüz bilinmiyor", unknown.Message);
        Assert.Equal("EFATURAM_TIMEOUT", unknown.ErrorCode);

        var submitted = InvoiceInlineRunner.Describe(InvoiceStatus.Submitted, null, "GIB2026000000001");
        Assert.Equal(InvoiceInlineRunner.SubmittedStatus, submitted.Status);
        Assert.DoesNotContain("kabul", submitted.Message);

        Assert.Equal("FAILED", InvoiceInlineRunner.Describe(InvoiceStatus.Rejected, "X", null).Status);
    }

    // Owner, 29 Nov 2026: an issued invoice whose delivery is still going is not reported as done, one whose delivery
    // failed is not reported as "oluşturulamadı", and no answer carries a bare error code as its message.
    [Fact]
    public void An_issued_invoice_reads_issued_or_undelivered_and_never_as_not_created()
    {
        foreach (var status in new[] { InvoiceStatus.Accepted, InvoiceStatus.MarketplacePending })
        {
            var issued = InvoiceInlineRunner.Describe(status, null, "GIB2026000000001", "remote-1");
            Assert.Equal(InvoiceInlineRunner.IssuedStatus, issued.Status);
            Assert.Equal("Fatura kesildi (GIB2026000000001), pazaryerine iletiliyor; sonuç bildirimlerde görünecek.", issued.Message);
        }

        var refused = InvoiceInlineRunner.Describe(InvoiceStatus.MarketplaceFailed, "REMOTE_INVOICE_REJECTED", "GIB2026000000001", "remote-1");
        Assert.Equal((InvoiceInlineRunner.DeliveryFailedStatus, "REMOTE_INVOICE_REJECTED"), (refused.Status, refused.ErrorCode));
        Assert.StartsWith("Fatura kesildi (GIB2026000000001) ama pazaryerine iletilemedi", refused.Message);

        var review = InvoiceInlineRunner.Describe(InvoiceStatus.ManualReview, "PLATFORM_INVOICE_ALREADY_PRESENT", null, "remote-1");
        Assert.Equal(InvoiceInlineRunner.DeliveryFailedStatus, review.Status);

        var notCreated = InvoiceInlineRunner.Describe(InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", null);
        Assert.Equal(("FAILED", "EFATURAM_REQUEST_REJECTED"), (notCreated.Status, notCreated.ErrorCode));
        Assert.DoesNotContain("EFATURAM_REQUEST_REJECTED", notCreated.Message);
        Assert.Equal("FAILED", InvoiceInlineRunner.Describe(InvoiceStatus.ManualReview, "MARKETPLACE_INVOICE_PRECHECK_FAILED", null).Status);
    }

    // L102-1: E-Faturam's state was not recognised, so nobody knows how the invoice stands: not "kesildi", not "hiçbir fatura kesilmedi".
    [Theory]
    [InlineData("remote-1", "GIB2026000000001", "faturanın (GIB2026000000001) sonucu bilinmiyor")]
    [InlineData(null, null, "faturanın sonucu bilinmiyor")]
    public void An_unrecognised_provider_state_reads_unknown_whatever_the_reference(string? reference, string? number, string expected)
    {
        var outcome = InvoiceInlineRunner.Describe(InvoiceStatus.ManualReview, "REMOTE_STATUS_MAPPING_REQUIRED", number, reference);
        Assert.Equal((InvoiceInlineRunner.UnknownResultStatus, "REMOTE_STATUS_MAPPING_REQUIRED"), (outcome.Status, outcome.ErrorCode));
        Assert.Contains(expected, outcome.Message);
        Assert.DoesNotContain("kesildi", outcome.Message);
        Assert.DoesNotContain("kesilmedi", outcome.Message);
    }

    [PostgreSqlFact]
    public async Task The_provider_status_poll_runs_while_the_job_is_still_leased()
    {
        var events = new List<string>();
        var job = new LeasedJob(Guid.CreateVersion7(), Guid.CreateVersion7(), null, InvoicingJobTypes.InvoiceReconcile, "{}", "corr", "token");
        var leases = new RecordingLeases(job, events);
        var processor = new PendingThenDone(events);
        await using var db = fixture.CreateContext();
        var runner = new InvoiceInlineRunner(db, leases, processor, TimeProvider.System);

        await runner.RunAsync(job.TenantId, Guid.CreateVersion7(), job.Id, DateTimeOffset.UtcNow.AddSeconds(30), CancellationToken.None);

        // Both status reads ran before the job was completed once, with the final answer.
        Assert.Equal(["lease", "process", "process", "complete:Succeeded"], events);
    }

    // 16 Dec 2026: a database fault, which EF hands on as an InvalidOperationException, is tried again as in the worker; a wrong state
    // of the job's own data still stops it.
    [PostgreSqlTheory]
    [InlineData(true, "complete:Retry", "IN_PROGRESS")]
    [InlineData(false, "complete:Blocked", "FAILED")]
    public async Task A_database_fault_of_a_step_is_tried_again_and_a_wrong_state_stops_it(bool databaseFault, string completed, string status)
    {
        var events = new List<string>();
        var job = new LeasedJob(Guid.CreateVersion7(), Guid.CreateVersion7(), null, InvoicingJobTypes.InvoiceSubmit, "{}", "corr", "token");
        await using var db = fixture.CreateContext();
        var fault = databaseFault
            ? new InvalidOperationException("An exception has been raised that is likely due to a transient failure.", new Npgsql.NpgsqlException("Exception while reading from stream", new IOException()))
            : new InvalidOperationException("Sequence contains no elements");
        // A row the failed step had not saved is not saved with the job's end.
        var failing = new Failing(() => { db.Tenants.Add(new Tenant { Id = Guid.CreateVersion7(), Code = "unsaved", DisplayName = "unsaved" }); throw fault; });
        var left = -1;

        var outcome = await new InvoiceInlineRunner(db, new RecordingLeases(job, events) { Completing = () => left = db.ChangeTracker.Entries().Count() }, failing, TimeProvider.System)
            .RunAsync(job.TenantId, Guid.CreateVersion7(), job.Id, DateTimeOffset.UtcNow.AddSeconds(30), CancellationToken.None);

        Assert.Equal(["lease", completed], events);
        Assert.Equal((status, 0), (outcome.Status, left));
    }

    // A stopped step whose lease release then fails with any fault (not only the store's) is still noted under its own job type, and
    // the request is still answered.
    [PostgreSqlFact]
    public async Task A_release_that_fails_after_a_stop_is_noted_under_its_step_and_the_request_is_answered()
    {
        var events = new List<string>();
        var job = new LeasedJob(Guid.CreateVersion7(), Guid.CreateVersion7(), null, InvoicingJobTypes.InvoiceSubmit, "{}", "corr", "token");
        var leases = new RecordingLeases(job, events) { Releasing = () => throw new InvalidCastException("release fault") };
        var logger = new ListLogger();
        await using var db = fixture.CreateContext();

        var outcome = await new InvoiceInlineRunner(db, leases, new Failing(() => throw new OperationCanceledException()), TimeProvider.System, logger)
            .RunAsync(job.TenantId, Guid.CreateVersion7(), job.Id, DateTimeOffset.UtcNow.AddSeconds(30), CancellationToken.None);

        Assert.Equal("IN_PROGRESS", outcome.Status);
        Assert.Equal(["lease"], events);
        var line = Assert.Single(logger.Lines);
        Assert.IsType<InvalidCastException>(line.Exception);
        Assert.Contains(InvoicingJobTypes.InvoiceSubmit, line.Message);
    }

    private sealed class ListLogger : ILogger<InvoiceInlineRunner>
    {
        public List<(string Message, Exception? Exception)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add((formatter(state, exception), exception));
    }

    private sealed class Failing(Action fail) : IInvoicingJobProcessor
    {
        public Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken)
        {
            fail();
            return Task.FromResult(JobExecutionResult.Success());
        }
    }

    private sealed class RecordingLeases(LeasedJob job, List<string> events) : IJobLeaseService
    {
        private bool leased;
        public Action? Completing { get; init; }
        public Action? Releasing { get; init; }

        public Task<LeasedJob?> TryLeaseAsync(TimeSpan leaseDuration, int? maximumPriority, int? minimumPriority, CancellationToken cancellationToken, string? onlyJobType = null, Guid? onlyJobId = null, string[]? includedJobTypes = null, string[]? excludedJobTypes = null, JobQuotaHold? quotaHold = null, JobFairness? fairness = null, JobBulkhead? bulkhead = null, JobAttemptStart? attemptStart = null, JobConnectionCap? connectionCap = null, JobDeferral? deferral = null, JobQuotaPark? quotaPark = null, JobLaneSlots? laneSlots = null)
        {
            if (leased || onlyJobId != job.Id) return Task.FromResult<LeasedJob?>(null);
            leased = true;
            events.Add("lease");
            return Task.FromResult<LeasedJob?>(job);
        }

        public Task<bool> CompleteAsync(Guid jobId, string leaseToken, JobExecutionResult result, CancellationToken cancellationToken, JobAttemptRun? run = null)
        {
            Completing?.Invoke();
            events.Add($"complete:{result.Kind}");
            return Task.FromResult(true);
        }

        public Task<bool> HeartbeatAsync(Guid tenantId, Guid jobId, string leaseToken, TimeSpan extension, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<int> ReapExpiredAsync(CancellationToken cancellationToken) => Task.FromResult(0);
        public Task<bool> ReleaseAsync(Guid tenantId, Guid jobId, string leaseToken, CancellationToken cancellationToken)
        {
            Releasing?.Invoke();
            return Task.FromResult(true);
        }
        public Task<bool> ParkForQuotaAsync(Guid tenantId, Guid jobId, string leaseToken, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class PendingThenDone(List<string> events) : IInvoicingJobProcessor
    {
        private int calls;

        public Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken)
        {
            events.Add("process");
            return Task.FromResult(++calls == 1 ? JobExecutionResult.Retry("INVOICE_REMOTE_PENDING", "Bekleniyor") : JobExecutionResult.Success());
        }
    }
}
