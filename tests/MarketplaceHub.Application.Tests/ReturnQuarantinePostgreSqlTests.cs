using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// İade karantinası (scan 4 Dec 2026, B8): one unreadable return claim no longer stops the return read. It is written to
// sales.return_quarantine (claim number and code only), the read takes the other claims and moves its cursor, and a later
// read that takes the claim resolves its row.
public sealed partial class PostgreSqlTenantIsolationTests
{
    [PostgreSqlFact]
    public async Task ReturnRead_QuarantinesAnUnreadableClaim_MovesOn_AndResolvesItWhenALaterReadTakesIt()
    {
        var (tenant, connection, watermark) = await SeedReadGuardConnectionAsync("b8-return-quarantine", "N11", "RETURNS");
        // C-1's own record breaks its storing (its raw claim is no JSON and it carries no lines); C-2 is a closed claim the
        // read takes and keeps out as usual; C-3 is a row the adapter could not read and names; "offset:5" names no claim; C-4 has no order number (a skip, never quarantined).
        var port = new QuarantineReturnPort(
            [Claim("C-1", "{"), Claim("C-2", "{}")],
            [new AdapterPageIssue(ReturnQuarantinePolicy.ClaimContractInvalid, "C-3", "okunamadı"), new AdapterPageIssue("N11_RETURN_INVALID", "offset:5", "kimliksiz"),
                new AdapterPageIssue(ReturnQuarantinePolicy.ClaimWithoutOrder, "C-4", "sipariş numarası yok")]);
        try
        {
            var first = await RunReadGuardJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, returns: port);

            Assert.True(first.Succeeded, first.ErrorSummary);
            await using (var check = fixture.CreateContext())
            {
                var cursor = await check.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ResourceType == "RETURNS");
                Assert.True(cursor.LastModifiedWatermark > watermark);
                var rows = await check.ReturnQuarantine.AsNoTracking().Where(x => x.TenantId == tenant.Id).OrderBy(x => x.ExternalClaimId).ToListAsync();
                Assert.Equal(["C-1", "C-3"], rows.Select(x => x.ExternalClaimId));
                Assert.All(rows, row => Assert.Equal(ReturnQuarantinePolicy.Waiting, row.Status));
                Assert.All(rows, row => Assert.Equal(1, row.AttemptCount));
                Assert.All(rows, row => Assert.Equal("N11", row.PlatformCode));
                Assert.Equal(ReturnQuarantinePolicy.ClaimIngestInvalid, rows[0].ReasonCode);
                Assert.Equal(ReturnQuarantinePolicy.ClaimContractInvalid, rows[1].ReasonCode);
                Assert.Equal(new ReturnQuarantineCountView(2, 2), await ReturnQuarantineActions.CountAsync(check, tenant.Id, CancellationToken.None));
            }

            // The next read finds C-1 readable: its row resolves; C-3, not read again, waits.
            port.Next([Claim("C-1", "{}")], []);
            var second = await RunReadGuardJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, """{"forceFull":true}""", returns: port);

            Assert.True(second.Succeeded, second.ErrorSummary);
            await using (var check = fixture.CreateContext())
            {
                var rows = await check.ReturnQuarantine.AsNoTracking().Where(x => x.TenantId == tenant.Id).OrderBy(x => x.ExternalClaimId).ToListAsync();
                Assert.Equal(ReturnQuarantinePolicy.Resolved, rows[0].Status);
                Assert.NotNull(rows[0].ResolvedAt);
                Assert.Equal(ReturnQuarantinePolicy.Waiting, rows[1].Status);
                var page = await ReturnQuarantineActions.ListAsync(check, tenant.Id, fixture.Now, includeResolved: false, CancellationToken.None);
                Assert.Equal(["C-3"], page.Items.Select(x => x.ExternalClaimId));
                Assert.Equal(1, page.UnseenCount);
            }

            // C-1 unreadable again: the resolved row opens again with a fresh count.
            port.Next([Claim("C-1", "{")], []);
            await RunReadGuardJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, """{"forceFull":true}""", returns: port);
            await using (var check = fixture.CreateContext())
            {
                var reopened = await check.ReturnQuarantine.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ExternalClaimId == "C-1");
                Assert.Equal(ReturnQuarantinePolicy.Waiting, reopened.Status);
                Assert.Equal(1, reopened.AttemptCount);
                Assert.Null(reopened.ResolvedAt);
            }
        }
        finally
        {
            await using (var cleanup = fixture.CreateContext())
                await cleanup.ReturnQuarantine.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteReadGuardTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ReturnQuarantine_SeenTakesARowOffTheProblemCount()
    {
        var (tenant, connection, _) = await SeedReadGuardConnectionAsync("b8-return-seen", "N11", "RETURNS");
        try
        {
            await using (var db = fixture.CreateContext())
            {
                await ReturnQuarantine.NoteAsync(db, tenant.Id, connection.Id, "N11", "S-1", ReturnQuarantinePolicy.ClaimContractInvalid, CancellationToken.None);
                await ReturnQuarantine.NoteAsync(db, tenant.Id, connection.Id, "N11", "S-1", ReturnQuarantinePolicy.ClaimContractInvalid, CancellationToken.None);
            }
            await using (var db = fixture.CreateContext())
            {
                var row = await db.ReturnQuarantine.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
                Assert.Equal(2, row.AttemptCount);
                var marked = await ReturnQuarantineActions.MarkSeenAsync(db, tenant.Id, Guid.CreateVersion7(), new([row.Id]), fixture.Now, "b8-seen", CancellationToken.None);
                Assert.Equal(1, marked.Value!.Marked);
                Assert.Equal(new ReturnQuarantineCountView(1, 0), await ReturnQuarantineActions.CountAsync(db, tenant.Id, CancellationToken.None));
                var invalid = await ReturnQuarantineActions.MarkSeenAsync(db, tenant.Id, Guid.CreateVersion7(), new([]), fixture.Now, "b8-seen", CancellationToken.None);
                Assert.False(invalid.Succeeded);
            }
        }
        finally
        {
            await using (var cleanup = fixture.CreateContext())
            {
                await cleanup.ReturnQuarantine.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
                await cleanup.AuditLogs.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            }
            await DeleteReadGuardTenantAsync(tenant.Id);
        }
    }

    private static RemoteReturnClaim Claim(string id, string rawJson) => new(id, $"order-{id}", "Cancelled", null, null, null, null, [], rawJson);

    // One page of claims and issues per read; Next sets the following read's page.
    private sealed class QuarantineReturnPort(IReadOnlyList<RemoteReturnClaim> claims, IReadOnlyList<AdapterPageIssue> issues) : IReturnPort
    {
        private IReadOnlyList<RemoteReturnClaim> claims = claims;
        private IReadOnlyList<AdapterPageIssue> issues = issues;

        public void Next(IReadOnlyList<RemoteReturnClaim> nextClaims, IReadOnlyList<AdapterPageIssue> nextIssues) => (claims, issues) = (nextClaims, nextIssues);

        public Task<AdapterResult<AdapterPageResult<RemoteReturnClaim>>> PollAsync(AdapterContext context, ReturnPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<AdapterPageResult<RemoteReturnClaim>>.Success(new AdapterPageResult<RemoteReturnClaim>(claims, null, false, Issues: issues)));

        public Task<AdapterResult<ReturnActionResult>> ExecuteAsync(AdapterContext context, ReturnActionCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        // Claims read by their number (the quarantine's re-read); any other number is a read the marketplace does not offer.
        public Dictionary<string, RemoteReturnClaim> ByNumber { get; } = new(StringComparer.Ordinal);
        public List<string> ReadByNumber { get; } = [];

        public Task<AdapterResult<RemoteReturnClaim>> GetAsync(AdapterContext context, string externalReturnId, CancellationToken cancellationToken)
        {
            ReadByNumber.Add(externalReturnId);
            return ByNumber.TryGetValue(externalReturnId, out var claim)
                ? Task.FromResult(AdapterResult<RemoteReturnClaim>.Success(claim))
                : throw new NotSupportedException();
        }
        public Task<AdapterResult<IReadOnlyList<ReturnIssueReason>>> IssueReasonsAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
