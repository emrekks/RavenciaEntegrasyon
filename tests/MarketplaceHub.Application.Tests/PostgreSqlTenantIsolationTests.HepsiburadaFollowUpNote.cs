using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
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
        using var note = JsonDocument.Parse(ReturnReadService.HepsiburadaFollowUpNote(DateTimeOffset.UnixEpoch, ["c-1", "c-2"], seen, ["c-2"]));
        Assert.Equal(2, note.RootElement.GetProperty("open").GetArrayLength());
        Assert.Equal("c-1:Accepted", note.RootElement.GetProperty("seen").GetProperty("Accepted")[0].GetString());
        Assert.Equal("c-2", note.RootElement.GetProperty("unresolved")[0].GetString());
    }
}
