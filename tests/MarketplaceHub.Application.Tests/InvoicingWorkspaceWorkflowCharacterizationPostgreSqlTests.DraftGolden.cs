using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The safety net for splitting InvoiceDraftService.CreateDraftAsync (method split round 10, 15 Dec 2026): the draft of
// forty fixed worlds, one per refusal and per way a sale invoice is drafted. Each row keeps the call's answer, the invoice,
// its lines and the receiver snapshot as stored, how often the taxpayer lookup was asked, and every statement and
// transaction step the call ran, in order (a hash and the first words of each). A split that moves a check before or after
// a read, changes a query or drops a commit changes this file. The golden was written by the code before the split; rewrite
// it only on purpose: MARKETPLACEHUB_UPDATE_GOLDENS=InvoiceDrafts/draft-rows.golden.json (GoldenUpdatePolicy), then read the diff.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    [GeneratedRegex("@[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex TraceParameter();

    // A statement as one line of the trace: the hash of its whole text and its first words. The text is taken with LF line
    // endings (EF Core writes SQL with Environment.NewLine: CRLF on Windows, LF on the Linux runners, so a hash of the raw text
    // differs between them) and with its parameters numbered in order of first appearance (EF names them after the C# variable,
    // a captured one after the compiler's closure, which moving a statement to another method changes while the statement stays
    // the same). StatementTraceLineTests keeps both.
    internal static string StatementTraceLine(string commandText)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var text = TraceParameter().Replace(commandText.Replace("\r\n", "\n", StringComparison.Ordinal), match =>
        {
            if (!names.TryGetValue(match.Value, out var token)) names[match.Value] = token = $"@p{names.Count}";
            return token;
        });
        var oneLine = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return $"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12]} {oneLine[..Math.Min(oneLine.Length, 90)]}";
    }

    private sealed class GoldenClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // Every statement a context runs and every transaction step around them, in order. Given an error, it also fails the
    // first save that inserts an invoice with it, as a concurrent fiscal write would.
    private sealed class StatementTrace(Exception? failInvoiceInsertWith = null) : DbCommandInterceptor, IDbTransactionInterceptor, ISaveChangesInterceptor
    {
        private readonly List<string> events = [];
        private bool failed;

        public ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (failInvoiceInsertWith is not null && !failed && eventData.Context!.ChangeTracker.Entries<Invoice>().Any(entry => entry.State == EntityState.Added))
            {
                failed = true;
                events.Add("-- SAVE FAILS");
                throw new DbUpdateException("Simulated concurrent fiscal write.", failInvoiceInsertWith);
            }
            return ValueTask.FromResult(result);
        }

        // One line per event: a transaction step as it is, a statement as StatementTraceLine gives it.
        public IReadOnlyList<string> Lines() => [.. events];

        private void Statement(DbCommand command) => events.Add(StatementTraceLine(command.CommandText));

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Statement(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Statement(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Statement(command);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Statement(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            events.Add($"-- BEGIN {result.IsolationLevel}");
            return ValueTask.FromResult(result);
        }

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            events.Add("-- COMMIT");
            return Task.CompletedTask;
        }

        public Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            events.Add("-- ROLLBACK");
            return Task.CompletedTask;
        }
    }

    private static Npgsql.PostgresException UniqueViolation(string constraint) =>
        new("duplicate key value violates unique constraint", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.UniqueViolation, constraintName: constraint);

    // InvoiceDraftService wired as the facade wires it, on a clock that stands still at GoldenNow.
    private InvoiceDraftService GoldenDrafts(AppDbContext db, World world, IInvoiceProviderPort provider)
    {
        var clock = new GoldenClock(GoldenNow);
        var lineResolver = new InvoiceLineResolver(db, clock, provider, world.Protection.CreateProtector("MarketplaceHub.InvoiceTaxIdentity.v1"));
        var jobCommands = new InvoiceJobCommands(db, null!, new ConfigurationBuilder().AddInMemoryCollection(OpenWrites).Build(), clock, lineResolver);
        return new(db, clock, provider, world.Protection.CreateProtector("MarketplaceHub.InvoicePartySnapshot.v1"), lineResolver, jobCommands,
            new InvoiceLinkRevocationService(db, clock, marketplace: null, jobCommands), new InvoiceWorkspaceReader(db, clock));
    }

    private Invoice GoldenInvoice(World world, int scenario, int number, InvoiceStatus status, bool issued = true)
    {
        var invoice = NewInvoice(world, status, issued: issued);
        invoice.Id = GoldenId(scenario, number);
        invoice.IdempotencyKey = $"golden-invoice-{scenario}-{number}";
        invoice.ExternalReference = issued ? $"remote-golden-{scenario}-{number}" : null;
        invoice.InvoiceNumber = issued ? $"GIB2026{scenario:D5}{number:D4}" : null;
        invoice.IssuedAt = invoice.CreatedAt = invoice.UpdatedAt = GoldenNow.AddDays(-1);
        return invoice;
    }

    private ShipmentPackage GoldenPackage(World world, int scenario, int number, decimal amount, ShipmentPackageStatus status = ShipmentPackageStatus.Delivered)
    {
        var package = NewPackage(world.Tenant.Id, world.Marketplace.Id, world.Order.Id, $"wf-golden-{scenario}-package-{number}", amount, status);
        package.Id = GoldenId(scenario, number);
        package.StatusOccurredAt = GoldenNow.AddDays(-1);
        package.CreatedAt = package.UpdatedAt = GoldenNow;
        return package;
    }

    private static PackageLineAllocation GoldenAllocation(World world, ShipmentPackage package, OrderLine line, int scenario, int number, decimal quantity = 1m)
    {
        var allocation = NewAllocation(world, package, line, quantity);
        allocation.Id = GoldenId(scenario, number);
        return allocation;
    }

    // The tenant's invoices as stored, without their generated ids: lines in sequence, the receiver snapshot unprotected.
    private async Task<object> StoredInvoicesAsync(World world)
    {
        await using var db = fixture.CreateContext();
        var tenantId = world.Tenant.Id;
        // Text is ordered here, by code point: the database orders it by its collation, which differs between a local cluster and CI.
        var invoices = (await db.Invoices.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync()).OrderBy(x => x.CreatedAt).ThenBy(x => x.IdempotencyKey, StringComparer.Ordinal).ToList();
        var lines = await db.InvoiceLines.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.LineSequence).ToListAsync();
        var snapshots = (await db.InvoicePartySnapshots.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync()).OrderBy(x => x.Role, StringComparer.Ordinal).ToList();
        var protector = world.Protection.CreateProtector("MarketplaceHub.InvoicePartySnapshot.v1");
        return new
        {
            Invoices = invoices.Select(x => new
            {
                x.IdempotencyKey,
                x.OrderId,
                x.PackageId,
                x.OrderFiscalGuarded,
                x.ProviderConnectionId,
                x.LegalEntityProfileId,
                x.InvoicePolicyId,
                x.InvoiceType,
                x.SequencePurpose,
                Status = x.Status.ToString(),
                x.Currency,
                x.TaxExclusiveTotal,
                x.DiscountTotal,
                x.TaxTotal,
                x.PayableTotal,
                x.Note,
                x.IncludeInternetSalesInfo,
                x.DueAt,
                x.OriginalInvoiceId,
                x.NoInvoiceDueAcknowledgedAt,
                x.LastErrorCode,
                x.CreatedAt,
                x.UpdatedAt,
                x.Version,
                Lines = lines.Where(line => line.InvoiceId == x.Id).Select(line => new
                {
                    line.OrderLineId,
                    line.LineSequence,
                    line.DescriptionSnapshot,
                    line.SkuSnapshot,
                    line.UnitSnapshot,
                    line.Quantity,
                    line.UnitPrice,
                    line.DiscountAmount,
                    line.VatRate,
                    line.VatAmount,
                    line.LineTotal
                }),
                Snapshots = snapshots.Where(snapshot => snapshot.InvoiceId == x.Id).Select(snapshot => new
                {
                    snapshot.Role,
                    snapshot.ContentHash,
                    snapshot.CreatedAt,
                    ContentJson = protector.Unprotect(snapshot.ProtectedContent)
                })
            }),
            QueuedJobs = await db.IntegrationJobs.CountAsync(x => x.TenantId == tenantId),
            AuditActions = (await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => x.Action).ToListAsync()).Order(StringComparer.Ordinal).ToList()
        };
    }

    private async Task GoldenCleanAsync(Guid tenantId)
    {
        await using (var db = fixture.CreateContext())
            await db.ManualOrderInvoiceDeliveryStates.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await DeleteTenantAsync(tenantId);
    }

    private sealed record DraftStory(
        string Name,
        Action<World>? Shape = null,
        Func<World, int, Action<AppDbContext>>? Extra = null,
        Func<World, int, CreateInvoiceCommand>? Command = null,
        Func<FakeProvider>? Provider = null,
        string Platform = "TRENDYOL",
        int Calls = 1,
        Func<Exception>? Fault = null);

    private static CreateInvoiceCommand SaleCommand(World world, bool acknowledge = false, Guid? packageId = null) =>
        new(world.Order.Id, packageId ?? world.Package.Id, world.Provider.Id, null, true, acknowledge);

    private static void TwoLines(World world, string first, string second)
    {
        world.Lines.Clear();
        world.Lines.AddRange([NewLine(world, first, 1m, 60m), NewLine(world, second, 1m, 60m)]);
    }

    private static void EveryLineCancelled(World world)
    {
        world.Lines[0].CancelledQuantity = 1m;
        world.Package.Status = ShipmentPackageStatus.Cancelled;
        world.Package.RawStatus = "UnPacked";
    }

    private static void Corporate(World world)
    {
        world.Order.CustomerSnapshotJson = HepsiburadaCorporateBuyerTests.CorporateCustomer;
        world.Order.InvoiceAddressSnapshotJson = HepsiburadaCorporateBuyerTests.CorporateInvoiceAddress;
        world.Order.Derived();
    }

    private Action<AppDbContext> ReturnOf(World world, int scenario, params int[] lineIndexes) => db =>
    {
        var claim = GoldenClaim(world, scenario);
        db.ReturnClaims.Add(claim);
        foreach (var index in lineIndexes) db.ReturnLines.Add(GoldenReturnLine(world, claim, world.Lines[index], scenario, 40 + index));
    };

    private List<DraftStory> DraftStories() =>
    [
        // The case every rule lets through, and the same request again (the key answers with the same draft).
        new("sale", Calls: 2),
        new("adjustment-refused", Command: (world, s) => new(world.Order.Id, world.Package.Id, world.Provider.Id, GoldenId(s, 99), true)),
        new("unknown-order", Command: (world, s) => new(GoldenId(s, 98), null, world.Provider.Id, null, true)),
        new("manual-document", Extra: (world, s) => db => db.ManualOrderInvoiceDocuments.Add(new ManualOrderInvoiceDocument
        {
            Id = GoldenId(s, 90),
            TenantId = world.Tenant.Id,
            OrderId = world.Order.Id,
            ConnectionId = world.Marketplace.Id,
            IdempotencyKey = $"golden-manual-{s}",
            DocumentType = "LINK",
            DocumentUrl = "https://example.test/golden-invoice.pdf",
            InvoiceNumber = $"MAN2026{s:D9}",
            IssuedAt = GoldenNow.AddDays(-2),
            Status = "ACTIVE",
            CreatedAt = GoldenNow,
            UpdatedAt = GoldenNow
        })),
        new("one-earlier-sale-invoice", Extra: (world, s) => db => db.Invoices.Add(GoldenInvoice(world, s, 60, InvoiceStatus.Accepted))),
        new("two-earlier-sale-invoices", Extra: (world, s) => db =>
        {
            var unguarded = GoldenInvoice(world, s, 61, InvoiceStatus.Rejected, issued: false);
            unguarded.OrderFiscalGuarded = false;
            db.Invoices.AddRange(GoldenInvoice(world, s, 60, InvoiceStatus.Accepted), unguarded);
        }),
        new("foreign-package", Command: (world, s) => SaleCommand(world, packageId: GoldenId(s, 97))),
        new("order-cancelled-unacknowledged", Shape: world => { world.Order.DerivedStatus = "CANCELLED"; world.Order.Derived(); }),
        new("order-cancelled-acknowledged", Shape: world => { world.Order.DerivedStatus = "CANCELLED"; world.Order.Derived(); }, Command: (world, _) => SaleCommand(world, acknowledge: true)),
        new("every-line-cancelled-unacknowledged", Shape: EveryLineCancelled),
        new("every-line-cancelled-acknowledged", Shape: EveryLineCancelled, Command: (world, _) => SaleCommand(world, acknowledge: true)),
        new("selected-package-cancelled", Shape: world => world.Package.Status = ShipmentPackageStatus.Cancelled,
            Extra: (world, s) => db => db.ShipmentPackages.Add(GoldenPackage(world, s, 50, 120m))),
        new("order-undelivered", Shape: world => { world.Order.DerivedStatus = "UNDELIVERED"; world.Order.Derived(); }),
        new("selected-package-payment-pending", Shape: world => world.Package.Status = ShipmentPackageStatus.PaymentPending),
        new("other-package-undelivered", Extra: (world, s) => db => db.ShipmentPackages.Add(GoldenPackage(world, s, 50, 0m, ShipmentPackageStatus.Undelivered))),
        new("provider-is-not-efaturam", Command: (world, _) => new(world.Order.Id, world.Package.Id, world.Marketplace.Id, null, true)),
        new("unreadable-line", Shape: world => world.Package.UnreadableLineCount = 1),
        new("foreign-currency", Shape: world => world.Order.Currency = "USD"),
        new("corporate-lookup-unknown", Shape: Corporate, Platform: "HEPSIBURADA"),
        new("corporate-not-registered", Shape: Corporate, Platform: "HEPSIBURADA",
            Provider: () => new FakeProvider(new EInvoiceTaxpayerLookup(EInvoiceTaxpayerState.NotRegistered, null, []))),
        new("corporate-registered", Shape: Corporate, Platform: "HEPSIBURADA",
            Provider: () => new FakeProvider(new EInvoiceTaxpayerLookup(EInvoiceTaxpayerState.Registered, "ÖRNEK TİCARET", [new("urn:mail:defaultpk@example.test", "PK")]))),
        new("corporate-registered-without-package", Shape: Corporate, Platform: "HEPSIBURADA",
            Provider: () => new FakeProvider(new EInvoiceTaxpayerLookup(EInvoiceTaxpayerState.Registered, "ÖRNEK TİCARET", [new("urn:mail:defaultpk@example.test", "PK")])),
            Command: (world, _) => new(world.Order.Id, null, world.Provider.Id, null, true)),
        new("earchive-without-package", Command: (world, _) => new(world.Order.Id, null, world.Provider.Id, null, true)),
        new("unknown-carrier", Shape: world => world.Package.CargoProviderExternalId = "NO-SUCH-CARRIER"),
        new("package-of-another-connection", Extra: (world, s) => db =>
        {
            var other = NewConnection(world.Tenant.Id, "TRENDYOL", $"wf-golden-{s}-other-seller");
            other.Id = GoldenId(s, 51);
            other.PublicId = GoldenId(s, 52);
            var package = GoldenPackage(world, s, 50, 0m);
            package.ConnectionId = other.Id;
            db.PlatformConnections.Add(other);
            db.ShipmentPackages.Add(package);
        }),
        new("marketplace-holds-an-invoice", Shape: world => world.Package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Invoiced),
        new("marketplace-received-an-invoice", Shape: world => world.Package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Received),
        new("marked-uploaded-by-hand", Shape: world => world.Package.ManualInvoiceStatus = "UPLOADED"),
        new("invoice-creation-switched-off", Shape: world => world.Marketplace.SettingsJson = """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":false}"""),
        new("no-order-lines", Shape: world => world.Lines.Clear()),
        new("allocation-exceeds-line", Extra: (world, s) => db => db.PackageLineAllocations.Add(GoldenAllocation(world, world.Package, world.Lines[0], s, 53, 2m))),
        new("allocation-of-two-packages-incomplete", Shape: world => TwoLines(world, "Birinci paket ürünü", "İkinci paket ürünü"), Extra: (world, s) => db =>
        {
            db.ShipmentPackages.Add(GoldenPackage(world, s, 50, 60m));
            db.PackageLineAllocations.Add(GoldenAllocation(world, world.Package, world.Lines[0], s, 53));
        }),
        new("two-packages", Shape: world => { TwoLines(world, "Birinci paket ürünü", "İkinci paket ürünü"); world.Package.GrossAmount = world.Package.NetAmount = 60m; }, Extra: (world, s) => db =>
        {
            var second = GoldenPackage(world, s, 50, 60m);
            db.ShipmentPackages.Add(second);
            db.PackageLineAllocations.AddRange(GoldenAllocation(world, world.Package, world.Lines[0], s, 53), GoldenAllocation(world, second, world.Lines[1], s, 54));
        }),
        new("fully-returned-unacknowledged", Extra: (world, s) => ReturnOf(world, s, 0)),
        new("fully-returned-acknowledged", Extra: (world, s) => ReturnOf(world, s, 0), Command: (world, _) => SaleCommand(world, acknowledge: true)),
        new("partly-returned", Shape: world => TwoLines(world, "İade edilen ürün", "Kalan ürün"), Extra: (world, s) => ReturnOf(world, s, 0)),
        new("partly-returned-with-an-unexplained-discount", Shape: world =>
        {
            TwoLines(world, "İade edilen ürün", "Kalan ürün");
            world.Order.DiscountAmount = world.Package.DiscountAmount = 10m;
            world.Order.NetAmount = world.Package.NetAmount = 110m;
        }, Extra: (world, s) => ReturnOf(world, s, 0)),
        new("vat-rate-unknown", Shape: world => world.Lines[0].SourceSnapshotJson = "{}"),
        new("one-line-cancelled", Shape: world => { TwoLines(world, "İptal edilen ürün", "Kalan ürün"); world.Lines[0].CancelledQuantity = 1m; }),
        new("one-line-cancelled-with-an-unexplained-discount", Shape: world =>
        {
            TwoLines(world, "İptal edilen ürün", "Kalan ürün");
            world.Lines[0].CancelledQuantity = 1m;
            world.Order.DiscountAmount = world.Package.DiscountAmount = 10m;
            world.Order.NetAmount = world.Package.NetAmount = 110m;
        }),
        new("totals-not-read", Shape: world =>
        {
            world.Order.GrossAmount = world.Order.NetAmount = 0m;
            world.Package.GrossAmount = world.Package.NetAmount = 0m;
        }),
        new("lines-disagree-with-the-total", Shape: world => world.Lines[0].UnitPrice = 100m),
        new("discounted-sale", Shape: world =>
        {
            world.Lines[0].UnitPrice = 150m;
            world.Order.GrossAmount = world.Package.GrossAmount = 150m;
            world.Order.DiscountAmount = world.Package.DiscountAmount = 30m;
        }),
        // The save meets the order's one-invoice slot taken by a concurrent request; any other database error is not swallowed.
        new("concurrent-sale-invoice", Fault: () => UniqueViolation("IX_invoices_TenantId_OrderId_ActiveSaleFiscal")),
        new("another-save-failure", Fault: () => UniqueViolation("IX_invoices_TenantId_LegalEntityProfileId_InvoiceNumber")),
        // The key taken meanwhile by another order's draft: refused cleanly, never answered with that order's invoice (B28).
        new("key-taken-by-another-order", Fault: () => UniqueViolation("IX_invoices_TenantId_IdempotencyKey")),
        // Not chosen on the Trendyol connection: its own Faturalama switch being on is not enough.
        new("trendyol-panel-invoices-off", Shape: world => world.Marketplace.SettingsJson = """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":true}""")
    ];

    [PostgreSqlFact]
    public async Task Drafts_OfFixedWorldsMatchTheirGolden()
    {
        // As the other statement and job goldens do (JobGolden): the machine's culture (tr-TR here, none on CI) is not part of the story.
        using var culture = JobGolden.InvariantCulture();
        var rows = new List<object>();
        var scenario = 100;
        foreach (var story in DraftStories())
        {
            var s = scenario++;
            var world = NewWorld($"wf-draft-{s}", story.Platform);
            story.Shape?.Invoke(world);
            Pinned(world, s);
            await GoldenCleanAsync(world.Tenant.Id);
            await SeedAsync(world, story.Extra?.Invoke(world, s));
            try
            {
                var provider = story.Provider?.Invoke() ?? new FakeProvider();
                var command = story.Command?.Invoke(world, s) ?? SaleCommand(world);
                var calls = new List<object>();
                for (var call = 0; call < story.Calls; call++)
                {
                    var trace = new StatementTrace(story.Fault?.Invoke());
                    await using var db = fixture.CreateContextWith(trace);
                    object answer;
                    try
                    {
                        var result = await GoldenDrafts(db, world, provider).CreateDraftAsync(world.Tenant.Id, command, $"golden-draft-{s}", CancellationToken.None);
                        answer = result.Succeeded
                            ? (object)(result.Value! with { Id = Guid.Empty, Lines = [.. result.Value!.Lines.Select(line => line with { Id = Guid.Empty })] })
                            : new { Refused = result.Error!.Code, Http = result.Error.Status, Text = result.Error.Message, Fields = result.Error.FieldErrors };
                    }
                    catch (DbUpdateException exception)
                    {
                        answer = new { Thrown = exception.GetType().Name, Text = exception.Message };
                    }
                    calls.Add(new { Answer = answer, TransactionLeftOpen = db.Database.CurrentTransaction is not null, TrackedAfter = db.ChangeTracker.Entries().Count(), Statements = trace.Lines() });
                }
                rows.Add(new { Scenario = story.Name, Calls = calls, TaxpayerLookups = provider.Lookups, Stored = await StoredInvoicesAsync(world) });
            }
            finally { await GoldenCleanAsync(world.Tenant.Id); }
        }
        ContractFixture.MatchesGolden("InvoiceDrafts/draft-rows.golden.json", rows, GoldenCaller());
    }
}
