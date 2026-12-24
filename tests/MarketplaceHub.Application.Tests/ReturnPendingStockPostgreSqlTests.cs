using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Stoğa Ekle" on an approval whose marketplace answer was unclear (timeout, 5xx): the choice is kept with the
// decision and applied once a later read of the claim confirms the approval, exactly once; a rejection drops it.
[Collection("postgres-integration")]
public sealed class ReturnPendingStockPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task AnUnclearApproval_KeepsStoğaEkle_AndAppliesItOnceWhenTheApprovalIsConfirmedLater()
    {
        var seed = await SeedAsync("ps-later");
        var port = new UnclearReturnPort("PS-CLAIM", "ps-later-order", seed.ExternalLineIds);
        try
        {
            // The approve call times out: the decision waits for verification, the choice is kept, no stock yet.
            await using (var db = fixture.CreateContext())
            {
                var result = await Service(db, port).ProcessReturnActionInstantAsync(seed.TenantId, seed.UserId, seed.ClaimId, await VersionAsync(seed.ClaimId),
                    new("APPROVE", null, null, [], seed.LineIds, StockLines: [new(seed.LineIds[0], 2m), new(seed.LineIds[1], 1m)]), "ps-later:approve", "ps-later", CancellationToken.None);
                Assert.NotNull(result.Error);
            }
            await using (var verify = fixture.CreateContext())
            {
                var decision = await verify.ReturnDecisions.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.IdempotencyKey == "ps-later:approve");
                Assert.Equal("MANUAL_REVIEW", decision.Status);
                Assert.Equal(ReturnPendingStockPolicy.Pending, decision.StockStatus);
                Assert.Equal([0m, 0m], await OnHandAsync(verify, seed));
                var detail = (await Service(verify, port).ReturnAsync(seed.TenantId, seed.ClaimId, CancellationToken.None)).Value!;
                Assert.All(detail.Lines!, line => Assert.True(line.StockPending));
            }

            // The marketplace did take the approval; the effect check reads the claim and the stock goes back.
            port.Accept();
            await RunEffectCheckAsync(seed, port);
            await using (var verify = fixture.CreateContext())
            {
                var decision = await verify.ReturnDecisions.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.IdempotencyKey == "ps-later:approve");
                Assert.Equal(ReturnPendingStockPolicy.Applied, decision.StockStatus);
                Assert.NotNull(decision.StockSettledAt);
                Assert.Equal([2m, 1m], await OnHandAsync(verify, seed));
                var ledger = await verify.StockLedgerEntries.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToListAsync();
                Assert.Equal(2, ledger.Count);
                Assert.All(ledger, row => { Assert.Equal("RETURN_PASS", row.MovementType); Assert.Equal("RETURN_CLAIM", row.SourceType); Assert.Equal("PS-CLAIM", row.SourceId); Assert.Equal(seed.UserId, row.ActorUserId); });
                Assert.Equal(2, await verify.ReturnStockDispositions.CountAsync(x => x.TenantId == seed.TenantId && x.Disposition == ReturnStockDispositionKind.Pass));
            }

            // Exactly once: another read, and even a choice marked pending again, add nothing more.
            await using (var db = fixture.CreateContext())
            {
                await ReturnPendingStock.SettleClaimAsync(db, seed.TenantId, seed.ClaimId, "ps-later:again", DateTimeOffset.UtcNow, CancellationToken.None);
                await db.SaveChangesAsync();
                await db.ReturnDecisions.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(x => x.SetProperty(d => d.StockStatus, ReturnPendingStockPolicy.Pending));
            }
            await using (var db = fixture.CreateContext())
            {
                await ReturnPendingStock.SettleClaimAsync(db, seed.TenantId, seed.ClaimId, "ps-later:replay", DateTimeOffset.UtcNow, CancellationToken.None);
                await db.SaveChangesAsync();
            }
            await using (var verify = fixture.CreateContext())
            {
                Assert.Equal([2m, 1m], await OnHandAsync(verify, seed));
                Assert.Equal(2, await verify.StockLedgerEntries.CountAsync(x => x.TenantId == seed.TenantId));
                Assert.Equal(ReturnPendingStockPolicy.Applied, (await verify.ReturnDecisions.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId)).StockStatus);
            }
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    [PostgreSqlFact]
    public async Task AnUnclearApproval_ThatEndsRejected_DropsStoğaEkle_WithoutStock()
    {
        var seed = await SeedAsync("ps-reject");
        var port = new UnclearReturnPort("PS-CLAIM", "ps-reject-order", seed.ExternalLineIds);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var result = await Service(db, port).ProcessReturnActionInstantAsync(seed.TenantId, seed.UserId, seed.ClaimId, await VersionAsync(seed.ClaimId),
                    new("APPROVE", null, null, [], seed.LineIds, AddToStock: true), "ps-reject:approve", "ps-reject", CancellationToken.None);
                Assert.NotNull(result.Error);
            }

            port.Reject();
            await RunEffectCheckAsync(seed, port);
            await using var verify = fixture.CreateContext();
            var decision = await verify.ReturnDecisions.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.IdempotencyKey == "ps-reject:approve");
            Assert.Equal(ReturnPendingStockPolicy.Dropped, decision.StockStatus);
            Assert.Equal([0m, 0m], await OnHandAsync(verify, seed));
            Assert.False(await verify.StockLedgerEntries.AnyAsync(x => x.TenantId == seed.TenantId));
            Assert.False(await verify.ReturnStockDispositions.AnyAsync(x => x.TenantId == seed.TenantId));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    [PostgreSqlFact]
    public async Task AnApprovalTheMarketplaceAccepts_StocksAtOnce_AsBefore()
    {
        var seed = await SeedAsync("ps-now");
        var port = new UnclearReturnPort("PS-CLAIM", "ps-now-order", seed.ExternalLineIds, answers: true);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var result = await Service(db, port).ProcessReturnActionInstantAsync(seed.TenantId, seed.UserId, seed.ClaimId, await VersionAsync(seed.ClaimId),
                    new("APPROVE", null, null, [], seed.LineIds, StockLineIds: [seed.LineIds[1]]), "ps-now:approve", "ps-now", CancellationToken.None);
                Assert.Null(result.Error);
                Assert.All(result.Value!.Lines!, line => Assert.False(line.StockPending));
                Assert.False(result.Value.StockPendingNextSync);
            }
            await using var verify = fixture.CreateContext();
            Assert.Equal(ReturnPendingStockPolicy.Applied, (await verify.ReturnDecisions.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId)).StockStatus);
            Assert.Equal([0m, 2m], await OnHandAsync(verify, seed));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // 94-5: half a piece is refused before the marketplace is asked, as the return detail's own stock decision refuses it.
    [PostgreSqlFact]
    public async Task AnApprovalWithHalfAPieceForStock_IsRefusedBeforeAnythingIsSent()
    {
        var seed = await SeedAsync("ps-half");
        var port = new UnclearReturnPort("PS-CLAIM", "ps-half-order", seed.ExternalLineIds, answers: true);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var result = await Service(db, port).ProcessReturnActionInstantAsync(seed.TenantId, seed.UserId, seed.ClaimId, await VersionAsync(seed.ClaimId),
                    new("APPROVE", null, null, [], seed.LineIds, StockLines: [new(seed.LineIds[0], 0.5m)]), "ps-half:approve", "ps-half", CancellationToken.None);
                Assert.Equal("Stoğa eklenecek adet tam sayı olmalıdır.", Assert.Single(result.Error!.FieldErrors!["stockLines"]));
            }
            await using var verify = fixture.CreateContext();
            Assert.False(await verify.ReturnDecisions.AnyAsync(x => x.TenantId == seed.TenantId));
            Assert.Equal([0m, 0m], await OnHandAsync(verify, seed));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Scan row U-2: the approval put the units back in stock and Trendyol rejected the return afterwards. The stock stays as
    // it is (never taken down on its own) and the owner is told to check it: once per rejection, not on every read.
    [PostgreSqlFact]
    public async Task AnApprovedAndStockedReturn_RejectedByTheMarketplaceLater_AsksTheOwnerToCheckTheStock()
    {
        var seed = await SeedAsync("ps-after");
        var port = new UnclearReturnPort("PS-CLAIM", "ps-after-order", seed.ExternalLineIds, answers: true);
        async Task ReadAsync()
        {
            var remote = (await port.GetAsync(null!, "PS-CLAIM", CancellationToken.None)).Value!;
            await using var db = fixture.CreateContext();
            await new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, port, null!, null!, WritesOnConfiguration(), TimeProvider.System)
                .UpsertReturn(seed.TenantId, seed.ConnectionId, remote, CancellationToken.None);
        }
        async Task<OperationalIssue?> StockIssueAsync()
        {
            await using var db = fixture.CreateContext();
            return await db.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == seed.TenantId && x.Code == "RETURN_RESTOCKED_LINE_REJECTED");
        }
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Null((await Service(db, port).ProcessReturnActionInstantAsync(seed.TenantId, seed.UserId, seed.ClaimId, await VersionAsync(seed.ClaimId),
                    new("APPROVE", null, null, [], seed.LineIds, StockLineIds: [seed.LineIds[1]]), "ps-after:approve", "ps-after", CancellationToken.None)).Error);
            await ReadAsync();
            Assert.Null(await StockIssueAsync());

            port.Reject();
            await ReadAsync();
            // One issue: only the second line was put back in stock.
            var issue = await StockIssueAsync();
            Assert.Equal(IssueStatus.Open, issue!.Status);
            Assert.Contains("PS-AFTER-SKU-2 stok kodlu ürünün 2 adedi stoğa eklenmişti", issue.Summary, StringComparison.Ordinal);
            await using (var verify = fixture.CreateContext())
            {
                Assert.Equal(ReturnClaimStatus.Rejected, (await verify.ReturnClaims.AsNoTracking().SingleAsync(x => x.Id == seed.ClaimId)).Status);
                Assert.Equal([0m, 2m], await OnHandAsync(verify, seed));
                await verify.OperationalIssues.Where(x => x.Id == issue.Id).ExecuteUpdateAsync(x => x.SetProperty(row => row.Status, IssueStatus.Resolved));
            }

            // Closed by the owner, it stays closed while the return is still read as rejected.
            await ReadAsync();
            Assert.Equal((IssueStatus.Resolved, 1), ((await StockIssueAsync())!.Status, (await StockIssueAsync())!.OccurrenceCount));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Review of U-2 with 02-2: Trendyol cancels one restocked product while the other keeps the claim alive. The owner is told
    // as for a rejection, and the issue closes by itself once the product reads as approved again.
    [PostgreSqlFact]
    public async Task ARestockedLine_CancelledWhileTheClaimLives_AsksForAStockCheck_AndClosesWhenApprovedAgain()
    {
        var seed = await SeedAsync("ps-cxl");
        try
        {
            await ReadClaimAsync(seed, "ps-cxl-order", "Accepted", ["Accepted", "Accepted"], 1);
            await RestockAsync(seed, seed.LineIds[0]);
            await ReadClaimAsync(seed, "ps-cxl-order", "Accepted", ["Cancelled", "Accepted"], 2);
            Assert.Equal(IssueStatus.Open, (await RestockIssueAsync(seed))?.Status);
            Assert.Contains("reddetti ya da iptal etti", (await RestockIssueAsync(seed))!.Summary, StringComparison.Ordinal);
            await ReadClaimAsync(seed, "ps-cxl-order", "Accepted", ["Accepted", "Accepted"], 3);
            Assert.Equal(IssueStatus.Resolved, (await RestockIssueAsync(seed))!.Status);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Review of U-2: Hepsiburada and Shopify give the claim a status and its lines none, so the claim's rejection speaks for them.
    [PostgreSqlTheory]
    [InlineData("HEPSIBURADA", "Accepted", "Rejected")]
    [InlineData("SHOPIFY", "OPEN", "DECLINED")]
    public async Task ARestockedReturnWithoutLineStatuses_IsJudgedByItsClaim(string platform, string approved, string rejected)
    {
        var seed = await SeedAsync("ps-claim");
        try
        {
            await using (var db = fixture.CreateContext())
            {
                await db.PlatformConnections.Where(x => x.Id == seed.ConnectionId).ExecuteUpdateAsync(x => x.SetProperty(row => row.PlatformCode, platform));
                await db.ReturnLines.Where(x => x.ClaimId == seed.ClaimId).ExecuteUpdateAsync(x => x.SetProperty(row => row.RawStatus, (string?)null));
            }
            await ReadClaimAsync(seed, "ps-claim-order", approved, [null, null], 1);
            await RestockAsync(seed, seed.LineIds[0]);
            await ReadClaimAsync(seed, "ps-claim-order", approved, [null, null], 2);
            Assert.Null(await RestockIssueAsync(seed));
            await ReadClaimAsync(seed, "ps-claim-order", rejected, [null, null], 3);
            await ReadClaimAsync(seed, "ps-claim-order", rejected, [null, null], 4);
            var issue = await RestockIssueAsync(seed);
            Assert.Equal((IssueStatus.Open, 1), (issue?.Status, issue?.OccurrenceCount));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // In a read that names some lines' status only, a line without one is unknown: the claim's rejection does not speak for it.
    [PostgreSqlFact]
    public async Task ARestockedLineWithoutAStatus_BesideLinesThatHaveOne_IsNotTakenForRejected()
    {
        var seed = await SeedAsync("ps-part");
        try
        {
            await ReadClaimAsync(seed, "ps-part-order", "Accepted", ["Accepted", "Accepted"], 1);
            await RestockAsync(seed, seed.LineIds[0]);
            await ReadClaimAsync(seed, "ps-part-order", "Rejected", [null, "Rejected"], 2);
            Assert.Null(await RestockIssueAsync(seed));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    private async Task ReadClaimAsync(Seed seed, string orderId, string claimStatus, string?[] lineStatuses, int minute)
    {
        var lines = seed.ExternalLineIds.Select((id, index) => new RemoteReturnLine(id, id.Replace("CI-", "OL-", StringComparison.Ordinal), 2m, RawStatus: lineStatuses[index])).ToList();
        await using var db = fixture.CreateContext();
        await new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, WritesOnConfiguration(), TimeProvider.System)
            .UpsertReturn(seed.TenantId, seed.ConnectionId, new RemoteReturnClaim("PS-CLAIM", orderId, claimStatus, null, null, null, DateTimeOffset.UtcNow.AddMinutes(minute), lines, "{}"), CancellationToken.None);
    }

    private async Task RestockAsync(Seed seed, Guid lineId)
    {
        await using var db = fixture.CreateContext();
        Assert.Null((await Service(db, null!).ApplyDispositionAsync(seed.TenantId, seed.UserId, seed.ClaimId, new(lineId, "PASS", 2m, "Kontrol edildi"), $"stock:{lineId:N}", "restock", CancellationToken.None)).Error);
    }

    private async Task<OperationalIssue?> RestockIssueAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == seed.TenantId && x.Code == "RETURN_RESTOCKED_LINE_REJECTED");
    }

    // Scan row L47-2: the approval's outcome could never be confirmed and was closed. Onayla and Reddet are open again, and
    // the return itself says which decision it was and when it went; the read that confirms it, or a new decision, ends that.
    [PostgreSqlFact]
    public async Task ADecisionWhoseOutcomeWasNeverConfirmed_IsNamedOnTheReturn()
    {
        var seed = await SeedAsync("ps-lost");
        var port = new UnclearReturnPort("PS-CLAIM", "ps-lost-order", seed.ExternalLineIds);
        async Task<ReturnDetailView> DetailAsync()
        {
            await using var db = fixture.CreateContext();
            return (await Service(db, port).ReturnAsync(seed.TenantId, seed.ClaimId, CancellationToken.None)).Value!;
        }
        async Task AddDecisionAsync(string key, string action, string status, string? errorCode, int minutes)
        {
            await using var db = fixture.CreateContext();
            db.ReturnDecisions.Add(new ReturnDecision { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ClaimId = seed.ClaimId, Action = action, IdempotencyKey = key, Status = status, ErrorCode = errorCode, ActorUserId = seed.UserId, CreatedAt = SentAt.AddMinutes(minutes), ReturnLineIds = [seed.LineIds[0]] });
            await db.SaveChangesAsync();
        }
        try
        {
            Assert.Null((await DetailAsync()).UnresolvedDecision);
            await AddDecisionAsync("ps-lost:1", "APPROVE", "FAILED", "EXTERNAL_EFFECT_UNRESOLVED", 0);
            // Refused outright: it was never taken, so the earlier one is still the open question.
            await AddDecisionAsync("ps-lost:2", "REJECT", "FAILED", "REMOTE_VALIDATION", 1);
            var detail = await DetailAsync();
            Assert.Equal(new ReturnUnresolvedDecisionView("APPROVE", SentAt), detail.UnresolvedDecision);
            Assert.False(detail.DecisionPending);
            Assert.Equal(["APPROVE", "REJECT"], detail.AllowedActions);

            await AddDecisionAsync("ps-lost:3", "REJECT", "SUCCEEDED", null, 2);
            Assert.Null((await DetailAsync()).UnresolvedDecision);

            // One that only looked not applied may still show approved: it is named as well.
            await AddDecisionAsync("ps-lost:4", "APPROVE", "FAILED", "EXTERNAL_EFFECT_NOT_APPLIED", 3);
            Assert.NotNull((await DetailAsync()).UnresolvedDecision);
            // Trendyol took it after all: the line no longer waits.
            await using (var db = fixture.CreateContext())
                await db.ReturnLines.Where(x => x.Id == seed.LineIds[0]).ExecuteUpdateAsync(x => x.SetProperty(line => line.RawStatus, "Accepted"));
            Assert.Null((await DetailAsync()).UnresolvedDecision);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // SIPARIS-STOK-5: while the marketplace takes the approval, a sale changes the same stock row and a claim read saves
    // the claim. The accepted decision is not turned into a server error: it is recorded, and the stock goes back once.
    [PostgreSqlFact]
    public async Task AnAcceptedApproval_SurvivesAStockAndClaimChangeDuringTheCall()
    {
        var seed = await SeedAsync("ps-race");
        var port = new UnclearReturnPort("PS-CLAIM", "ps-race-order", seed.ExternalLineIds, answers: true, duringCall: async () =>
        {
            await using var other = fixture.CreateContext();
            var item = await other.InventoryItems.SingleAsync(x => x.Id == seed.InventoryItemIds[0]);
            item.OnHand += 5m; item.Available += 5m; item.Version++;
            var claim = await other.ReturnClaims.SingleAsync(x => x.Id == seed.ClaimId);
            claim.UpdatedAt = DateTimeOffset.UtcNow; claim.Version++;
            await other.SaveChangesAsync();
        });
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var result = await Service(db, port).ProcessReturnActionInstantAsync(seed.TenantId, seed.UserId, seed.ClaimId, await VersionAsync(seed.ClaimId),
                    new("APPROVE", null, null, [], seed.LineIds, StockLineIds: [seed.LineIds[0]]), "ps-race:approve", "ps-race", CancellationToken.None);
                Assert.Null(result.Error);
            }
            await using var verify = fixture.CreateContext();
            var decision = await verify.ReturnDecisions.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId);
            Assert.Contains(decision.Status, new[] { "SUBMITTED", "SUCCEEDED" });
            Assert.Equal(ReturnPendingStockPolicy.Applied, decision.StockStatus);
            Assert.NotNull((await verify.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId)).CompletedAt);
            Assert.Equal([7m, 0m], await OnHandAsync(verify, seed));
            Assert.Equal(1, await verify.StockLedgerEntries.CountAsync(x => x.TenantId == seed.TenantId && x.MovementType == "RETURN_PASS"));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // SIPARIS-STOK-5: the marketplace takes the approval, but the stock row keeps refusing the write (every attempt a
    // serialization failure): the answer is the claim, marked StockPendingNextSync, the decision stays SUBMITTED with its
    // stock choice and no stock has moved yet; an approval whose stock goes in at once is not marked.
    [PostgreSqlFact]
    public async Task AnAcceptedApproval_WhoseStockKeepsColliding_SaysTheNextReadAddsIt()
    {
        var seed = await SeedAsync("ps-pend");
        var port = new UnclearReturnPort("PS-CLAIM", "ps-pend-order", seed.ExternalLineIds, answers: true);
        var function = $"test_refuse_stock_{seed.TenantId:N}";
        // Test-only DDL built from the test's own tenant id (no outside input).
        var install = $$"""
                CREATE FUNCTION inventory.{{function}}() RETURNS trigger LANGUAGE plpgsql AS $f$
                BEGIN
                    IF NEW."TenantId" = '{{seed.TenantId}}' THEN RAISE EXCEPTION 'busy' USING ERRCODE = '40001'; END IF;
                    RETURN NEW;
                END $f$;
                CREATE TRIGGER {{function}} BEFORE UPDATE ON inventory.inventory_items FOR EACH ROW EXECUTE FUNCTION inventory.{{function}}();
                """;
        var uninstall = $"DROP TRIGGER IF EXISTS {function} ON inventory.inventory_items; DROP FUNCTION IF EXISTS inventory.{function}();";
        await using (var setup = fixture.CreateContext())
            await setup.Database.ExecuteSqlRawAsync(install);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var result = await Service(db, port).ProcessReturnActionInstantAsync(seed.TenantId, seed.UserId, seed.ClaimId, await VersionAsync(seed.ClaimId),
                    new("APPROVE", null, null, [], seed.LineIds, StockLineIds: [seed.LineIds[0]]), "ps-pend:approve", "ps-pend", CancellationToken.None);
                Assert.Null(result.Error);
                Assert.True(result.Value!.StockPendingNextSync);
            }
            await using var verify = fixture.CreateContext();
            var decision = await verify.ReturnDecisions.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId);
            Assert.Equal(("SUBMITTED", ReturnPendingStockPolicy.Pending), (decision.Status, decision.StockStatus));
            Assert.Equal([0m, 0m], await OnHandAsync(verify, seed));
        }
        finally
        {
            await using (var teardown = fixture.CreateContext())
                await teardown.Database.ExecuteSqlRawAsync(uninstall);
            await CleanupAsync(seed.TenantId);
        }
    }

    // L26-1: the approval's answer never came and two minutes later the claim still waits: the decision is taken for not
    // applied, but the marketplace shows it approved later. The decision is then confirmed and its "Stoğa Ekle" goes in once.
    [PostgreSqlFact]
    public async Task AnApprovalThatShowsOnlyAfterTheCheck_IsConfirmed_AndStocked()
    {
        var seed = await SeedAsync("ps-late");
        var port = new UnclearReturnPort("PS-CLAIM", "ps-late-order", seed.ExternalLineIds);
        try
        {
            await ApproveUnclearAsync(seed, port, "ps-late:approve", addToStock: true);
            await AgeEffectAsync(seed);
            await RunEffectCheckAsync(seed, port);
            await using (var verify = fixture.CreateContext())
            {
                var decision = await verify.ReturnDecisions.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId);
                Assert.Equal(("FAILED", "EXTERNAL_EFFECT_NOT_APPLIED", ReturnPendingStockPolicy.Pending), (decision.Status, decision.ErrorCode, decision.StockStatus));
                Assert.Equal([0m, 0m], await OnHandAsync(verify, seed));
            }

            port.Accept();
            await ReadClaimAsync(seed, port);
            await ReadClaimAsync(seed, port);
            await using (var verify = fixture.CreateContext())
            {
                var decision = await verify.ReturnDecisions.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId);
                Assert.Equal(("SUCCEEDED", (string?)null, ReturnPendingStockPolicy.Applied), (decision.Status, decision.ErrorCode, decision.StockStatus));
                Assert.Equal([2m, 2m], await OnHandAsync(verify, seed));
            }
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // The owner decided again after the "not applied" answer, this time without stock: the newer decision speaks for the
    // lines, so the older choice adds nothing and the older decision is not told as applied.
    [PostgreSqlFact]
    public async Task ANewerDecision_ReplacesTheNotAppliedOne_AndItsStockChoice()
    {
        var seed = await SeedAsync("ps-again");
        var port = new UnclearReturnPort("PS-CLAIM", "ps-again-order", seed.ExternalLineIds);
        try
        {
            await ApproveUnclearAsync(seed, port, "ps-again:first", addToStock: true);
            await AgeEffectAsync(seed);
            await RunEffectCheckAsync(seed, port);
            await using (var db = fixture.CreateContext())
            {
                var result = await Service(db, new UnclearReturnPort("PS-CLAIM", "ps-again-order", seed.ExternalLineIds, answers: true)).ProcessReturnActionInstantAsync(seed.TenantId, seed.UserId, seed.ClaimId,
                    await VersionAsync(seed.ClaimId), new("APPROVE", null, null, [], seed.LineIds), "ps-again:second", "ps-again", CancellationToken.None);
                Assert.Null(result.Error);
            }
            port.Accept();
            await ReadClaimAsync(seed, port);
            await using var verify = fixture.CreateContext();
            var first = await verify.ReturnDecisions.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.IdempotencyKey == "ps-again:first");
            Assert.Equal(("FAILED", "EXTERNAL_EFFECT_NOT_APPLIED", ReturnPendingStockPolicy.Dropped), (first.Status, first.ErrorCode, first.StockStatus));
            Assert.Equal([0m, 0m], await OnHandAsync(verify, seed));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // The first approval had gone through after all: the owner's retry is refused for it. The refused retry decided nothing, so
    // the read that shows the return approved confirms the first decision and adds the stock it chose, once.
    [PostgreSqlFact]
    public async Task ARefusedRetry_DoesNotReplaceTheNotAppliedApproval()
    {
        var seed = await SeedAsync("ps-refused");
        var port = new UnclearReturnPort("PS-CLAIM", "ps-refused-order", seed.ExternalLineIds);
        try
        {
            await ApproveUnclearAsync(seed, port, "ps-refused:first", addToStock: true);
            await AgeEffectAsync(seed);
            await RunEffectCheckAsync(seed, port);
            port.RefusesNext = true;
            await using (var db = fixture.CreateContext())
            {
                var result = await Service(db, port).ProcessReturnActionInstantAsync(seed.TenantId, seed.UserId, seed.ClaimId, await VersionAsync(seed.ClaimId),
                    new("APPROVE", null, null, [], seed.LineIds, AddToStock: true), "ps-refused:second", "ps-refused", CancellationToken.None);
                Assert.Equal("TRENDYOL_VALIDATION", result.Error?.Code);
            }
            port.Accept();
            await ReadClaimAsync(seed, port);
            await ReadClaimAsync(seed, port);
            await using var verify = fixture.CreateContext();
            var decisions = await verify.ReturnDecisions.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToDictionaryAsync(x => x.IdempotencyKey);
            Assert.Equal(("SUCCEEDED", ReturnPendingStockPolicy.Applied), (decisions["ps-refused:first"].Status, decisions["ps-refused:first"].StockStatus));
            Assert.Equal(("FAILED", ReturnPendingStockPolicy.Dropped), (decisions["ps-refused:second"].Status, decisions["ps-refused:second"].StockStatus));
            Assert.Equal([2m, 2m], await OnHandAsync(verify, seed));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // L26-1: a claim read arrives while the owner's retry is still on its way. The retry has no outcome yet, so the first choice
    // waits; the retry is then refused and the first approval, confirmed later, still adds its stock, once.
    [PostgreSqlFact]
    public async Task AReadDuringARetry_KeepsTheFirstStockChoice_WhenTheRetryIsRefused()
    {
        var seed = await SeedAsync("ps-open");
        var port = new UnclearReturnPort("PS-CLAIM", "ps-open-order", seed.ExternalLineIds);
        try
        {
            await ApproveUnclearAsync(seed, port, "ps-open:first", addToStock: true);
            await AgeEffectAsync(seed);
            await RunEffectCheckAsync(seed, port);
            await RefusedRetryAsync(seed, "ps-open-order", "ps-open:second", new("APPROVE", null, null, [], seed.LineIds, AddToStock: true), retry => ReadClaimAsync(seed, retry));
            Assert.Equal(("FAILED", ReturnPendingStockPolicy.Pending), await DecisionAsync(seed, "ps-open:first"));
            port.Accept();
            await ReadClaimAsync(seed, port);
            await ReadClaimAsync(seed, port);
            Assert.Equal(("SUCCEEDED", ReturnPendingStockPolicy.Applied), await DecisionAsync(seed, "ps-open:first"));
            Assert.Equal(("FAILED", ReturnPendingStockPolicy.Dropped), await DecisionAsync(seed, "ps-open:second"));
            await using var verify = fixture.CreateContext();
            Assert.Equal([2m, 2m], await OnHandAsync(verify, seed));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // The read during the retry already shows the return approved, and the retry is refused for it. Each choice takes one of the
    // line's two units: whichever decision stocks the line, only one of them does.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnApprovedReadDuringARefusedRetry_StocksTheLineFromOneDecisionOnly(bool retryAddsToStock)
    {
        var seed = await SeedAsync("ps-once");
        var port = new UnclearReturnPort("PS-CLAIM", "ps-once-order", seed.ExternalLineIds);
        ReturnStockLineCommand[] oneEach = [new(seed.LineIds[0], 1m), new(seed.LineIds[1], 1m)];
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Equal("EXTERNAL_EFFECT_VERIFYING", (await Service(db, port).ProcessReturnActionInstantAsync(seed.TenantId, seed.UserId, seed.ClaimId, await VersionAsync(seed.ClaimId),
                    new("APPROVE", null, null, [], seed.LineIds, StockLines: oneEach), "ps-once:first", "ps-once", CancellationToken.None)).Error?.Code);
            await AgeEffectAsync(seed);
            await RunEffectCheckAsync(seed, port);
            await RefusedRetryAsync(seed, "ps-once-order", "ps-once:second", new("APPROVE", null, null, [], seed.LineIds, StockLines: retryAddsToStock ? oneEach : null),
                retry => { retry.Accept(); return ReadClaimAsync(seed, retry); });
            port.Accept();
            await ReadClaimAsync(seed, port);
            await ReadClaimAsync(seed, port);
            await using var verify = fixture.CreateContext();
            Assert.Equal([1m, 1m], await OnHandAsync(verify, seed));
            Assert.Equal(2, await verify.ReturnStockDispositions.CountAsync(x => x.TenantId == seed.TenantId));
            Assert.Equal(("SUCCEEDED", retryAddsToStock ? ReturnPendingStockPolicy.Dropped : ReturnPendingStockPolicy.Applied), await DecisionAsync(seed, "ps-once:first"));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // The retry's own answer is unclear too: both choices wait, and the read that shows the return approved confirms the retry,
    // whose choice counts; the first one falls with that same read.
    [PostgreSqlFact]
    public async Task AnUnclearRetry_ConfirmedLater_StocksItsOwnChoiceOnly()
    {
        var seed = await SeedAsync("ps-both");
        var port = new UnclearReturnPort("PS-CLAIM", "ps-both-order", seed.ExternalLineIds);
        try
        {
            await ApproveUnclearAsync(seed, port, "ps-both:first", addToStock: true);
            await AgeEffectAsync(seed);
            await RunEffectCheckAsync(seed, port);
            await using (var db = fixture.CreateContext())
                Assert.Equal("EXTERNAL_EFFECT_VERIFYING", (await Service(db, port).ProcessReturnActionInstantAsync(seed.TenantId, seed.UserId, seed.ClaimId, await VersionAsync(seed.ClaimId),
                    new("APPROVE", null, null, [], seed.LineIds, StockLines: [new(seed.LineIds[0], 1m)]), "ps-both:second", "ps-both", CancellationToken.None)).Error?.Code);
            await ReadClaimAsync(seed, port);
            Assert.Equal(("FAILED", ReturnPendingStockPolicy.Pending), await DecisionAsync(seed, "ps-both:first"));
            Assert.Equal(("MANUAL_REVIEW", ReturnPendingStockPolicy.Pending), await DecisionAsync(seed, "ps-both:second"));
            port.Accept();
            await ReadClaimAsync(seed, port);
            Assert.Equal(("FAILED", ReturnPendingStockPolicy.Dropped), await DecisionAsync(seed, "ps-both:first"));
            Assert.Equal(("SUCCEEDED", ReturnPendingStockPolicy.Applied), await DecisionAsync(seed, "ps-both:second"));
            await using var verify = fixture.CreateContext();
            Assert.Equal([1m, 0m], await OnHandAsync(verify, seed));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // VD2-1: the approved return goes to Trendyol's own check first. That read does not say the approval was not applied: the
    // decision keeps waiting with its stock choice and no issue opens.
    [PostgreSqlFact]
    public async Task AnApprovalUnderTheMarketplacesOwnCheck_KeepsWaiting()
    {
        var seed = await SeedAsync("ps-fraud");
        var port = new UnclearReturnPort("PS-CLAIM", "ps-fraud-order", seed.ExternalLineIds);
        try
        {
            await ApproveUnclearAsync(seed, port, "ps-fraud:approve", addToStock: true);
            await AgeEffectAsync(seed);
            port.Hold("WaitingFraudCheck");
            Assert.True((await CheckEffectAsync(seed, port)).Continues);
            await using (var verify = fixture.CreateContext())
            {
                var decision = await verify.ReturnDecisions.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId);
                Assert.Equal(("MANUAL_REVIEW", ReturnPendingStockPolicy.Pending), (decision.Status, decision.StockStatus));
                Assert.False(await verify.OperationalIssues.AnyAsync(x => x.TenantId == seed.TenantId));
            }
            port.Accept();
            await RunEffectCheckAsync(seed, port);
            await using var after = fixture.CreateContext();
            Assert.Equal([2m, 2m], await OnHandAsync(after, seed));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // L04-2 and B13-5: n11 and Pazarama have no single-claim read, so only the return list confirms a decision. Once it did,
    // neither the check (its last unclear read) nor the sweep (its last verification job spent) fails it or opens an issue.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADecisionTheReturnListConfirmed_IsNotFailedByItsCheck(bool closedBySweep)
    {
        var seed = await SeedAsync("ps-list");
        var port = new UnclearReturnPort("PS-CLAIM", "ps-list-order", seed.ExternalLineIds);
        try
        {
            await ApproveUnclearAsync(seed, port, "ps-list:approve", addToStock: false);
            await AgeEffectAsync(seed);
            port.Accept();
            await ReadClaimAsync(seed, port);
            port.SingleReadUnsupported = true;
            Guid effectId;
            await using (var db = fixture.CreateContext())
            {
                effectId = await db.ExternalEffectRecords.Where(x => x.TenantId == seed.TenantId).Select(x => x.Id).SingleAsync();
                await db.ExternalEffectRecords.Where(x => x.Id == effectId).ExecuteUpdateAsync(x => x.SetProperty(e => e.UnclearChecks, 20).SetProperty(e => e.VerificationSeconds, 3600));
                await db.IntegrationJobs.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
                if (closedBySweep)
                {
                    var effect = await db.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.Id == effectId);
                    foreach (var key in ExternalEffectSweep.VerificationKeys(effectId))
                    {
                        var job = ExternalEffectReconcilePolicy.NewJob(effect, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
                        (job.JobDedupKey, job.EffectIdempotencyKey, job.Status, job.CompletedAt) = (key, key, JobStatus.Dead, DateTimeOffset.UtcNow);
                        db.IntegrationJobs.Add(job);
                    }
                    await db.SaveChangesAsync();
                }
            }
            if (closedBySweep)
            {
                await using var db = fixture.CreateContext();
                await new ExternalEffectSweep(db, TimeProvider.System).SweepAsync(CancellationToken.None);
            }
            else await RunEffectCheckAsync(seed, port);
            await using var verify = fixture.CreateContext();
            Assert.Equal("SUCCEEDED", (await verify.ReturnDecisions.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId)).Status);
            Assert.Equal("APPLIED", (await verify.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.Id == effectId)).Outcome);
            Assert.False(await verify.OperationalIssues.AnyAsync(x => x.TenantId == seed.TenantId));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // A test store meets the write switches like a live one (owner decision, 10 Dec 2026): the server flag on here, the connection switch in its settings.
    private static IConfiguration WritesOnConfiguration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();

    private static readonly DateTimeOffset SentAt = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid ClaimId, Guid UserId, Guid[] LineIds, string[] ExternalLineIds, Guid[] InventoryItemIds);

    private MarketplaceSalesService Service(AppDbContext db, IReturnPort port) =>
        new(db, new CursorCodec(new EphemeralDataProtectionProvider(), fixture.TimeProvider), WritesOnConfiguration(), null!, null!, port, null!, TimeProvider.System);

    // The verification job the unclear approval queued, run now.
    private async Task RunEffectCheckAsync(Seed seed, IReturnPort port)
    {
        var result = await CheckEffectAsync(seed, port);
        Assert.True(result.Succeeded, result.ErrorSummary);
    }

    private async Task<JobExecutionResult> CheckEffectAsync(Seed seed, IReturnPort port)
    {
        Guid effectId;
        await using (var db = fixture.CreateContext())
            effectId = await db.ExternalEffectRecords.AsNoTracking().Where(x => x.TenantId == seed.TenantId).Select(x => x.Id).SingleAsync();
        await using var processorDb = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(processorDb, null!, null!, null!, null!, null!, null!, null!, port, null!, null!, WritesOnConfiguration(), TimeProvider.System);
        return await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ExternalEffectReconcile, $$"""{"effectId":"{{effectId}}"}""", "pending-stock-check", CancellationToken.None);
    }

    private async Task ApproveUnclearAsync(Seed seed, IReturnPort port, string key, bool addToStock)
    {
        await using var db = fixture.CreateContext();
        var result = await Service(db, port).ProcessReturnActionInstantAsync(seed.TenantId, seed.UserId, seed.ClaimId, await VersionAsync(seed.ClaimId),
            new("APPROVE", null, null, [], seed.LineIds, AddToStock: addToStock), key, "pending-stock", CancellationToken.None);
        Assert.Equal("EXTERNAL_EFFECT_VERIFYING", result.Error?.Code);
    }

    // A second approval the marketplace refuses; duringCall runs while its request is on its way.
    private async Task RefusedRetryAsync(Seed seed, string orderId, string key, ReturnDecisionCommand command, Func<UnclearReturnPort, Task> duringCall)
    {
        UnclearReturnPort? retry = null;
        retry = new UnclearReturnPort("PS-CLAIM", orderId, seed.ExternalLineIds, duringCall: () => duringCall(retry!)) { RefusesNext = true };
        await using var db = fixture.CreateContext();
        var result = await Service(db, retry).ProcessReturnActionInstantAsync(seed.TenantId, seed.UserId, seed.ClaimId, await VersionAsync(seed.ClaimId), command, key, "pending-stock", CancellationToken.None);
        Assert.Equal("TRENDYOL_VALIDATION", result.Error?.Code);
    }

    private async Task<(string Status, string? StockStatus)> DecisionAsync(Seed seed, string key)
    {
        await using var db = fixture.CreateContext();
        var decision = await db.ReturnDecisions.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.IdempotencyKey == key);
        return (decision.Status, decision.StockStatus);
    }

    // The request went out ten minutes ago: old enough for "not applied" to be trusted.
    private async Task AgeEffectAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var sent = DateTimeOffset.UtcNow.AddMinutes(-10);
        await db.ExternalEffectRecords.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(x => x.SetProperty(e => e.SentAt, sent).SetProperty(e => e.CreatedAt, sent));
    }

    // The claim as the return list brings it later.
    private async Task ReadClaimAsync(Seed seed, UnclearReturnPort port)
    {
        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, port, null!, null!, WritesOnConfiguration(), TimeProvider.System);
        await processor.UpsertReturn(seed.TenantId, seed.ConnectionId, port.Claim(), CancellationToken.None);
        await db.SaveChangesAsync();
    }

    private async Task<long> VersionAsync(Guid claimId)
    {
        await using var db = fixture.CreateContext();
        return await db.ReturnClaims.AsNoTracking().Where(x => x.Id == claimId).Select(x => x.Version).SingleAsync();
    }

    private static async Task<decimal[]> OnHandAsync(AppDbContext db, Seed seed)
    {
        var items = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToDictionaryAsync(x => x.Id, x => x.OnHand);
        return seed.InventoryItemIds.Select(id => items[id]).ToArray();
    }

    private async Task<Seed> SeedAsync(string code)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..20], DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "STAGE", DisplayName = code, ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}" };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = $"{code}-order", OrderNumber = $"{code}-order", Currency = "TRY", GrossAmount = 200m, NetAmount = 200m, OrderedAt = now.AddDays(-5), LastRemoteModifiedAt = now.AddDays(-5), CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
        var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalClaimId = "PS-CLAIM", Status = ReturnClaimStatus.ActionRequired, RawStatus = "WaitingInAction", LastRemoteModifiedAt = now.AddDays(-1), CreatedAt = now, UpdatedAt = now, Version = 1 };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "İade ürünü", Description = "", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variants = new List<ProductVariant>(); var orderLines = new List<OrderLine>(); var returnLines = new List<ReturnLine>(); var items = new List<InventoryItem>();
        for (var index = 1; index <= 2; index++)
        {
            var sku = $"{code}-SKU-{index}".ToUpperInvariant();
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, SortOrder = index, Sku = sku, SkuNormalized = sku, OptionSignature = $"Beden={index}", CreatedAt = now, UpdatedAt = now, Version = 1 };
            var orderLine = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, VariantId = variant.Id, ExternalLineId = $"OL-{index}", Sku = sku, TitleSnapshot = $"Ürün {index}", OrderedQuantity = 2m, UnitPrice = 50m, VatRate = 20m, RawStatus = "Delivered" };
            variants.Add(variant); orderLines.Add(orderLine);
            returnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, OrderLineId = orderLine.Id, ExternalLineId = $"CI-{index}", Quantity = 2m, RawStatus = "WaitingInAction" });
            items.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 0m, Available = 0m });
        }
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = MarketplaceExternalWritePolicies.Return, IntervalSeconds = 0, Enabled = true, Version = 1 });
        db.Orders.Add(order);
        db.Products.Add(product);
        db.ProductVariants.AddRange(variants);
        db.OrderLines.AddRange(orderLines);
        db.InventoryItems.AddRange(items);
        db.ReturnClaims.Add(claim);
        db.ReturnLines.AddRange(returnLines);
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, claim.Id, Guid.NewGuid(), returnLines.Select(x => x.Id).ToArray(), returnLines.Select(x => x.ExternalLineId).ToArray(), items.Select(x => x.Id).ToArray());
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AuditLogs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.StockLedgerEntries.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnStockDispositions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnEvidence.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnDecisions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ExternalEffectRecords.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PanelNotifications.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InventoryItems.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ProductVariants.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Products.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ConnectionSyncPolicies.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    // Trendyol whose approve call times out. With answers, the call goes through at once. Each claim item has its own
    // status, and the claim's status is its first item's.
    private sealed class UnclearReturnPort(string claimId, string orderId, IReadOnlyList<string> externalLineIds, bool answers = false, Func<Task>? duringCall = null) : IReturnPort
    {
        private readonly Dictionary<string, string> statuses = externalLineIds.ToDictionary(id => id, _ => "WaitingInAction", StringComparer.Ordinal);

        public void Accept() { foreach (var id in externalLineIds) statuses[id] = "Accepted"; }
        public void Hold(string status) { foreach (var id in externalLineIds) statuses[id] = status; }
        public bool SingleReadUnsupported { get; set; }
        public bool RefusesNext { get; set; }
        public void Reject() { foreach (var id in externalLineIds) statuses[id] = "Rejected"; }

        public async Task<AdapterResult<ReturnActionResult>> ExecuteAsync(AdapterContext context, ReturnActionCommand command, CancellationToken cancellationToken)
        {
            if (duringCall is not null) await duringCall();
            if (RefusesNext)
                return AdapterResult<ReturnActionResult>.Failure(new AdapterError(AdapterErrorClass.Validation, "TRENDYOL_VALIDATION", "İade zaten onaylı", 400, null, null));
            if (!answers)
                return AdapterResult<ReturnActionResult>.Failure(new AdapterError(AdapterErrorClass.TransientNetwork, "TRENDYOL_TIMEOUT", "Zaman aşımı", null, null, null));
            foreach (var lineId in command.ExternalLineItemIds) statuses[lineId] = command.Action == "APPROVE" ? "Accepted" : "Rejected";
            return AdapterResult<ReturnActionResult>.Success(new(command.ExternalClaimId, statuses[command.ExternalLineItemIds[0]], "op-1"));
        }

        public Task<AdapterResult<RemoteReturnClaim>> GetAsync(AdapterContext context, string externalReturnId, CancellationToken cancellationToken) =>
            Task.FromResult(SingleReadUnsupported
                ? AdapterResult<RemoteReturnClaim>.Failure(new AdapterError(AdapterErrorClass.NotSupported, "N11_RETURN_DETAIL_UNSUPPORTED", "Tek iade okuması yok", null, null, null))
                : AdapterResult<RemoteReturnClaim>.Success(Claim()));

        public RemoteReturnClaim Claim() => new(claimId, orderId, statuses[externalLineIds[0]], null, null, null, DateTimeOffset.UtcNow,
            externalLineIds.Select(id => new RemoteReturnLine(id, id.Replace("CI-", "OL-", StringComparison.Ordinal), 2m, RawStatus: statuses[id])).ToList(), "{}");

        public Task<AdapterResult<IReadOnlyList<ReturnIssueReason>>> IssueReasonsAsync(AdapterContext context, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<IReadOnlyList<ReturnIssueReason>>.Success([]));

        public Task<AdapterResult<AdapterPageResult<RemoteReturnClaim>>> PollAsync(AdapterContext context, ReturnPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
