using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-002 (ReturnCardColumnsBefore / After): the claim rows a sequence of real saves leaves, column by column (status, TabGroup,
// CardSplit, ApprovedAt, Version): claims added with their lines, a line or a decision saved alone (the claim not loaded: the step
// after the write), a claim changed with a decision in the same save (the step before it), an exchange made that was rejected, a
// completed claim without an approval, several claims in one save and a claim deleted with its lines and decisions. Recorded on the
// code that fills the columns in AppDbContext's two steps; the rows are literal: the steps may move beside their door, the rows may not
// change.
[Collection("postgres-integration")]
public sealed class ReturnCardColumnsSaveRowsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 2, 8, 0, 0, TimeSpan.Zero);

    private sealed record Seeded(Guid TenantId, Guid ConnectionId, Guid OrderId, Guid[] OrderLines);

    private async Task<Seeded> SeedAsync()
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"retrows-{Guid.NewGuid():N}", DisplayName = "retrows", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = T0, UpdatedAt = T0, Version = 1 };
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "TRENDYOL",
            Environment = "PRODUCTION",
            DisplayName = "Trendyol",
            ExternalStoreId = $"s-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            ApiVersion = "V1",
            Version = 1
        };
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ExternalOrderId = "RR-ORDER",
            OrderNumber = "RR-ORDER",
            Currency = "TRY",
            GrossAmount = 100m,
            NetAmount = 100m,
            OrderedAt = T0.AddDays(-5),
            LastRemoteModifiedAt = T0.AddDays(-5),
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "DELIVERED",
            CreatedAt = T0.AddDays(-5),
            UpdatedAt = T0.AddDays(-5),
            Version = 1
        }.Derived();
        var lines = Enumerable.Range(0, 6).Select(j => new OrderLine
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            OrderId = order.Id,
            ExternalLineId = $"RR-{j}",
            Sku = $"RR-{j}",
            TitleSnapshot = "Ürün",
            OrderedQuantity = 1,
            DeliveredQuantity = 1,
            ShippedQuantity = 1,
            UnitPrice = 10m,
            VatRate = 20m,
            RawStatus = "Delivered"
        }).ToList();
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Orders.Add(order);
        db.OrderLines.AddRange(lines);
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, order.Id, [.. lines.Select(x => x.Id)]);
    }

    private static ReturnClaim Claim(Seeded seeded, string external, ReturnClaimStatus status, DateTimeOffset modifiedAt) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seeded.TenantId,
        ConnectionId = seeded.ConnectionId,
        OrderId = seeded.OrderId,
        ExternalClaimId = external,
        Status = status,
        RawStatus = status.ToString(),
        LastRemoteModifiedAt = modifiedAt,
        CreatedAt = T0,
        UpdatedAt = T0,
        Version = 1
    };

    private static ReturnLine Line(ReturnClaim claim, Guid orderLineId, string external, string? rawStatus) =>
        new() { Id = Guid.CreateVersion7(), TenantId = claim.TenantId, ClaimId = claim.Id, OrderLineId = orderLineId, ExternalLineId = external, Quantity = 1m, RawStatus = rawStatus };

    private static ReturnDecision Decision(ReturnClaim claim, string key, string action, string status, DateTimeOffset? completedAt) =>
        new() { Id = Guid.CreateVersion7(), TenantId = claim.TenantId, ClaimId = claim.Id, Action = action, IdempotencyKey = $"{key}-{claim.Id:N}", Status = status, CreatedAt = T0, CompletedAt = completedAt };

    // "<claim> <status> tab=<TabGroup> split=<CardSplit> approved=<ApprovedAt> v<Version>", ordered by the claim's external id.
    private async Task<List<string>> RowsAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        var claims = await db.ReturnClaims.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync();
        return [.. claims.OrderBy(x => x.ExternalClaimId, StringComparer.Ordinal)
            .Select(x => $"{x.ExternalClaimId} {x.Status} tab={x.TabGroup ?? "-"} split={(x.CardSplit is { } split ? split.ToString() : "-")} approved={(x.ApprovedAt is { } at ? at.ToUniversalTime().ToString("O") : "-")} v{x.Version}")];
    }

    [PostgreSqlFact]
    public async Task The_saved_claim_rows_are_exactly_the_card_column_rules_answer()
    {
        var seeded = await SeedAsync();
        var lines = seeded.OrderLines;
        var steps = new List<string>();
        async Task Record(string step) => steps.AddRange((await RowsAsync(seeded.TenantId)).Select(row => $"{step}: {row}"));

        // S1: three claims added with their lines in one save (the step before the write fills each).
        var a = Claim(seeded, "A", ReturnClaimStatus.ActionRequired, T0);
        var b = Claim(seeded, "B", ReturnClaimStatus.AwaitingShipment, T0);
        var c = Claim(seeded, "C", ReturnClaimStatus.Approved, T0.AddMinutes(5));
        var aWaiting = Line(a, lines[1], "A-1", "WaitingInAction");
        var cLine = Line(c, lines[3], "C-0", "Accepted");
        await using (var db = fixture.CreateContext())
        {
            db.ReturnClaims.AddRange(a, b, c);
            db.ReturnLines.AddRange(Line(a, lines[0], "A-0", "Accepted"), aWaiting, Line(b, lines[2], "B-0", null), cLine);
            await db.SaveChangesAsync();
        }
        await Record("S1 three claims added");

        // S2: A's waiting line decided alone (A not loaded): the step after the write writes A without its version.
        await using (var db = fixture.CreateContext())
        {
            (await db.ReturnLines.SingleAsync(x => x.Id == aWaiting.Id)).RawStatus = "Rejected";
            await db.SaveChangesAsync();
        }
        await Record("S2 line of A saved alone");

        // S3: a successful approval of C saved alone: its date is C's approval date.
        await using (var db = fixture.CreateContext())
        {
            db.ReturnDecisions.Add(Decision(c, "c-approve", "APPROVE", "SUCCEEDED", T0.AddMinutes(20)));
            await db.SaveChangesAsync();
        }
        await Record("S3 approval of C saved alone");

        // S4: A approved by the marketplace, with a pending approval in the same save (the step before the write).
        var aApproval = Decision(a, "a-approve", "APPROVE", "PENDING", null);
        await using (var db = fixture.CreateContext())
        {
            var tracked = await db.ReturnClaims.SingleAsync(x => x.Id == a.Id);
            tracked.Status = ReturnClaimStatus.Approved;
            tracked.LastRemoteModifiedAt = T0.AddMinutes(30);
            tracked.BumpVersion();
            db.ReturnDecisions.Add(aApproval);
            await db.SaveChangesAsync();
        }
        await Record("S4 A approved with a pending approval");

        // S5: one save: A's approval succeeds (A not loaded), B moves to waiting for the seller with a new waiting line beside its
        // blank one, and a second, later approval of C that failed.
        await using (var db = fixture.CreateContext())
        {
            var approval = await db.ReturnDecisions.SingleAsync(x => x.Id == aApproval.Id);
            approval.Status = "SUCCEEDED";
            approval.CompletedAt = T0.AddMinutes(40);
            var tracked = await db.ReturnClaims.SingleAsync(x => x.Id == b.Id);
            tracked.Status = ReturnClaimStatus.ActionRequired;
            tracked.LastRemoteModifiedAt = T0.AddMinutes(41);
            tracked.BumpVersion();
            db.ReturnLines.Add(Line(b, lines[4], "B-1", "WaitingInAction"));
            db.ReturnDecisions.Add(Decision(c, "c-approve-2", "APPROVE", "FAILED", T0.AddMinutes(45)));
            await db.SaveChangesAsync();
        }
        await Record("S5 several claims in one save");

        // S6: B rejected by the marketplace after the seller made the exchange: the approved tab, dated by its last change.
        await using (var db = fixture.CreateContext())
        {
            var tracked = await db.ReturnClaims.SingleAsync(x => x.Id == b.Id);
            tracked.Status = ReturnClaimStatus.Rejected;
            tracked.CustomerRequest = ReturnCustomerRequestPolicy.Change;
            tracked.ResolvedWith = ReturnCustomerRequestPolicy.Change;
            tracked.LastRemoteModifiedAt = T0.AddMinutes(50);
            tracked.BumpVersion();
            await db.SaveChangesAsync();
        }
        await Record("S6 exchange made and rejected");

        // S7: C's approvals and its line removed, then C completed with no approval and no line: its last change dates it.
        await using (var db = fixture.CreateContext())
        {
            db.ReturnDecisions.RemoveRange(await db.ReturnDecisions.Where(x => x.ClaimId == c.Id).ToListAsync());
            db.ReturnLines.Remove(await db.ReturnLines.SingleAsync(x => x.Id == cLine.Id));
            await db.SaveChangesAsync();
        }
        await Record("S7 approvals and line of C removed");
        await using (var db = fixture.CreateContext())
        {
            var tracked = await db.ReturnClaims.SingleAsync(x => x.Id == c.Id);
            tracked.Status = ReturnClaimStatus.Completed;
            tracked.LastRemoteModifiedAt = T0.AddMinutes(60);
            tracked.BumpVersion();
            await db.SaveChangesAsync();
        }
        await Record("S7 C completed");

        // S8: A deleted in one save with its lines and decisions, beside a line saved for B: B's columns follow, A is gone.
        await using (var db = fixture.CreateContext())
        {
            db.ReturnDecisions.RemoveRange(await db.ReturnDecisions.Where(x => x.ClaimId == a.Id).ToListAsync());
            db.ReturnLines.RemoveRange(await db.ReturnLines.Where(x => x.ClaimId == a.Id).ToListAsync());
            db.ReturnClaims.Remove(await db.ReturnClaims.SingleAsync(x => x.Id == a.Id));
            (await db.ReturnLines.SingleAsync(x => x.ClaimId == b.Id && x.ExternalLineId == "B-0")).RawStatus = "Accepted";
            await db.SaveChangesAsync();
        }
        await Record("S8 A deleted, line of B saved");

        Assert.Equal(
        [
            "S1 three claims added: A ActionRequired tab=ACTION_REQUIRED split=True approved=- v1",
            "S1 three claims added: B AwaitingShipment tab=SHIPPING split=False approved=- v1",
            "S1 three claims added: C Approved tab=APPROVED split=False approved=2026-12-02T08:05:00.0000000+00:00 v1",
            "S2 line of A saved alone: A ActionRequired tab=ACTION_REQUIRED split=False approved=- v1",
            "S2 line of A saved alone: B AwaitingShipment tab=SHIPPING split=False approved=- v1",
            "S2 line of A saved alone: C Approved tab=APPROVED split=False approved=2026-12-02T08:05:00.0000000+00:00 v1",
            "S3 approval of C saved alone: A ActionRequired tab=ACTION_REQUIRED split=False approved=- v1",
            "S3 approval of C saved alone: B AwaitingShipment tab=SHIPPING split=False approved=- v1",
            "S3 approval of C saved alone: C Approved tab=APPROVED split=False approved=2026-12-02T08:20:00.0000000+00:00 v1",
            "S4 A approved with a pending approval: A Approved tab=APPROVED split=False approved=2026-12-02T08:30:00.0000000+00:00 v2",
            "S4 A approved with a pending approval: B AwaitingShipment tab=SHIPPING split=False approved=- v1",
            "S4 A approved with a pending approval: C Approved tab=APPROVED split=False approved=2026-12-02T08:20:00.0000000+00:00 v1",
            "S5 several claims in one save: A Approved tab=APPROVED split=False approved=2026-12-02T08:40:00.0000000+00:00 v2",
            "S5 several claims in one save: B ActionRequired tab=ACTION_REQUIRED split=False approved=- v2",
            "S5 several claims in one save: C Approved tab=APPROVED split=False approved=2026-12-02T08:20:00.0000000+00:00 v1",
            "S6 exchange made and rejected: A Approved tab=APPROVED split=False approved=2026-12-02T08:40:00.0000000+00:00 v2",
            "S6 exchange made and rejected: B Rejected tab=APPROVED split=False approved=2026-12-02T08:50:00.0000000+00:00 v3",
            "S6 exchange made and rejected: C Approved tab=APPROVED split=False approved=2026-12-02T08:20:00.0000000+00:00 v1",
            "S7 approvals and line of C removed: A Approved tab=APPROVED split=False approved=2026-12-02T08:40:00.0000000+00:00 v2",
            "S7 approvals and line of C removed: B Rejected tab=APPROVED split=False approved=2026-12-02T08:50:00.0000000+00:00 v3",
            "S7 approvals and line of C removed: C Approved tab=APPROVED split=False approved=2026-12-02T08:05:00.0000000+00:00 v1",
            "S7 C completed: A Approved tab=APPROVED split=False approved=2026-12-02T08:40:00.0000000+00:00 v2",
            "S7 C completed: B Rejected tab=APPROVED split=False approved=2026-12-02T08:50:00.0000000+00:00 v3",
            "S7 C completed: C Completed tab=APPROVED split=False approved=2026-12-02T09:00:00.0000000+00:00 v2",
            "S8 A deleted, line of B saved: B Rejected tab=APPROVED split=True approved=2026-12-02T08:50:00.0000000+00:00 v3",
            "S8 A deleted, line of B saved: C Completed tab=APPROVED split=False approved=2026-12-02T09:00:00.0000000+00:00 v2",
        ], steps);
    }
}
