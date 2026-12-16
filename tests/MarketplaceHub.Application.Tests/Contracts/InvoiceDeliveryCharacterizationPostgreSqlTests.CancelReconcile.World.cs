using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The runs of the cancellation and status-read scenarios, the rows earlier runs left, and the scripted provider.
public sealed partial class InvoiceDeliveryCharacterizationPostgreSqlTests
{
    // A UUID the scenarios name (ettn-<number>), the same on every run.
    private static string Ettn(int number) => $"00000000-0000-4000-8000-{number:D12}";

    private sealed partial class World
    {
        public Task CancelAsync(string label, string code, GoldenProvider port, string? correlation = null, bool expectThrow = false) =>
            ProviderJobAsync(label, InvoicingJobTypes.InvoiceCancellation, PayloadWithoutPackage(code), port, correlation, expectThrow: expectThrow);

        public Task ReconcileAsync(string label, string code, GoldenProvider port, bool expectThrow = false) =>
            ProviderJobAsync(label, InvoicingJobTypes.InvoiceReconcile, PayloadWithoutPackage(code), port, expectThrow: expectThrow);

        // One run of a provider job through the processor, on the provider's connection unless another is named. A job run again keeps
        // its correlation id (correlation: the label of its first run).
        public async Task ProviderJobAsync(string label, string jobType, string payloadJson, GoldenProvider port, string? correlation = null, Guid? connectionId = null, bool expectThrow = false)
        {
            for (var number = 1; number <= 9; number++) Run.Known[Guid.Parse(Ettn(number))] = $"ettn-{number}";
            await using var db = Context(new EventTrace(port.Events));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(Run.Settings).Build();
            var processor = InvoicingJobProcessorGraph.Create(db, port, port, null!, Clock, configuration, new EphemeralDataProtectionProvider());
            var reads = Clock.Reads;
            JobExecutionResult? result = null;
            string? thrown = null;
            try
            {
                result = await processor.ProcessAsync(TenantId, connectionId ?? ProviderId, jobType, payloadJson, $"icr-{correlation ?? label}", CancellationToken.None);
            }
            catch (Exception exception) when (expectThrow)
            {
                thrown = exception.GetType().Name;
            }
            Assert.True(expectThrow == (thrown is not null), $"{label}: thrown={thrown}");
            Run.Runs.Add(new { Step = $"{Run.Runs.Count + 1}. {label}", JobType = jobType, Result = result, Thrown = thrown, Events = port.Events.ToList(), ClockReads = Clock.Reads - reads });
        }

        public Task ChangeInvoiceAsync(string code, Action<Invoice> change) =>
            EditAsync(async db => change(await db.Invoices.SingleAsync(x => x.TenantId == TenantId && x.Id == Cases[code].InvoiceId)));

        // As an invoice whose submission was never answered: no reference, no number.
        public Task ForgetReferenceAsync(string code) => ChangeInvoiceAsync(code, invoice =>
        {
            invoice.ExternalReference = null;
            invoice.InvoiceNumber = null;
        });

        // Another writer's change of the invoice's version.
        public Task BumpInvoiceAsync(string code) => EditAsync(db =>
            db.Invoices.Where(x => x.TenantId == TenantId && x.Id == Cases[code].InvoiceId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Version, x => x.Version + 1)));

        public Task AddAttemptAsync(string code, int number, string outcome, DateTimeOffset startedAt, string? reference, string? errorCode = null) => EditAsync(db =>
        {
            var attempt = new InvoiceSubmissionAttempt
            {
                Id = Run.NewId(),
                TenantId = TenantId,
                InvoiceId = Cases[code].InvoiceId,
                AttemptNumber = number,
                RequestHash = "h",
                Outcome = outcome,
                ErrorCode = errorCode,
                ExternalReference = reference,
                StartedAt = startedAt,
                CompletedAt = outcome == "STARTED" ? null : startedAt.AddSeconds(5)
            };
            Run.Known[attempt.Id] = $"attempt-{code}-{number}";
            db.InvoiceSubmissionAttempts.Add(attempt);
            return Task.CompletedTask;
        });

        public Task AddManualDocumentAsync(string code, string status) => EditAsync(db =>
        {
            var document = new ManualOrderInvoiceDocument
            {
                Id = Run.NewId(),
                TenantId = TenantId,
                OrderId = Cases[code].OrderId,
                ConnectionId = ConnectionId,
                IdempotencyKey = $"golden-manual:{code}",
                DocumentType = "URL",
                DocumentUrl = $"https://documents.example.test/{code}",
                Status = status,
                CreatedAt = Start,
                UpdatedAt = Start,
                Version = 1
            };
            Run.Known[document.Id] = $"manual-document-{code}";
            db.ManualOrderInvoiceDocuments.Add(document);
            return Task.CompletedTask;
        });

        // The invoice's marketplace delivery jobs left by earlier runs, one for each status.
        public Task AddDeliveryJobsAsync(string code, params JobStatus[] statuses) => EditAsync(db =>
        {
            foreach (var status in statuses)
            {
                var key = $"{InvoicingJobTypes.MarketplaceDelivery}:{Cases[code].InvoiceId}:golden-{status}";
                var job = new IntegrationJob
                {
                    Id = Run.NewId(),
                    TenantId = TenantId,
                    ConnectionId = ConnectionId,
                    JobType = InvoicingJobTypes.MarketplaceDelivery,
                    PayloadJson = PayloadWithoutPackage(code),
                    PayloadVersion = 1,
                    PayloadHash = "h",
                    JobDedupKey = key,
                    EffectIdempotencyKey = key,
                    Status = status,
                    AvailableAt = Start,
                    CorrelationId = "golden",
                    CreatedAt = Start,
                    Version = 1,
                    LastErrorCode = status == JobStatus.Pending ? null : "GOLDEN_STOPPED"
                }.Stamped();
                Run.Known[job.Id] = $"job-{code}-{status}";
                db.IntegrationJobs.Add(job);
            }
            return Task.CompletedTask;
        });

        // The lasting warning of a provider connection that was seen to keep its own reference instead of our UUID.
        public Task AddUuidMismatchIssueAsync() => EditAsync(db =>
        {
            db.OperationalIssues.Add(new OperationalIssue
            {
                Id = Run.NewId(),
                TenantId = TenantId,
                DedupeKey = InvoiceProviderIdentityPolicy.UuidMismatchIssueKey(ProviderId),
                Code = "GOLDEN_UUID_MISMATCH",
                Summary = "golden",
                Status = IssueStatus.Open,
                FirstSeenAt = Start,
                LastSeenAt = Start,
                OccurrenceCount = 1
            });
            return Task.CompletedTask;
        });
    }

    // Every save, in the list the provider's calls go to, so their order shows (a request's trace is saved before the request leaves).
    private sealed class EventTrace(List<string> events) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var db = eventData.Context!;
            var rows = db.ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .Select(x => x.State == EntityState.Modified
                    ? $"{x.State} {x.Metadata.ClrType.Name}({string.Join(",", x.Properties.Where(property => property.IsModified).Select(property => property.Metadata.Name).Order(StringComparer.Ordinal))})"
                    : $"{x.State} {x.Metadata.ClrType.Name}")
                .GroupBy(x => x, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => $"{group.Key} x{group.Count()}").ToList();
            events.Add($"save {(db.Database.CurrentTransaction is null ? "no-transaction" : "transaction")}: {string.Join(", ", rows)}");
            return ValueTask.FromResult(result);
        }
    }

    // The invoice provider's port, scripted: the answers are given in the order of the calls (a call past the script is answered
    // GOLDEN_UNSCRIPTED). Nothing else of the provider and nothing of the marketplace may be called: such a call is recorded and refused.
    private sealed class GoldenProvider : IInvoiceProviderPort, IInvoiceMarketplacePort
    {
        public List<string> Events { get; } = [];
        public List<Func<ExternalInvoiceReference, AdapterResult<InvoiceRemoteStatus>>> Statuses { get; init; } = [];
        public List<Func<InvoiceCancellation, AdapterResult<InvoiceCancellationResult>>> Cancels { get; init; } = [];
        // What another worker does while the provider is read, or while the request is on its way.
        public Func<int, Task>? WhileReading { get; set; }
        public Func<Task>? WhileCancelling { get; set; }
        public Func<Exception>? StatusThrows { get; set; }
        public Func<Exception>? CancelThrows { get; set; }
        private int reads, cancels;

        private void Record(string method, AdapterContext context, object? argument = null) =>
            Events.Add($"{method} key={context.IdempotencyKey} correlation={context.CorrelationId} op={context.Operation} deadline={JobGolden.Time(context.DeadlineUtc)} stageProbe={context.IsStageCapabilityProbe} {JobGolden.Json(argument)}");

        public async Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken)
        {
            Record("provider.QueryStatus", context, reference);
            if (WhileReading is not null) await WhileReading(reads + 1);
            if (StatusThrows is not null) throw StatusThrows();
            var answer = reads < Statuses.Count ? Statuses[reads] : null;
            reads++;
            return answer?.Invoke(reference) ?? AdapterResult<InvoiceRemoteStatus>.Failure(GoldenMarketplace.Error(AdapterErrorClass.NotSupported, "GOLDEN_UNSCRIPTED"));
        }

        public async Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken)
        {
            Record("provider.Cancel", context, command);
            if (WhileCancelling is not null) await WhileCancelling();
            if (CancelThrows is not null) throw CancelThrows();
            var answer = cancels < Cancels.Count ? Cancels[cancels] : null;
            cancels++;
            return answer?.Invoke(command) ?? AdapterResult<InvoiceCancellationResult>.Failure(GoldenMarketplace.Error(AdapterErrorClass.NotSupported, "GOLDEN_UNSCRIPTED"));
        }

        private Task<AdapterResult<T>> Refused<T>(string method, AdapterContext context)
        {
            Record(method, context);
            return Task.FromResult(AdapterResult<T>.Failure(GoldenMarketplace.Error(AdapterErrorClass.NotSupported, "GOLDEN_MUST_NOT_BE_CALLED")));
        }

        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) => Refused<ConnectionIdentity>("provider.TestConnection", context);
        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken) => Refused<InvoiceSubmissionResult>("provider.Submit", context);
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) =>
            Refused<RemoteInvoiceDocument>("provider.GetDocument", context);
        public Task<AdapterResult<InvoiceDeliveryStatus>> QueryDeliveryAsync(AdapterContext context, ExternalInvoiceDeliveryReference reference, CancellationToken cancellationToken) =>
            Refused<InvoiceDeliveryStatus>("invoices.QueryDelivery", context);
        public Task<AdapterResult<InvoiceDeliveryResult>> DeliverAsync(AdapterContext context, InvoiceDeliveryCommand command, CancellationToken cancellationToken) => Refused<InvoiceDeliveryResult>("invoices.Deliver", context);
    }
}
