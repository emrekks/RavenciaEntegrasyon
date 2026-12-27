using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 28-3: the open-return follow-up of Hepsiburada keeps a note of its pass in the cursor column (4096 characters). With many
// open returns the note did not fit and the pass failed on every run.
public sealed partial class PostgreSqlTenantIsolationTests
{
    [PostgreSqlFact]
    public async Task HepsiburadaOpenReturnFollowUp_WithManyOpenReturns_StillCompletes()
    {
        var (tenant, connection, _) = await SeedReadGuardConnectionAsync("hb-follow-up-many", "HEPSIBURADA", "RETURNS");
        try
        {
            var order = await AddReturnReadOrderAsync(tenant.Id, connection.Id, "HB-1", "{}");
            await using (var db = fixture.CreateContext())
            {
                for (var index = 0; index < 150; index++)
                {
                    var claim = NewReturnLifecycleClaim(tenant.Id, connection.Id, order, Guid.CreateVersion7(), $"{Guid.NewGuid():D}", fixture.Now, hasCargo: false);
                    claim.Status = ReturnClaimStatus.ActionRequired;
                    claim.RawStatus = "AwaitingAction";
                    db.ReturnClaims.Add(claim);
                }
                await db.SaveChangesAsync();
            }
            var ports = new GoldenMarketplace();
            ports.Answers["returns.Poll"] = _ => AdapterResult<AdapterPageResult<RemoteReturnClaim>>.Success(new([], null, false));

            var result = await RunReadGuardJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnStatusSync, returns: ports);

            Assert.True(result.Succeeded, result.ErrorSummary);
            await using var check = fixture.CreateContext();
            var cursor = await check.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ResourceType == "RETURN_LIFECYCLE");
            Assert.NotNull(cursor.LastSuccessAt);
            using var note = JsonDocument.Parse(cursor.OpaqueCursor!);
            Assert.Equal(150, note.RootElement.GetProperty("unresolvedCount").GetInt32());
            Assert.NotEqual(0, note.RootElement.GetProperty("unresolved").GetArrayLength());
        }
        finally { await DeleteReturnReadTenantAsync(tenant.Id); }
    }

    [Fact]
    public void HepsiburadaFollowUpNote_NamesEveryClaimWhileItFits()
    {
        var seen = new Dictionary<string, List<string>> { ["Accepted"] = ["c-1:Accepted"] };
        using var note = JsonDocument.Parse(HepsiburadaFollowUpNote.Text(DateTimeOffset.UnixEpoch, ["c-1", "c-2"], seen, ["c-2"]));
        Assert.Equal(2, note.RootElement.GetProperty("open").GetArrayLength());
        Assert.Equal("c-1:Accepted", note.RootElement.GetProperty("seen").GetProperty("Accepted")[0].GetString());
        Assert.Equal("c-2", note.RootElement.GetProperty("unresolved")[0].GetString());
    }

    // L92-2: what the note proves. Only an open claim listed under its own undecided word, only as of the pass's beginning less
    // the list's lag; a claim cut from a long note, a decided one and another version's note say nothing.
    [Fact]
    public void HepsiburadaFollowUpNote_SaysWhichClaimsThePassSawUndecided()
    {
        var at = new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);
        var seen = new Dictionary<string, List<string>> { ["Refunded"] = ["c-1:Refunded"], ["AwaitingAction"] = ["c-2:AwaitingAction", "c-4:AwaitingAction", "c-33:AwaitingAction"], ["InDispute"] = ["c-5:InDispute"] };
        var note = HepsiburadaFollowUpNote.Text(at, ["c-1", "c-2", "c-3", "c-5"], seen, ["c-3"]);
        Assert.Equal(at - HepsiburadaFollowUpNote.ListLag, HepsiburadaFollowUpNote.UndecidedAt(note, "c-2"));
        Assert.NotNull(HepsiburadaFollowUpNote.UndecidedAt(note, "c-5"));
        Assert.All(new[] { "c-1", "c-3", "c-4", "c-9" }, id => Assert.Null(HepsiburadaFollowUpNote.UndecidedAt(note, id)));
        Assert.All(new[] { null, "", "not json", "[]", "{}", """{"at":"x","undecided":["c-2"]}""", """{"at":"2026-12-22T09:00:00+00:00","open":["c-2"],"seen":{},"unresolved":[]}""" },
            text => Assert.Null(HepsiburadaFollowUpNote.UndecidedAt(text, "c-2")));

        var many = Enumerable.Range(0, 400).Select(_ => Guid.NewGuid().ToString("D")).ToArray();
        var cut = HepsiburadaFollowUpNote.Text(at, many, new Dictionary<string, List<string>> { ["AwaitingAction"] = [.. many.Select(id => id + ":AwaitingAction")] }, []);
        Assert.InRange(cut.Length, 1, 4096);
        Assert.NotNull(HepsiburadaFollowUpNote.UndecidedAt(cut, many[0]));
        Assert.Null(HepsiburadaFollowUpNote.UndecidedAt(cut, many[^1]));
    }

    // L92-2: a claim approved and paid on Hepsiburada's own panel between two reads. It counts as approved today when the pass
    // before saw it waiting on the same Istanbul day; when that pass was on the day before (or within the list's lag of
    // midnight), or never saw it, the approval stays undated. Nothing but the paid state is dated so.
    [PostgreSqlTheory]
    [InlineData("2026-12-22T06:00:00Z", "2026-12-22T07:00:00Z", "Refunded", true)]
    [InlineData("2026-12-21T20:00:00Z", "2026-12-21T22:00:00Z", "Refunded", false)]
    [InlineData("2026-12-21T21:05:00Z", "2026-12-21T22:00:00Z", "Refunded", false)]
    [InlineData("2026-12-22T06:00:00Z", "2026-12-22T07:00:00Z", "Rejected", false)]
    [InlineData(null, "2026-12-22T07:00:00Z", "Refunded", false)]
    public async Task HepsiburadaPaidClaim_IsApprovedOnTheDayBothReadsShare(string? sawWaitingAt, string readAt, string finalStatus, bool counted)
    {
        var (tenant, connection, _) = await SeedReadGuardConnectionAsync("hb-paid-between-reads", "HEPSIBURADA", "RETURNS");
        try
        {
            var order = await AddReturnReadOrderAsync(tenant.Id, connection.Id, "HB-2", "{}");
            await using (var db = fixture.CreateContext())
            {
                var stored = NewReturnLifecycleClaim(tenant.Id, connection.Id, order, Guid.CreateVersion7(), "claim-paid", DateTimeOffset.Parse("2026-12-20T09:00:00Z"), hasCargo: false);
                stored.Status = ReturnClaimStatus.ActionRequired;
                stored.RawStatus = "AwaitingAction";
                db.ReturnClaims.Add(stored);
                await db.SaveChangesAsync();
                // The helper dates the order from the real clock; the list hides an order placed after this test's own "now".
                await db.Orders.Where(x => x.Id == order).ExecuteUpdateAsync(set => set.SetProperty(x => x.OrderedAt, DateTimeOffset.Parse("2026-12-18T09:00:00Z")));
            }
            var markedAt = DateTimeOffset.Parse("2026-12-19T09:00:00Z");
            if (sawWaitingAt is not null) await FollowUpAsync(DateTimeOffset.Parse(sawWaitingAt), "AwaitingAction", markedAt);
            var read = DateTimeOffset.Parse(readAt);
            await FollowUpAsync(read, finalStatus, read.AddMinutes(-1));

            await using var check = fixture.CreateContext();
            var claim = await check.ReturnClaims.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            Assert.Equal(finalStatus == "Refunded" ? ReturnClaimStatus.Completed : ReturnClaimStatus.Rejected, claim.Status);
            Assert.Equal(counted ? read : null, claim.DecidedAt);
            Assert.Equal(counted ? 1 : 0, (await SalesAt(check, read).ReturnSummaryAsync(tenant.Id, new ReturnListQuery(), CancellationToken.None)).Metrics!.TodayApproved);

            // The next read keeps what the first one proved.
            if (counted)
            {
                await using var again = fixture.CreateContext();
                await Processor(again, new GoldenMarketplace(), read.AddHours(20)).UpsertReturn(tenant.Id, connection.Id, Claim("Refunded", read.AddHours(1)), CancellationToken.None);
                await again.SaveChangesAsync();
                Assert.Equal(read, (await check.ReturnClaims.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).DecidedAt);
            }
        }
        finally { await DeleteReturnReadTenantAsync(tenant.Id); }

        async Task FollowUpAsync(DateTimeOffset at, string status, DateTimeOffset modifiedAt)
        {
            var ports = new GoldenMarketplace();
            ports.Answers["returns.Poll"] = args => AdapterResult<AdapterPageResult<RemoteReturnClaim>>.Success(
                new(args.OfType<ReturnPollWindow>().Single().Status == status ? [Claim(status, modifiedAt)] : [], null, false));
            await using var db = fixture.CreateContext();
            var result = await Processor(db, ports, at).ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnStatusSync, "{}", "hb-paid", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }
    }

    // L92-2: the claim entered its waiting state today by Hepsiburada's own date, so it was approved today although no
    // follow-up ran in between; one that entered it yesterday proves nothing.
    [PostgreSqlTheory]
    [InlineData("2026-12-21T21:00:00Z", true)]
    [InlineData("2026-12-21T20:59:59Z", false)]
    public async Task HepsiburadaPaidClaim_ThatBeganWaitingToday_WasApprovedToday(string markedAwaitingAt, bool counted)
    {
        var (tenant, connection, _) = await SeedReadGuardConnectionAsync("hb-paid-same-day", "HEPSIBURADA", "RETURNS");
        try
        {
            await AddReturnReadOrderAsync(tenant.Id, connection.Id, "HB-2", "{}");
            var read = DateTimeOffset.Parse("2026-12-22T07:00:00Z");
            await using (var db = fixture.CreateContext())
            {
                await Processor(db, new GoldenMarketplace(), read.AddHours(-1)).UpsertReturn(tenant.Id, connection.Id, Claim("AwaitingAction", DateTimeOffset.Parse(markedAwaitingAt)), CancellationToken.None);
                await db.SaveChangesAsync();
            }
            await using (var db = fixture.CreateContext())
            {
                await Processor(db, new GoldenMarketplace(), read).UpsertReturn(tenant.Id, connection.Id, Claim("Refunded", read.AddMinutes(-1)), CancellationToken.None);
                await db.SaveChangesAsync();
            }
            await using var check = fixture.CreateContext();
            Assert.Equal(counted ? read : null, (await check.ReturnClaims.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).DecidedAt);
        }
        finally { await DeleteReturnReadTenantAsync(tenant.Id); }
    }

    private static MarketplaceSalesService SalesAt(AppDbContext db, DateTimeOffset now) =>
        new(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), new ConfigurationBuilder().Build(), null!, null!, null!, null!, new FrozenClock(now));

    private static RemoteReturnClaim Claim(string status, DateTimeOffset modifiedAt) =>
        new("claim-paid", "HB-2", status, null, null, null, modifiedAt, [new("line-1", "HB-2-L", 1)], "{}");

    private static MarketplaceJobProcessor Processor(AppDbContext db, GoldenMarketplace ports, DateTimeOffset now) =>
        new(db, null!, null!, null!, null!, null!, null!, null!, ports, null!, null!, new ConfigurationBuilder().Build(), new FrozenClock(now));
}
