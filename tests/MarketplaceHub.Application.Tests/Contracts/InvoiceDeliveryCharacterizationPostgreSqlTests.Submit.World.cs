using System.Data.Common;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The submission scenarios' part of the world: an order ready to be invoiced, the receiver its draft froze, the runs of the
// submission, document and stage-probe jobs with a cancellation token of their own, and the scripted ports with the faults a
// scenario asks for.
public sealed partial class InvoiceDeliveryCharacterizationPostgreSqlTests
{
    private const string ReceiverPurpose = "MarketplaceHub.InvoicePartySnapshot.v1";

    // The rows of one order a scenario may change before it is sent.
    private sealed record SubmitRows(Order Order, List<ShipmentPackage> Packages, Invoice Invoice, OrderLine OrderLine, InvoiceLine InvoiceLine);

    private sealed partial class World
    {
        // Makes the case's invoice one that waits to be sent: the owner approved it, nothing has reached the provider. One line of two
        // units at 60 TL with 20% VAT, on an order, its package(s) and an invoice of 120 TL that agree with each other; frozen: with the
        // receiver and the first package as the draft keeps them.
        public Task ReadyAsync(string code, Action<SubmitRows>? change = null, bool frozen = true) => EditAsync(async db =>
        {
            var ids = Cases[code];
            Run.Known[InvoiceProviderIdentityPolicy.UuidFor(ids.InvoiceId)] = $"uuid-{code}";
            var order = await db.Orders.SingleAsync(x => x.TenantId == TenantId && x.Id == ids.OrderId);
            var packages = await db.ShipmentPackages.Where(x => x.TenantId == TenantId && x.OrderId == ids.OrderId).OrderBy(x => x.Id).ToListAsync();
            var invoice = await db.Invoices.SingleAsync(x => x.TenantId == TenantId && x.Id == ids.InvoiceId);
            order.GrossAmount = order.NetAmount = 120m;
            order.CustomerSnapshotJson = """{"customerFirstName":"Golden","customerLastName":"Buyer","micro":false}""";
            order.InvoiceAddressSnapshotJson = """{"fullName":"Golden Buyer","city":"İstanbul","address1":"Örnek Cad. No:1"}""";
            order.ShipmentAddressSnapshotJson = """{"fullName":"Golden Buyer","city":"İzmir"}""";
            foreach (var package in packages)
            {
                package.GrossAmount = package.NetAmount = 120m / packages.Count;
                package.CargoProviderExternalId = "YKMP";
            }
            invoice.Status = InvoiceStatus.Submitting;
            invoice.ExternalReference = null;
            invoice.InvoiceNumber = null;
            invoice.IssuedAt = null;
            var orderLine = new OrderLine
            {
                Id = Run.NewId(),
                TenantId = TenantId,
                OrderId = order.Id,
                ExternalLineId = $"line-{code}",
                Sku = $"SKU-{code}",
                TitleSnapshot = "Çizgili Tişört",
                SourceSnapshotJson = """{"vatRate":20}""",
                OrderedQuantity = 2m,
                UnitPrice = 60m,
                VatRate = 20m,
                RawStatus = "Delivered"
            };
            var invoiceLine = new InvoiceLine
            {
                Id = Run.NewId(),
                TenantId = TenantId,
                InvoiceId = invoice.Id,
                OrderLineId = orderLine.Id,
                LineSequence = 1,
                DescriptionSnapshot = orderLine.TitleSnapshot,
                SkuSnapshot = orderLine.Sku,
                UnitSnapshot = "ADET",
                Quantity = 2m,
                UnitPrice = 50m,
                VatRate = 20m,
                VatAmount = 20m,
                LineTotal = 120m
            };
            Run.Known[orderLine.Id] = $"order-line-{code}";
            Run.Known[invoiceLine.Id] = $"invoice-line-{code}";
            change?.Invoke(new(order, packages, invoice, orderLine, invoiceLine));
            order.Derived();
            db.OrderLines.Add(orderLine);
            db.InvoiceLines.Add(invoiceLine);
            if (packages.Count > 1)
                foreach (var package in packages)
                    db.PackageLineAllocations.Add(new PackageLineAllocation { Id = Run.NewId(), TenantId = TenantId, PackageId = package.Id, OrderLineId = orderLine.Id, AllocatedQuantity = 2m / packages.Count, SourceEventId = "golden:1" });
            if (frozen)
                db.InvoicePartySnapshots.Add(Receiver(code, Protected(JsonSerializer.Serialize(new
                {
                    order.OrderNumber,
                    order.OrderedAt,
                    order.CustomerSnapshotJson,
                    order.InvoiceAddressSnapshotJson,
                    order.ShipmentAddressSnapshotJson,
                    FiscalDeliveryPackage = new { packages[0].ExternalPackageId, packages[0].CargoProviderExternalId, packages[0].StatusOccurredAt }
                }))));
        });

        public async Task ReadyAsync(params string[] codes)
        {
            foreach (var code in codes) await ReadyAsync(code, null);
        }

        // What a draft froze of the receiver, as it is stored.
        public Task FreezeReceiverAsync(string code, string protectedContent) => EditAsync(db =>
        {
            db.InvoicePartySnapshots.Add(Receiver(code, protectedContent));
            return Task.CompletedTask;
        });

        public static string Protected(string receiverJson, string purpose = ReceiverPurpose) => new GoldenProtection().CreateProtector(purpose).Protect(receiverJson.ReplaceLineEndings("\n"));

        private InvoicePartySnapshot Receiver(string code, string protectedContent)
        {
            var snapshot = new InvoicePartySnapshot { Id = Run.NewId(), TenantId = TenantId, InvoiceId = Cases[code].InvoiceId, Role = "RECEIVER", ProtectedContent = protectedContent, ContentHash = "frozen", CreatedAt = Start };
            Run.Known[snapshot.Id] = $"receiver-{code}";
            return snapshot;
        }

        // The submission job the owner's click queued, whose priority the follow-up jobs take.
        public Task AddSubmitJobAsync(string code, int priority) => EditAsync(db =>
        {
            var key = $"{InvoicingJobTypes.InvoiceSubmit}:{Cases[code].InvoiceId}:golden";
            var job = new IntegrationJob
            {
                Id = Run.NewId(),
                TenantId = TenantId,
                ConnectionId = ProviderId,
                JobType = InvoicingJobTypes.InvoiceSubmit,
                PayloadJson = PayloadWithoutPackage(code),
                PayloadVersion = 1,
                PayloadHash = "h",
                JobDedupKey = key,
                EffectIdempotencyKey = key,
                Status = JobStatus.Succeeded,
                Priority = priority,
                AvailableAt = Start,
                CorrelationId = "golden",
                CreatedAt = Start,
                Version = 1
            }.Stamped();
            Run.Known[job.Id] = $"submit-job-{code}";
            db.IntegrationJobs.Add(job);
            return Task.CompletedTask;
        });

        public Task AddCapabilitiesAsync(Guid connectionId, params string[] codes) => EditAsync(db =>
        {
            foreach (var code in codes)
            {
                var capability = new PlatformCapability { Id = Run.NewId(), TenantId = TenantId, ConnectionId = connectionId, Code = code, ApiVersion = "1.0.0", Environment = "PRODUCTION", StoreScope = "golden" };
                Run.Known[capability.Id] = $"capability-{code}";
                db.PlatformCapabilities.Add(capability);
            }
            return Task.CompletedTask;
        });

        public Task ChangeConnectionAsync(Guid connectionId, Action<PlatformConnection> change) =>
            EditAsync(async db => change(await db.PlatformConnections.SingleAsync(x => x.TenantId == TenantId && x.Id == connectionId)));

        public Task SubmitAsync(string label, string code, SubmitPorts port, string? correlation = null, bool expectThrow = false) =>
            InvoiceJobAsync(label, InvoicingJobTypes.InvoiceSubmit, PayloadWithoutPackage(code), port, correlation, expectThrow: expectThrow);

        public Task FetchAsync(string label, string code, SubmitPorts port, string? extra = null, bool expectThrow = false) =>
            InvoiceJobAsync(label, InvoicingJobTypes.InvoiceDocumentFetch, PayloadWithoutPackage(code, extra), port, expectThrow: expectThrow);

        public Task ProbeAsync(string label, string code, SubmitPorts port, bool expectThrow = false) =>
            InvoiceJobAsync(label, InvoicingJobTypes.StageCapabilityProbe, PayloadWithoutPackage(code), port, expectThrow: expectThrow);

        // One run of an invoice job through the processor with a token of its own (port.StopWorker cancels it), on the provider's
        // connection unless another is named. A job run again keeps its correlation id (correlation: the label of its first run).
        public async Task InvoiceJobAsync(string label, string jobType, string payloadJson, SubmitPorts port, string? correlation = null, Guid? connectionId = null, bool expectThrow = false)
        {
            for (var number = 1; number <= 9; number++) Run.Known[Guid.Parse(Ettn(number))] = $"ettn-{number}";
            using var stop = new CancellationTokenSource();
            port.Begin(stop);
            await using var db = Context(new SubmitTrace(port), new LostCommit(port), new FailedLookup(port));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(Run.Settings).Build();
            var processor = InvoicingJobProcessorGraph.Create(db, port, port, port, Clock, configuration, new GoldenProtection());
            var reads = Clock.Reads;
            JobExecutionResult? result = null;
            string? thrown = null;
            try
            {
                result = await processor.ProcessAsync(TenantId, connectionId ?? ProviderId, jobType, payloadJson, $"isu-{correlation ?? label}", stop.Token);
            }
            catch (Exception exception) when (expectThrow)
            {
                thrown = exception.GetType().Name;
            }
            Assert.True(expectThrow == (thrown is not null), $"{label}: thrown={thrown}");
            Run.Runs.Add(new { Step = $"{Run.Runs.Count + 1}. {label}", JobType = jobType, Result = result, Thrown = thrown, Events = port.Events.ToList(), ClockReads = Clock.Reads - reads });
        }
    }

    // Protects a text by writing its purpose in front of it: the stored content is the same on every run, and only a protector of
    // the same purpose reads it.
    private sealed class GoldenProtection(string purpose = "") : IDataProtector
    {
        private byte[] Prefix => Encoding.UTF8.GetBytes($"golden|{purpose}|");
        public IDataProtector CreateProtector(string purpose) => new GoldenProtection(purpose);
        public byte[] Protect(byte[] plaintext) => [.. Prefix, .. plaintext];
        public byte[] Unprotect(byte[] protectedData) => protectedData.AsSpan().StartsWith(Prefix) ? protectedData[Prefix.Length..] : throw new CryptographicException("golden: written for another purpose");
    }

    // Every save, in the list the ports' calls go to, with the token it was given; a save the scenario fails is never written.
    private sealed class SubmitTrace(SubmitPorts port) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var db = eventData.Context!;
            var rows = db.ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .Select(x => x.State == EntityState.Modified
                    ? $"{x.State} {x.Metadata.ClrType.Name}({string.Join(",", x.Properties.Where(property => property.IsModified).Select(property => property.Metadata.Name).Order(StringComparer.Ordinal))})"
                    : $"{x.State} {x.Metadata.ClrType.Name}")
                .GroupBy(x => x, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => $"{group.Key} x{group.Count()}").ToList();
            var fault = port.NextSave();
            port.Events.Add($"save {port.Token(cancellationToken)} {(db.Database.CurrentTransaction is null ? "no-transaction" : "transaction")}{(fault is null ? "" : $" FAILS({fault.GetType().Name})")}: {string.Join(", ", rows)}");
            return fault is null ? ValueTask.FromResult(result) : throw fault;
        }
    }

    // A commit that happened although its answer never came back: the rows are stored, the context still holds them as unsaved.
    private sealed class LostCommit(SubmitPorts port) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (!port.TakeLostCommit()) return Task.CompletedTask;
            port.Events.Add("the commit happened, its answer was lost");
            throw new TimeoutException("golden: the commit's answer was lost");
        }
    }

    // A read of one table that fails once the fiscal request has left.
    private sealed class FailedLookup(SubmitPorts port) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (port.FailReadsOf is not { } table || !port.Sent || !command.CommandText.StartsWith("SELECT", StringComparison.Ordinal) || !command.CommandText.Contains(table, StringComparison.Ordinal))
                return ValueTask.FromResult(result);
            port.Events.Add($"read of {table} FAILS");
            throw new TimeoutException("golden: the read failed");
        }
    }

    // The invoice provider's port, the marketplace's invoice port and the file store, scripted. The answers are given in the order of
    // the calls; a call past the script is answered GOLDEN_UNSCRIPTED (a marketplace read: "NotInvoiced", so a submission goes on).
    // Every call is recorded with the token it was given, its context and its body (the fiscal payload whole, as it is sent).
    private sealed class SubmitPorts : IInvoiceProviderPort, IInvoiceMarketplacePort, IPrivateFileStorage
    {
        public List<string> Events { get; } = [];
        public List<Func<ExternalInvoiceDeliveryReference, AdapterResult<InvoiceDeliveryStatus>>> Reads { get; init; } = [];
        public List<Func<EInvoiceTaxpayerLookup>> Lookups { get; init; } = [];
        public List<Func<InvoiceSubmission, AdapterResult<InvoiceSubmissionResult>>> Submits { get; init; } = [];
        public List<Func<ExternalInvoiceReference, AdapterResult<InvoiceRemoteStatus>>> Statuses { get; init; } = [];
        public List<Func<AdapterResult<RemoteInvoiceDocument>>> Documents { get; init; } = [];
        // What another worker does while the marketplace is read, the fiscal request is on its way, or the document is read.
        public Func<int, Task>? WhileReading { get; set; }
        public Func<Task>? WhileSubmitting { get; set; }
        public Func<Task>? WhileFetching { get; set; }
        public Func<Exception>? SubmitThrows { get; set; }
        public Func<Exception>? FileThrows { get; set; }
        // The saves of the run that fail before they are written, by their number (1: the first), and the one whose commit is not answered.
        public Dictionary<int, Func<Exception>> FailSaves { get; init; } = [];
        public int? LoseCommitOfSave { get; init; }
        // The table whose reads fail after the fiscal request left.
        public string? FailReadsOf { get; init; }
        public bool Sent { get; private set; }
        public List<long> SavedAt { get; } = [];
        private CancellationTokenSource? worker;
        private bool commitLost;
        private int reads, lookups, submits, statuses, documents;

        public void Begin(CancellationTokenSource stop) => worker = stop;

        public void StopWorker() => worker!.Cancel();

        public string Token(CancellationToken token) => token == worker!.Token ? "token=job" : token == CancellationToken.None ? "token=none" : "token=other";

        public Exception? NextSave()
        {
            SavedAt.Add(Stopwatch.GetTimestamp());
            return FailSaves.TryGetValue(SavedAt.Count, out var fault) ? fault() : null;
        }

        public bool TakeLostCommit()
        {
            if (commitLost || LoseCommitOfSave != SavedAt.Count) return false;
            return commitLost = true;
        }

        private void Record(string method, AdapterContext context, CancellationToken token, params object?[] arguments) =>
            Events.Add($"{method} {Token(token)} connection={context.ConnectionId} key={context.IdempotencyKey} correlation={context.CorrelationId} op={context.Operation} "
                + $"deadline={JobGolden.Time(context.DeadlineUtc)} stageProbe={context.IsStageCapabilityProbe} {string.Join(" ", arguments.Select(JobGolden.Json))}".TrimEnd());

        private static AdapterResult<T> Unscripted<T>() => AdapterResult<T>.Failure(GoldenMarketplace.Error(AdapterErrorClass.NotSupported, "GOLDEN_UNSCRIPTED"));

        public async Task<AdapterResult<InvoiceDeliveryStatus>> QueryDeliveryAsync(AdapterContext context, ExternalInvoiceDeliveryReference reference, CancellationToken cancellationToken)
        {
            Record("invoices.QueryDelivery", context, cancellationToken, reference);
            if (WhileReading is not null) await WhileReading(reads + 1);
            var answer = reads < Reads.Count ? Reads[reads] : null;
            reads++;
            return answer?.Invoke(reference) ?? AdapterResult<InvoiceDeliveryStatus>.Success(new(reference.ExternalReference, "NotInvoiced", true));
        }

        public Task<EInvoiceTaxpayerLookup> LookupTaxpayerAsync(AdapterContext context, string taxId, bool fresh, CancellationToken cancellationToken)
        {
            Record("provider.LookupTaxpayer", context, cancellationToken, taxId, fresh);
            var answer = lookups < Lookups.Count ? Lookups[lookups] : null;
            lookups++;
            return Task.FromResult(answer?.Invoke() ?? EInvoiceTaxpayerLookup.Unknown("GOLDEN_UNSCRIPTED"));
        }

        public async Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken)
        {
            Record("provider.Submit", context, cancellationToken, submission with { PayloadJson = "below" });
            Assert.Equal(Hash(submission.PayloadJson), submission.RequestHash);
            Events.Add($"provider.Submit payload {submission.PayloadJson}");
            Sent = true;
            if (WhileSubmitting is not null) await WhileSubmitting();
            if (SubmitThrows is not null) throw SubmitThrows();
            var answer = submits < Submits.Count ? Submits[submits] : null;
            submits++;
            return answer?.Invoke(submission) ?? Unscripted<InvoiceSubmissionResult>();
        }

        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken)
        {
            Record("provider.QueryStatus", context, cancellationToken, reference);
            var answer = statuses < Statuses.Count ? Statuses[statuses] : null;
            statuses++;
            return Task.FromResult(answer?.Invoke(reference) ?? Unscripted<InvoiceRemoteStatus>());
        }

        public async Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken)
        {
            Record("provider.GetDocument", context, cancellationToken, reference, documentKind);
            if (WhileFetching is not null) await WhileFetching();
            var answer = documents < Documents.Count ? Documents[documents] : null;
            documents++;
            return answer?.Invoke() ?? Unscripted<RemoteInvoiceDocument>();
        }

        public async Task<string> SaveAsync(Guid tenantId, string relativeName, string mimeType, Stream content, long maximumBytes, CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, CancellationToken.None);
            Events.Add($"files.Save {Token(cancellationToken)} {tenantId} {relativeName} {mimeType} maximum={maximumBytes} \"{Encoding.UTF8.GetString(buffer.ToArray())}\"");
            return FileThrows is null ? $"stored/{relativeName}" : throw FileThrows();
        }

        private Task<AdapterResult<T>> Refused<T>(string method, AdapterContext context, CancellationToken token)
        {
            Record(method, context, token);
            return Task.FromResult(AdapterResult<T>.Failure(GoldenMarketplace.Error(AdapterErrorClass.NotSupported, "GOLDEN_MUST_NOT_BE_CALLED")));
        }

        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) => Refused<ConnectionIdentity>("provider.TestConnection", context, cancellationToken);
        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => Refused<InvoiceCancellationResult>("provider.Cancel", context, cancellationToken);
        public Task<AdapterResult<InvoiceDeliveryResult>> DeliverAsync(AdapterContext context, InvoiceDeliveryCommand command, CancellationToken cancellationToken) => Refused<InvoiceDeliveryResult>("invoices.Deliver", context, cancellationToken);
        public Task<Stream> OpenReadAsync(Guid tenantId, string storedPath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(Guid tenantId, string storedPath, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
