using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The claim upsert (ReturnIngestionService.UpsertReturn / UpsertReturnCore) read by read, pinned as a golden before
// UpsertReturnCore is split into its stages (method split plan, 13 Dec 2026). Every step stores one marketplace read and
// the golden keeps the run's counters and reasons and every row of the tenant afterwards (claims, lines, decisions,
// issues, orders): a claim whose order the panel lacks, a first read with unlinked, quantity-less and alternate-id lines
// and cargo facts, an equal re-read, an older snapshot that only merges cargo, a partial line decision, an unknown
// status word and the known one after it with an open decision settled, a refused transition, a seller receipt the
// marketplace has not caught up with, a Hepsiburada refund with and without its amount, and a cancellation.
// Rewrite only on purpose (MARKETPLACEHUB_UPDATE_GOLDENS, GoldenUpdatePolicy).
[Collection("postgres-integration")]
public sealed class ReturnIngestionGoldenPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;

    private sealed record Seeded(Guid TenantId, Guid Trendyol, Guid Hepsiburada, Guid N11, Dictionary<Guid, string> Known);

    [PostgreSqlFact]
    public async Task EachClaimReadStoresThePinnedRows()
    {
        using var culture = JobGolden.InvariantCulture();
        var seeded = await SeedAsync();
        var steps = new List<object>();
        async Task Step(string name, Guid connectionId, RemoteReturnClaim remote, int minutes)
        {
            var clock = new FrozenClock(Start.AddMinutes(minutes));
            await using var db = fixture.CreateContext(clock);
            var run = new JobRunContext();
            var orders = new OrderIngestionService(db, new IssueRecorder(db), new SyncCursorStore(db), clock, null, run);
            var returns = new ReturnIngestionService(db, new IssueRecorder(db), clock, new ConfigurationBuilder().Build(), orders, run);
            await returns.UpsertReturn(seeded.TenantId, connectionId, remote, CancellationToken.None);
            await using var check = fixture.CreateContext();
            steps.Add(new
            {
                Step = name,
                Run = new { run.InsertedCount, run.UpdatedCount, run.SkippedCount, run.FailedCount, run.ReadReturnSkipReason, run.ReadReturnFailReason },
                Tables = await JobGolden.TablesAsync(check, seeded.TenantId, seeded.Known)
            });
        }

        await Step("order-missing", seeded.N11, Claim("N11-CLAIM", "N11-ORDER", "WaitingInAction", Start, [Line("n-1", "nl-1", 1m, "WaitingInAction")]), 0);
        var first = Claim("TY-CLAIM", "TY-ORDER", "WaitingInAction", Start.AddMinutes(1),
            [Line("rl-1", "ol-1", 1m, "WaitingInAction"), Line("rl-2", "ol-2", 1m, "WaitingInAction"), Line("rl-x", "ol-missing", 1m, "WaitingInAction"),
                Line("rl-0", "ol-3", 0m, "WaitingInAction"), Line("rl-alt", "not-a-line", 2m, "WaitingInAction") with { AlternateExternalOrderLineIds = ["ol-3"] }, Line("rl-none", "", 1m, "WaitingInAction")]) with
        {
            CargoProviderName = " Aras Kargo ",
            CargoTrackingNumber = " TRK-1 ",
            CargoTrackingLink = "https://kargotakip.araskargo.com.tr/mainpage.aspx?code=TRK-1",
            RequestedAt = Start.AddDays(-1),
            ActionDueAt = Start.AddDays(2),
            CustomerRequest = "CHANGE",
            ReplacementInfoPresent = false
        };
        await Step("first-read", seeded.Trendyol, first, 1);
        await Step("equal-re-read", seeded.Trendyol, first, 2);
        await Step("older-snapshot", seeded.Trendyol, first with { RawStatus = "Accepted", LastModifiedAt = Start, CargoTrackingNumber = "TRK-2", ReasonText = "eski" }, 3);
        await Step("partial-decision", seeded.Trendyol, first with
        {
            LastModifiedAt = Start.AddMinutes(10),
            Lines = [Line("rl-1", "ol-1", 1m, "Accepted"), Line("rl-2", "ol-2", 1m, "WaitingInAction")],
            ReplacementPackage = new RemoteReplacementPackage("RP-1", "Yurtiçi", "YT-1", null)
        }, 10);
        await Step("unknown-word", seeded.Trendyol, first with { RawStatus = "SomethingNew", LastModifiedAt = Start.AddMinutes(20), Lines = [Line("rl-1", "ol-1", 1m, "SomethingNew"), Line("rl-2", "ol-2", 1m, "SomethingNew")] }, 20);
        await using (var db = fixture.CreateContext())
        {
            var claim = await db.ReturnClaims.SingleAsync(x => x.TenantId == seeded.TenantId && x.ExternalClaimId == "TY-CLAIM");
            var decision = new ReturnDecision { Id = Guid.CreateVersion7(), TenantId = seeded.TenantId, ClaimId = claim.Id, Action = "APPROVE", IdempotencyKey = "golden-approve", Status = "PENDING", ActorUserId = Guid.Empty, CreatedAt = Start.AddMinutes(25) };
            seeded.Known[decision.Id] = "decision-approve";
            db.ReturnDecisions.Add(decision);
            await db.SaveChangesAsync();
        }
        await Step("known-word-settles-decision", seeded.Trendyol, first with
        {
            RawStatus = "Accepted",
            LastModifiedAt = Start.AddMinutes(30),
            Lines = [Line("rl-1", "ol-1", 1m, "Accepted"), Line("rl-2", "ol-2", 1m, "Accepted")],
            DecidedAt = Start.AddMinutes(29)
        }, 30);
        await Step("refused-transition", seeded.Trendyol, first with { RawStatus = "Created", LastModifiedAt = Start.AddMinutes(40), Lines = [] }, 40);
        await using (var db = fixture.CreateContext())
            await db.ReturnClaims.Where(x => x.TenantId == seeded.TenantId && x.ExternalClaimId == "TY-CLAIM")
                .ExecuteUpdateAsync(x => x.SetProperty(c => c.RawStatus, "RECEIVED_BY_SELLER").SetProperty(c => c.Status, ReturnClaimStatus.ActionRequired));
        await Step("seller-receipt-not-caught-up", seeded.Trendyol, first with { RawStatus = "Created", LastModifiedAt = Start.AddMinutes(50), Lines = [] }, 50);

        var refund = Claim("HB-CLAIM", "HB-ORDER", "Refunded", Start.AddMinutes(5), [Line("h-1", "hl-1", 1m, "Refunded")]) with
        {
            RefundAmount = 49.90m,
            ResolvedWith = "REFUND",
            CustomerRequest = "REFUND",
            DecidedAt = Start.AddMinutes(4)
        };
        await Step("hepsiburada-refund", seeded.Hepsiburada, refund, 55);
        await Step("hepsiburada-refund-without-amount", seeded.Hepsiburada, refund with { RefundAmount = null, LastModifiedAt = Start.AddMinutes(6) }, 56);
        await Step("hepsiburada-reopened", seeded.Hepsiburada, refund with { RefundAmount = null, RawStatus = "Open", LastModifiedAt = Start.AddMinutes(7), ResolvedWith = null }, 57);

        await Step("cancelled", seeded.Trendyol, first with { RawStatus = "Cancelled", LastModifiedAt = Start.AddMinutes(60), Lines = [] }, 60);

        JobGolden.Matches("ReadJobs/return-ingestion-steps.golden.json", steps, seeded.Known);
    }

    private static RemoteReturnLine Line(string id, string orderLineId, decimal quantity, string status) => new(id, orderLineId, quantity, RawStatus: status);

    private static RemoteReturnClaim Claim(string claimId, string orderId, string rawStatus, DateTimeOffset modifiedAt, IReadOnlyList<RemoteReturnLine> lines) =>
        new(claimId, orderId, rawStatus, "R1", "Beden uymadı", null, modifiedAt, lines, "{}");

    private async Task<Seeded> SeedAsync()
    {
        var known = new Dictionary<Guid, string>();
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"retgold-{Guid.NewGuid():N}"[..30], DisplayName = "return-golden", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Start, UpdatedAt = Start, Version = 1 };
        known[tenant.Id] = "tenant";
        PlatformConnection Connection(string platform)
        {
            var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = platform, ExternalStoreId = $"store-{platform}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
            known[connection.Id] = $"connection-{platform}";
            known[connection.PublicId] = $"connection-public-{platform}";
            return connection;
        }
        var (trendyol, hepsiburada, n11) = (Connection("TRENDYOL"), Connection("HEPSIBURADA"), Connection("N11"));
        await using var db = fixture.CreateContext(new FrozenClock(Start));
        db.Tenants.Add(tenant);
        db.PlatformConnections.AddRange(trendyol, hepsiburada, n11);
        void AddOrder(PlatformConnection connection, string externalOrderId, params string[] lineIds)
        {
            var order = new Order
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = connection.Id,
                ExternalOrderId = externalOrderId,
                OrderNumber = externalOrderId,
                Currency = "TRY",
                OrderedAt = Start.AddDays(-5),
                LastRemoteModifiedAt = Start.AddDays(-5),
                CustomerSnapshotJson = "{}",
                ShipmentAddressSnapshotJson = "{}",
                InvoiceAddressSnapshotJson = "{}",
                DerivedStatus = "DELIVERED",
                CreatedAt = Start.AddDays(-5),
                UpdatedAt = Start.AddDays(-5),
                Version = 1
            }.Derived();
            known[order.Id] = $"order-{externalOrderId}";
            db.Orders.Add(order);
            foreach (var lineId in lineIds)
            {
                var line = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = lineId, Sku = $"SKU-{lineId}", TitleSnapshot = $"Ürün {lineId}", OrderedQuantity = 2, ShippedQuantity = 2, DeliveredQuantity = 2, UnitPrice = 49.90m, RawStatus = "Delivered", Version = 1 };
                known[line.Id] = $"line-{lineId}";
                db.OrderLines.Add(line);
            }
        }
        AddOrder(trendyol, "TY-ORDER", "ol-1", "ol-2", "ol-3");
        AddOrder(hepsiburada, "HB-ORDER", "hl-1");
        await db.SaveChangesAsync();
        return new Seeded(tenant.Id, trendyol.Id, hepsiburada.Id, n11.Id, known);
    }
}
