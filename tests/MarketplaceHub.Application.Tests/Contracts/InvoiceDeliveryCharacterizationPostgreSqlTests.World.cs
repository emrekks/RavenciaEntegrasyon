using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The store, the invoices and the runs of one scenario of the DeliverSinglePackage characterization.
public sealed partial class InvoiceDeliveryCharacterizationPostgreSqlTests
{
    private const string PublicBaseUrl = "https://panel.example.test";

    private static string ProviderUrl(string code) => $"https://efaturam.example.test/documents/{code}/invoice";

    private static string NumberOf(int index) => $"DAP2030{index:D9}";

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    // One invoice of one order, as the scenario starts: the order with its package(s), the invoice, its PDF document with
    // E-Faturam's permanent URL, and (when asked) a delivery state left by an earlier run.
    private sealed class Spec(string code)
    {
        public string Code { get; } = code;
        public string? OrderNumber { get; init; }
        public string? ExternalOrderId { get; init; }
        public string OrderStatus { get; init; } = "DELIVERED";
        public string? StoreFront { get; init; }
        public string CustomerSnapshot { get; init; } = "{\"customerFirstName\":\"Golden\"}";
        public Guid? InvoiceId { get; init; }
        public InvoiceStatus InvoiceStatus { get; init; } = InvoiceStatus.MarketplacePending;
        public string? InvoiceLastErrorCode { get; init; }
        public int DeliveryRetryAttempts { get; init; }
        public bool Pdf { get; init; } = true;
        public string? PdfUrl { get; init; }
        public string? PanelDocumentUrl { get; init; }
        public int Packages { get; init; } = 1;
        public bool InvoiceOnFirstPackage { get; init; }
        public MarketplaceInvoiceStatus PackageInvoiceStatus { get; init; } = MarketplaceInvoiceStatus.Unknown;
        public DateTimeOffset? PackageObservedAt { get; init; }
        public string? PackageInvoiceNumber { get; init; }
        public string? PackageInvoiceUrl { get; init; }
        public string? ManualInvoiceStatus { get; init; }
        public string? State { get; init; }
        public string? StateError { get; init; }
        public string? StateReference { get; init; }
        public DateTimeOffset StateUpdatedAt { get; init; } = Start.AddHours(-1);
        public string? StateLink { get; init; }
        public bool StateOtherIdentity { get; init; }
        public int RemoteErrorAttempts { get; init; }
        public (string Id, decimal Ordered, decimal Cancelled)[] Lines { get; init; } = [];
    }

    private sealed record CaseIds(Spec Spec, Guid OrderId, Guid[] PackageIds, string[] PackageExternalIds, Guid InvoiceId, string InvoiceNumber, string PdfUrl);

    private sealed partial class World
    {
        private PostgreSqlTenantIsolationFixture fixture = null!;
        public GoldenRun Run = null!;
        public readonly Dictionary<string, CaseIds> Cases = new(StringComparer.Ordinal);
        public ReadCountingClock Clock { get; } = new(Start);
        public Guid TenantId => Run.Tenant.Id;
        public Guid ConnectionId => Run.Connection.Id;
        public Guid ProviderId;

        public static async Task<World> CreateAsync(PostgreSqlTenantIsolationFixture fixture, string platform, Spec[] specs, string providerEnvironment = "PRODUCTION", string? invoiceLinkSetting = null)
        {
            var w = new World { fixture = fixture, Run = new GoldenRun(fixture, platform) };
            if (invoiceLinkSetting is not null) w.Run.Settings[MarketplaceInvoiceLinkPolicy.SettingKey] = invoiceLinkSetting;
            w.Run.Settings["Marketplace:PublicBaseUrl"] = PublicBaseUrl;
            foreach (var spec in specs)
                if (spec.InvoiceId is { } fixedId) await w.DeleteInvoiceLeftoverAsync(fixedId);
            await w.Run.SeedAsync(db =>
            {
                var provider = new PlatformConnection { Id = w.Run.NewId(), TenantId = w.TenantId, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL_EFATURAM", Environment = providerEnvironment, DisplayName = "E-Faturam", ExternalStoreId = "efaturam-golden", Status = "ACTIVE", ApiVersion = "1.0.0" };
                w.ProviderId = provider.Id;
                w.Run.Known[provider.Id] = "provider-connection";
                w.Run.Known[provider.PublicId] = "provider-public";
                db.PlatformConnections.Add(provider);
                var profile = new LegalEntityProfile { Id = w.Run.NewId(), TenantId = w.TenantId, Title = "profile", ProtectedTaxId = "protected", MaskedTaxId = "E-Faturam", AddressSnapshotJson = "{}", ContactSnapshotJson = "{}", Status = "ACTIVE", CreatedAt = Start, UpdatedAt = Start };
                var policy = new InvoicePolicy { Id = w.Run.NewId(), TenantId = w.TenantId, ProviderConnectionId = provider.Id, TriggerState = "MANUAL_CONFIRMED", PackageScope = "SHIPMENT_PACKAGE", DueRule = "IMMEDIATE", RoundingRule = "LINE_HALF_AWAY_FROM_ZERO", AdjustmentRule = "REJECT_OVER_ONE_KURUS", CreatedAt = Start, UpdatedAt = Start };
                w.Run.Known[profile.Id] = "profile";
                w.Run.Known[policy.Id] = "policy";
                db.LegalEntityProfiles.Add(profile);
                db.InvoicePolicies.Add(policy);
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
                    var packageIds = new List<Guid>();
                    var externalIds = new List<string>();
                    for (var n = 1; n <= spec.Packages; n++)
                    {
                        var externalId = n == 1 ? $"PKG-{code}" : $"PKG-{code}-{n}";
                        var package = GoldenSeeds.NewPackage(w.Run, order, externalId, Start.AddDays(-1));
                        package.MarketplaceInvoiceStatus = spec.PackageInvoiceStatus;
                        package.MarketplaceInvoiceObservedAt = spec.PackageObservedAt;
                        package.MarketplaceInvoiceNumber = spec.PackageInvoiceNumber;
                        package.MarketplaceInvoiceUrl = spec.PackageInvoiceUrl;
                        package.ManualInvoiceStatus = spec.ManualInvoiceStatus;
                        w.Run.Known[package.Id] = n == 1 ? $"package-{code}" : $"package-{code}-{n}";
                        db.ShipmentPackages.Add(package);
                        packageIds.Add(package.Id);
                        externalIds.Add(externalId);
                    }
                    foreach (var (lineId, ordered, cancelled) in spec.Lines)
                        db.OrderLines.Add(new OrderLine { Id = w.Run.NewId(), TenantId = w.TenantId, OrderId = order.Id, ExternalLineId = lineId, Sku = $"SKU-{lineId}", TitleSnapshot = "line", OrderedQuantity = ordered, CancelledQuantity = cancelled, UnitPrice = 10m, RawStatus = "Created" });
                    var invoiceNumber = NumberOf(index);
                    var invoice = new Invoice
                    {
                        Id = spec.InvoiceId ?? w.Run.NewId(),
                        TenantId = w.TenantId,
                        OrderId = order.Id,
                        PackageId = spec.InvoiceOnFirstPackage ? packageIds[0] : null,
                        OrderFiscalGuarded = true,
                        ProviderConnectionId = provider.Id,
                        LegalEntityProfileId = profile.Id,
                        InvoicePolicyId = policy.Id,
                        InvoiceType = "EARSIVFATURA",
                        SequencePurpose = "SALE",
                        Status = spec.InvoiceStatus,
                        Currency = "TRY",
                        TaxExclusiveTotal = 100m,
                        TaxTotal = 20m,
                        PayableTotal = 120m,
                        Note = "golden",
                        IdempotencyKey = $"golden:{code}",
                        ExternalReference = $"remote-{code}",
                        InvoiceNumber = invoiceNumber,
                        IssuedAt = Start.AddHours(-2),
                        LastErrorCode = spec.InvoiceLastErrorCode,
                        DeliveryRetryAttempts = spec.DeliveryRetryAttempts,
                        CreatedAt = Start.AddHours(-3),
                        UpdatedAt = Start.AddHours(-2),
                        Version = 1
                    };
                    w.Run.Known[invoice.Id] = $"invoice-{code}";
                    db.Invoices.Add(invoice);
                    var pdfUrl = spec.PdfUrl ?? ProviderUrl(code);
                    if (spec.Pdf)
                    {
                        var asset = new FileAsset { Id = w.Run.NewId(), TenantId = w.TenantId, Classification = "INVOICE_DOCUMENT", RelativePath = $"golden/{code}.pdf", MimeType = "application/pdf", SizeBytes = 10, Sha256 = new string('B', 64), Status = "ACTIVE", CreatedAt = Start };
                        w.Run.Known[asset.Id] = $"asset-{code}";
                        db.FileAssets.Add(asset);
                        var document = new InvoiceDocument { Id = w.Run.NewId(), TenantId = w.TenantId, InvoiceId = invoice.Id, DocumentType = "PDF", FileAssetId = asset.Id, Sha256 = asset.Sha256, PermanentUrl = spec.PdfUrl == "" ? null : pdfUrl, CreatedAt = Start };
                        w.Run.Known[document.Id] = $"pdf-{code}";
                        db.InvoiceDocuments.Add(document);
                        if (spec.PanelDocumentUrl is not null)
                        {
                            var panel = new InvoiceDocument { Id = w.Run.NewId(), TenantId = w.TenantId, InvoiceId = invoice.Id, DocumentType = InvoiceDeliveredLinks.MarketplaceDeliveryDocumentType, FileAssetId = asset.Id, Sha256 = asset.Sha256, PermanentUrl = spec.PanelDocumentUrl, CreatedAt = Start.AddMinutes(1) };
                            w.Run.Known[panel.Id] = $"panel-document-{code}";
                            db.InvoiceDocuments.Add(panel);
                        }
                    }
                    if (spec.State is not null)
                    {
                        var state = new MarketplaceDeliveryState
                        {
                            Id = w.Run.NewId(),
                            TenantId = w.TenantId,
                            InvoiceId = invoice.Id,
                            ConnectionId = w.ConnectionId,
                            PackageId = packageIds[0],
                            AttemptNumber = Math.Max(1, spec.RemoteErrorAttempts),
                            ExternalIdempotencyKey = $"delivery:{invoice.Id:N}:{packageIds[0]:N}",
                            RequestHash = spec.StateOtherIdentity ? Hash("an-earlier-identity") : Hash(InvoiceMarketplaceRetryPolicy.DeliveryIdentity(invoice.Id, externalIds[0], invoiceNumber)),
                            DeliveryType = "LINK",
                            Status = spec.State,
                            ExternalReference = spec.StateReference,
                            ErrorCode = spec.StateError,
                            InvoiceLink = spec.StateLink,
                            CreatedAt = spec.StateUpdatedAt,
                            UpdatedAt = spec.StateUpdatedAt,
                            Version = 1
                        };
                        w.Run.Known[state.Id] = $"state-{code}";
                        db.MarketplaceDeliveryStates.Add(state);
                    }
                    for (var attempt = 1; attempt <= spec.RemoteErrorAttempts; attempt++)
                        db.MarketplaceDeliveries.Add(new MarketplaceDelivery
                        {
                            Id = w.Run.NewId(),
                            TenantId = w.TenantId,
                            InvoiceId = invoice.Id,
                            ConnectionId = w.ConnectionId,
                            PackageId = packageIds[0],
                            AttemptNumber = attempt,
                            IdempotencyKey = $"golden-attempt:{code}:{attempt}",
                            RequestHash = "h",
                            DeliveryType = "LINK",
                            Status = "UNKNOWN",
                            ErrorCode = "HEPSIBURADA_REMOTE_ERROR",
                            CreatedAt = Start.AddHours(-2).AddMinutes(attempt)
                        });
                    w.Cases[code] = new CaseIds(spec, order.Id, [.. packageIds], [.. externalIds], invoice.Id, invoiceNumber, pdfUrl);
                }
            });
            return w;
        }

        private AppDbContext Context(params IInterceptor[] interceptors) =>
            new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).AddInterceptors(interceptors).Options, new FrozenClock(Start));

        // A fixed invoice id (the one-time delivery's policy names it) is still held by an earlier run on the same database.
        private Task DeleteInvoiceLeftoverAsync(Guid invoiceId) => EditAsync(async db =>
        {
            await db.MarketplaceDeliveries.Where(x => x.InvoiceId == invoiceId).ExecuteDeleteAsync();
            await db.MarketplaceDeliveryStates.Where(x => x.InvoiceId == invoiceId).ExecuteDeleteAsync();
            await db.InvoiceDocuments.Where(x => x.InvoiceId == invoiceId).ExecuteDeleteAsync();
            await db.Invoices.Where(x => x.Id == invoiceId).ExecuteDeleteAsync();
        });

        public async Task EditAsync(Func<AppDbContext, Task> change)
        {
            await using var db = Context();
            await change(db);
            await db.SaveChangesAsync();
        }

        public string Payload(string code, int package = 0, string? extra = null)
        {
            var ids = Cases[code];
            return $"{{\"invoiceId\":\"{ids.InvoiceId}\",\"packageId\":\"{ids.PackageIds[package]}\"{(extra is null ? "" : "," + extra)}}}";
        }

        public string PayloadWithoutPackage(string code, string? extra = null) =>
            $"{{\"invoiceId\":\"{Cases[code].InvoiceId}\"{(extra is null ? "" : "," + extra)}}}";

        private InvoicingJobProcessor Processor(AppDbContext db, GoldenInvoicePorts ports) =>
            InvoicingJobProcessorGraph.Create(db, ports, ports, null!, Clock, new ConfigurationBuilder().AddInMemoryCollection(Run.Settings).Build(), new EphemeralDataProtectionProvider());

        // One run of a MARKETPLACE_INVOICE_DELIVERY job through the processor, recorded with its result (or the exception it let out),
        // the calls it made, what each SaveChanges held and whether it ran in a transaction, and how often the job's clock was read.
        public async Task StepAsync(string label, string payloadJson, GoldenInvoicePorts ports, bool expectThrow = false, Func<Task>? setup = null, CancellationToken cancellationToken = default)
        {
            if (setup is not null) await setup();
            var trace = new SaveTrace();
            await using var db = Context(trace);
            var reads = Clock.Reads;
            JobExecutionResult? result = null;
            string? thrown = null;
            try
            {
                result = await Processor(db, ports).ProcessAsync(TenantId, ConnectionId, InvoicingJobTypes.MarketplaceDelivery, payloadJson, $"idc-{label}", cancellationToken);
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
            var summary = new { Runs = Run.Runs, Tables = await JobGolden.TablesAsync(check, TenantId, Run.Known) };
            // A panel link carries a protected token that differs on every run: only its place is pinned.
            var masked = JsonNode.Parse(TokenPattern().Replace(JobGolden.Json(summary), "/api/v1/public/invoice-documents/<token>/content"))!;
            JobGolden.Matches(golden, masked, Run.Known, maskPayloadHashes: true);
        }

        [GeneratedRegex("/api/v1/public/invoice-documents/[A-Za-z0-9_-]+/content")]
        private static partial Regex TokenPattern();
    }

    // One second later at every reading (as the goldens' clock does), counted, so a refactor that reads the clock a time more or less shows.
    private sealed class ReadCountingClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public int Reads { get; private set; }
        public void Advance(TimeSpan by) => now += by;

        public override DateTimeOffset GetUtcNow()
        {
            Reads++;
            return now += TimeSpan.FromSeconds(1);
        }
    }

    // What each SaveChanges held, and whether it ran inside a transaction.
    private sealed class SaveTrace : SaveChangesInterceptor
    {
        public List<string> Saves { get; } = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var db = eventData.Context!;
            var states = db.ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .GroupBy(x => $"{x.State} {x.Metadata.ClrType.Name}").OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => $"{group.Key} x{group.Count()}").ToList();
            Saves.Add($"{(db.Database.CurrentTransaction is null ? "no-transaction" : "transaction")}: {string.Join(", ", states)}");
            return ValueTask.FromResult(result);
        }
    }

    // The marketplace's invoice port and the invoice provider's port, scripted. Every call is recorded as "<port.Method> key=<idempotency
    // key> op=<operation> [flags] <arguments as JSON>"; the answers are given in the order of the calls (a call past the script is
    // answered GOLDEN_UNSCRIPTED). The provider port must never be called by a delivery: a call to it is recorded and refused.
    private sealed class GoldenInvoicePorts : IInvoiceMarketplacePort, IInvoiceProviderPort
    {
        public List<string> Calls { get; } = [];
        public List<Func<ExternalInvoiceDeliveryReference, AdapterResult<InvoiceDeliveryStatus>>> Reads { get; init; } = [];
        public List<Func<InvoiceDeliveryCommand, AdapterResult<InvoiceDeliveryResult>>> Sends { get; init; } = [];
        // Run while the marketplace is read (before the send) and while the link is on its way: what another writer does meanwhile.
        public Func<int, Task>? WhileReading { get; set; }
        public Func<Task>? WhileSending { get; set; }
        public Func<Exception>? SendThrows { get; set; }
        private int reads, sends;

        private void Record(string method, AdapterContext context, params object?[] args)
        {
            if (Calls.Count >= 200) throw new InvalidOperationException("golden: runaway calls");
            var flags = new List<string> { $"op={context.Operation}" };
            if (context.IsOneTimeInvoiceDeliveryAuthorized) flags.Add($"oneTimeInvoice={context.OneTimeInvoiceDeliveryOrderNumber}");
            if (context.IsAutomaticInvoiceMarketplaceDelivery) flags.Add("autoInvoiceDelivery");
            if (context.IsExplicitManualInvoiceDelivery) flags.Add("manualInvoiceDelivery");
            if (context.IsExchangeInvoiceResend) flags.Add("exchangeResend");
            Calls.Add($"{method} key={context.IdempotencyKey} {string.Join(" ", flags)} {string.Join(" ", args.Select(JobGolden.Json))}".TrimEnd());
        }

        public async Task<AdapterResult<InvoiceDeliveryStatus>> QueryDeliveryAsync(AdapterContext context, ExternalInvoiceDeliveryReference reference, CancellationToken cancellationToken)
        {
            Record("invoices.QueryDelivery", context, reference);
            if (WhileReading is not null) await WhileReading(reads + 1);
            var answer = reads < Reads.Count ? Reads[reads] : null;
            reads++;
            return answer?.Invoke(reference) ?? AdapterResult<InvoiceDeliveryStatus>.Failure(GoldenMarketplace.Error(AdapterErrorClass.NotSupported, "GOLDEN_UNSCRIPTED"));
        }

        public async Task<AdapterResult<InvoiceDeliveryResult>> DeliverAsync(AdapterContext context, InvoiceDeliveryCommand command, CancellationToken cancellationToken)
        {
            Record("invoices.Deliver", context, command);
            if (WhileSending is not null) await WhileSending();
            if (SendThrows is not null) throw SendThrows();
            var answer = sends < Sends.Count ? Sends[sends] : null;
            sends++;
            return answer?.Invoke(command) ?? AdapterResult<InvoiceDeliveryResult>.Failure(GoldenMarketplace.Error(AdapterErrorClass.NotSupported, "GOLDEN_UNSCRIPTED"));
        }

        private Task<AdapterResult<T>> Refused<T>(string method, AdapterContext context)
        {
            Record(method, context);
            return Task.FromResult(AdapterResult<T>.Failure(GoldenMarketplace.Error(AdapterErrorClass.NotSupported, "GOLDEN_PROVIDER_MUST_NOT_BE_CALLED")));
        }

        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) => Refused<ConnectionIdentity>("provider.TestConnection", context);
        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken) => Refused<InvoiceSubmissionResult>("provider.Submit", context);
        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken) => Refused<InvoiceRemoteStatus>("provider.QueryStatus", context);
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) => Refused<RemoteInvoiceDocument>("provider.GetDocument", context);
        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => Refused<InvoiceCancellationResult>("provider.Cancel", context);
    }
}
