using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The Hepsiburada listing walk's page size (22 Dec 2026): a DIFF run whose read goes through the real adapter against a
// made-up list of 237 listings. What the read stored, what it kept beside its rows, what the run planned and the request it
// queued are one trace.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    // The trace of a walk at 10 as the code before the page size (main 419137198) gave it, requests included: this test ran
    // there with the same made-up list. One change since (V8a-2, 23 Dec 2026): the different row no longer carries "Fiyat-stok
    // gönderimi yolda" for the check's own job; with that note put back the trace is the old one to the byte.
    // Another (owner, 25 Dec 2026): B-S, which the list does not hold, is written as a first miss; with the old kind put back too it is.
    // Another (owner, 28 Dec 2026): the queued request carries the first-ever prices; with the prices taken out it is the old one.
    private const string TraceAtTenBefore = "2A257FC62BE87E9114D88A71944EAC81 C8A9A84D85F94E433B1B012EB3966C75";

    private sealed record ListingPagesTrace(string Requests, string Result);

    private static List<(string HbSku, string MerchantSku, int Stock)> ListedAmong237()
    {
        // A-S as the panel holds it (0), A-M 7 where the panel holds 5, B-S not listed; the panel knows none of the others.
        var listings = HepsiburadaListingServer.Listings(235);
        listings.Insert(17, ("HBCV869700000001", $"{Model}-AS", 0));
        listings.Insert(118, ("HBCV869700000002", $"{Model}-AM", 7));
        return listings;
    }

    private async Task<ListingPagesTrace> HepsiburadaDiffTraceAsync(HepsiburadaListingServer server, bool sameAside, Func<AppDbContext, HepsiburadaAuthenticationHandler, HepsiburadaHttpClient>? client = null, Func<Seed, Task>? before = null)
    {
        var seed = await SeedAsync("HEPSIBURADA");
        var tenantId = seed.Run.Tenant.Id;
        var protection = new EphemeralDataProtectionProvider();
        await using (var db = fixture.CreateContext())
        {
            await db.PlatformConnections.Where(x => x.Id == seed.Run.Connection.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ApiVersion, "V1.0"));
            db.PlatformCredentials.Add(HepsiburadaListingServer.Credential(seed.Run.Connection, protection, Start));
            await db.SaveChangesAsync();
        }
        if (before is not null) await before(seed);
        var port = new Scripted().Port("HEPSIBURADA");
        port.Answers["products.ListCatalog"] = args =>
        {
            using var db = fixture.CreateContext();
            var authentication = HepsiburadaListingServer.Authentication(db, protection);
            var adapter = client?.Invoke(db, authentication) ?? server.ClientAtTen(authentication);
            return adapter.ListCatalogAsync(new AdapterContext(tenantId, seed.Run.Connection.Id, "pages", "pages", DateTimeOffset.UtcNow.AddMinutes(2)), (AdapterPageRequest)args[0]!, (ProductReadFilter)args[1]!, CancellationToken.None)
                .GetAwaiter().GetResult();
        };
        var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        var comparisonId = (await RunRowAsync(runId)).ReadComparisonRunId!.Value;
        // Only an hourly check's read keeps its "same" results beside its rows: the run is one while it reads.
        string? cycle;
        await using (var db = fixture.CreateContext())
        {
            cycle = await db.FullStockReconcileRuns.Where(x => x.Id == runId).Select(x => x.Cycle).SingleAsync();
            if (sameAside) await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Cycle, FullStockReconcileCycles.Hourly));
        }
        var read = await RunNextAsync(seed, port, MarketplaceJobTypes.MarketplaceComparison, "comparison");
        Assert.True(read!.Succeeded, read.ErrorSummary);
        await using (var db = fixture.CreateContext())
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Cycle, cycle));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan");

        var names = seed.Variants.ToDictionary(x => x.Value, x => x.Key);
        string Name(Guid? id) => id is { } value ? names.GetValueOrDefault(value, "?") : "-";
        var text = new StringBuilder();
        await using var check = fixture.CreateContext();
        var comparison = await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == comparisonId);
        text.AppendLine(CultureInfo.InvariantCulture, $"{comparison.Status} read={comparison.ListingsRead}/{comparison.TotalListings} shifts={comparison.ListShifts} same={comparison.Same} different={comparison.Different} unmatched={comparison.Unmatched} missing={comparison.Missing} skipped={comparison.Skipped} unreadable={comparison.Unreadable} second={comparison.SecondListing} passive={comparison.PassiveOffer} {comparison.Error}");
        foreach (var row in (await check.MarketplaceComparisonRows.AsNoTracking().Where(x => x.RunId == comparisonId).ToListAsync()).OrderBy(x => x.ExternalCode, StringComparer.Ordinal).ThenBy(x => Name(x.VariantId), StringComparer.Ordinal))
            text.AppendLine(CultureInfo.InvariantCulture, $"row {row.Outcome} {Name(row.VariantId)} {row.ExternalCode} {row.Sku} {row.Barcode} {row.ModelCode} {row.Title} {row.Field} {row.Direction} {row.PanelValue} {row.MarketplaceValue} {row.Difference} {row.Note} {row.PrimaryRank} {row.DifferingFields} {row.Cells}");
        foreach (var entry in (await MarketplaceComparisonSameLedger.EntriesAsync(check, tenantId, comparisonId, CancellationToken.None)).OrderBy(x => x.ExternalCode, StringComparer.Ordinal))
            text.AppendLine(CultureInfo.InvariantCulture, $"kept {Name(entry.VariantId)} {entry.Rank} {entry.ExternalCode} {entry.MarketplaceValue} {JsonSerializer.Serialize(entry.Cells)}");
        foreach (var link in (await check.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync()).OrderBy(x => x.ExternalId, StringComparer.Ordinal))
            text.AppendLine(CultureInfo.InvariantCulture, $"link {Name(link.VariantId)} {link.ExternalId} {link.SaleState} {link.SaleStateReason} {link.HealthStatus}");
        var run = await RunRowAsync(runId);
        text.AppendLine(CultureInfo.InvariantCulture, $"plan {run.Phase} planned={run.PlannedCount} would={run.WouldSendCount} same={run.SameCount} diff={run.DiffCount} stock={run.DiffStockCount} price={run.DiffPriceCount}");
        foreach (var line in (await LinesAsync(runId)).OrderBy(x => Name(x.VariantId), StringComparer.Ordinal))
            text.AppendLine(CultureInfo.InvariantCulture, $"line {Name(line.VariantId)} {line.ReadOutcome} {line.DiffFields} {line.PanelStockAtRead} {line.MarketStockAtRead}");
        var batch = await PendingBatchAsync(seed);
        text.AppendLine(CultureInfo.InvariantCulture, $"batch {batch.PayloadHash} {batch.PayloadJson} {string.Join(",", batch.ResendVariantIds!.Select(id => Name(id)).Order(StringComparer.Ordinal))}");
        return new(string.Join("\n", server.Requests), text.ToString().ReplaceLineEndings("\n"));
    }

    private static string Digest(ListingPagesTrace trace) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trace.Requests + "\n" + trace.Result)))[..32];

    [PostgreSqlFact]
    public async Task A_hepsiburada_walk_at_ten_asks_reads_plans_and_sends_as_before_the_page_size()
    {
        var rows = await HepsiburadaDiffTraceAsync(new(ListedAmong237()), sameAside: false);
        var aside = await HepsiburadaDiffTraceAsync(new(ListedAmong237()), sameAside: true);
        Assert.Contains("read=237/237 shifts=0", rows.Result, StringComparison.Ordinal);
        Assert.Contains("row MISSING B-S", rows.Result, StringComparison.Ordinal);
        Assert.Contains("kept A-S", aside.Result, StringComparison.Ordinal);
        Assert.Contains("A-M,B-S", rows.Result, StringComparison.Ordinal);
        Assert.Equal(24, rows.Requests.Split('\n').Length);
        Assert.Contains("line B-S MISSING_FIRST", rows.Result, StringComparison.Ordinal);
        static ListingPagesTrace OldKind(ListingPagesTrace trace) => trace with { Result = trace.Result.Replace("MISSING_FIRST", "MISSING", StringComparison.Ordinal) };
        var digest = $"{Digest(OldKind(rows))} {Digest(OldKind(aside))}";
        Assert.True(TraceAtTenBefore == digest, $"digest {digest}\n{rows.Requests}\n{rows.Result[..Math.Min(rows.Result.Length, 3000)]}\n---\n{rows.Result[^Math.Min(rows.Result.Length, 2500)..]}");
    }

    [PostgreSqlFact]
    public async Task A_hepsiburada_walk_at_the_proven_hundred_stores_plans_and_sends_the_same_in_three_requests()
    {
        foreach (var sameAside in new[] { false, true })
        {
            var atTen = await HepsiburadaDiffTraceAsync(new(ListedAmong237()), sameAside);
            var server = new HepsiburadaListingServer(ListedAmong237());
            var atHundred = await HepsiburadaDiffTraceAsync(server, sameAside, (db, authentication) => SizedClient(server, db, authentication), seed => ProveAsync(seed, 100));
            Assert.Equal(atTen.Result, atHundred.Result);
            Assert.Equal(["offset=0&limit=100", "offset=100&limit=100", "offset=200&limit=100"], server.Requests.Select(x => x.Split('?')[1]));

            // Hepsiburada caps the page at 10 although 100 was asked: every listing is still read.
            var capped = new HepsiburadaListingServer(ListedAmong237()) { Cap = 10 };
            Assert.Equal(atTen.Result, (await HepsiburadaDiffTraceAsync(capped, sameAside, (db, authentication) => SizedClient(capped, db, authentication), seed => ProveAsync(seed, 100))).Result);
            Assert.Equal(24, capped.Requests.Count);

            // It refuses 100 from the second page on: asked again at 10 from the same offset, and at 10 to the end.
            Guid connectionId = default;
            var refusing = new HepsiburadaListingServer(ListedAmong237()) { Refusal = System.Net.HttpStatusCode.UnprocessableEntity };
            refusing.Answer = (_, _) => { if (refusing.Requests.Count > 1) refusing.RefuseAbove = 10; return null; };
            Assert.Equal(atTen.Result, (await HepsiburadaDiffTraceAsync(refusing, sameAside, (db, authentication) => SizedClient(refusing, db, authentication), seed => { connectionId = seed.Run.Connection.Id; return ProveAsync(seed, 100); })).Result);
            Assert.Equal(["offset=0&limit=100", "offset=100&limit=100", "offset=100&limit=10", "offset=110&limit=10"], refusing.Requests.Take(4).Select(x => x.Split('?')[1]));
            await using var db = fixture.CreateContext();
            var remembered = HepsiburadaListingPageSizes.Parse(await db.SyncCursors.Where(x => x.ConnectionId == connectionId && x.ResourceType == HepsiburadaListingPageSizes.Resource).Select(x => x.OpaqueCursor).SingleAsync());
            Assert.Equal((10, HepsiburadaListingPageSizes.RefusedSource, "limit=100 offset=100: HTTP 422"), (remembered!.Size, remembered.Source, remembered.Note));
        }
    }

    // A walk above 10 whose distinct listings do not add up to the total is as untrusted as a list that moved: what it did
    // not see is unknown, never "Pazaryerinde Yok". At 10 the same read is judged as before.
    [PostgreSqlFact]
    public async Task A_hepsiburada_walk_above_ten_that_does_not_add_up_to_its_total_leaves_the_unseen_unknown()
    {
        foreach (var mustMatch in new[] { true, false })
        {
            var seed = await SeedAsync("HEPSIBURADA");
            var port = new Scripted().Port("HEPSIBURADA");
            port.Answers["products.ListCatalog"] = _ => AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new([], null, false, 3) { TotalMustMatch = mustMatch });
            var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);
            await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
            await RunNextAsync(seed, port, MarketplaceJobTypes.MarketplaceComparison, "comparison");
            var comparisonId = (await RunRowAsync(runId)).ReadComparisonRunId!.Value;
            await using var db = fixture.CreateContext();
            var comparison = await db.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == comparisonId);
            Assert.Equal(mustMatch ? (1, 0, 3) : (0, 3, 0), (comparison.ListShifts, comparison.Missing!.Value, comparison.Unreadable));
        }
    }

    [PostgreSqlFact]
    public async Task The_page_size_changes_only_with_a_fresh_walk()
    {
        var (seed, protection) = await HepsiburadaConnectionAsync();
        var server = new HepsiburadaListingServer(ListedAmong237());
        await using var db = fixture.CreateContext();
        var client = SizedClient(server, db, HepsiburadaListingServer.Authentication(db, protection));
        async Task<string?> ReadAsync(string? cursor) =>
            (await client.ListCatalogAsync(new AdapterContext(seed.Run.Tenant.Id, seed.Run.Connection.Id, "pages", "pages", DateTimeOffset.UtcNow.AddMinutes(2)), new(cursor, 250), new(null), CancellationToken.None)).Value!.NextCursor;

        var running = await ReadAsync(null);
        await ProveAsync(seed, 100);
        Assert.Equal("20", await ReadAsync(running));
        var fresh = await ReadAsync(null);
        Assert.Equal("100:100", fresh);
        await ProveAsync(seed, 10);
        Assert.Equal("200:100", await ReadAsync(fresh));
        Assert.Equal("10", await ReadAsync(null));
        Assert.Equal(["offset=0&limit=10", "offset=10&limit=10", "offset=0&limit=100", "offset=100&limit=100", "offset=0&limit=10"], server.Requests.Select(x => x.Split('?')[1]));
    }

    // The read-only probe: GET reads only, and of the panel's tables only the connection's page size row is written.
    [PostgreSqlFact]
    public async Task The_listing_page_probe_only_reads_and_records_the_largest_page_that_gave_the_same_listings()
    {
        var (seed, protection) = await HepsiburadaConnectionAsync();
        async Task<(HepsiburadaListingPageProbeResult Result, HepsiburadaListingServer Server)> ProbeAsync(HepsiburadaListingServer server)
        {
            var statements = new HepsiburadaPageStatements();
            await using var db = fixture.CreateContextWith(statements);
            var authentication = HepsiburadaListingServer.Authentication(db, protection);
            var probe = new HepsiburadaListingPageProbe(SizedClient(server, db, authentication), authentication, new(db, TimeProvider.System), HepsiburadaListingServer.Settings, TimeProvider.System,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<HepsiburadaListingPageProbe>.Instance);
            var result = await probe.RunAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, CancellationToken.None);
            Assert.All(server.Methods, method => Assert.Equal("GET", method));
            Assert.All(statements.Commands.Where(sql => !sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)), sql => Assert.Matches("^(INSERT INTO|UPDATE) integration\\.sync_cursors ", sql.TrimStart()));
            Assert.DoesNotContain(statements.Commands, sql => sql.Contains("DELETE", StringComparison.Ordinal));
            return (result!, server);
        }

        async Task<int> SizeAsync()
        {
            await using var db = fixture.CreateContext();
            return await new HepsiburadaListingPageSizes(db, TimeProvider.System).SizeAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, CancellationToken.None);
        }

        var (proven, all) = await ProbeAsync(new(ListedAmong237()));
        Assert.Equal((HepsiburadaListingPageProbe.Proven, 10, 100), (proven.Verdict, proven.PageSizeBefore, proven.PageSize));
        Assert.Equal([(10, "ACCEPTED", 10, 10, 237, 100), (50, "ACCEPTED", 2, 50, 237, 100), (100, "ACCEPTED", 1, 100, 237, 100)],
            proven.Attempts.Select(x => (x.Size, x.Outcome, x.Requests, x.EchoedLimit!.Value, x.Total!.Value, x.Received)));
        Assert.Equal(13, all.Requests.Count);
        Assert.Equal(100, await SizeAsync());

        // No answer about a size leaves what was proven before.
        var (unclear, _) = await ProbeAsync(new(ListedAmong237()) { Answer = (_, _) => HepsiburadaListingServer.Json("{}", System.Net.HttpStatusCode.ServiceUnavailable) });
        Assert.Equal((HepsiburadaListingPageProbe.Unclear, 100), (unclear.Verdict, unclear.PageSize));
        Assert.Equal(100, await SizeAsync());

        var (capped, _) = await ProbeAsync(new(ListedAmong237()) { Cap = 50 });
        Assert.Equal(["ACCEPTED", "ACCEPTED", "CAPPED"], capped.Attempts.Select(x => x.Outcome));
        Assert.Equal((HepsiburadaListingPageProbe.Proven, 50), (capped.Verdict, capped.PageSize));

        var (refused, _) = await ProbeAsync(new(ListedAmong237()) { RefuseAbove = 10 });
        Assert.Equal(["ACCEPTED", "REFUSED", "REFUSED"], refused.Attempts.Select(x => x.Outcome));
        Assert.Equal((HepsiburadaListingPageProbe.StaysAtTen, 10, 400), (refused.Verdict, refused.PageSize, refused.Attempts[2].HttpStatus!.Value));
        Assert.Equal(10, await SizeAsync());

        // The larger pages come in another order: the size is not taken.
        var reordered = new HepsiburadaListingServer(ListedAmong237());
        var other = ListedAmong237();
        (other[3], other[4]) = (other[4], other[3]);
        var otherServer = new HepsiburadaListingServer(other);
        reordered.Answer = (offset, limit) => limit > 10 ? HepsiburadaListingServer.Json(otherServer.Page(offset, limit)) : null;
        var (different, _) = await ProbeAsync(reordered);
        Assert.Equal(["ACCEPTED", "DIFFERENT", "DIFFERENT"], different.Attempts.Select(x => x.Outcome));
        Assert.Equal(10, await SizeAsync());

        // The rest of the panel's rows are as they were.
        await using var check = fixture.CreateContext();
        var stored = await check.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == seed.Run.Connection.Id);
        Assert.Equal((seed.Run.Connection.Status, (string?)null, (DateTimeOffset?)null), (stored.Status, stored.LastErrorCode, stored.LastTestedAt));
        Assert.False(await check.IntegrationJobs.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id));
    }

    private async Task<(Seed Seed, IDataProtectionProvider Protection)> HepsiburadaConnectionAsync()
    {
        var seed = await SeedAsync("HEPSIBURADA");
        var protection = new EphemeralDataProtectionProvider();
        await using var db = fixture.CreateContext();
        await db.PlatformConnections.Where(x => x.Id == seed.Run.Connection.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ApiVersion, "V1.0"));
        db.PlatformCredentials.Add(HepsiburadaListingServer.Credential(seed.Run.Connection, protection, Start));
        await db.SaveChangesAsync();
        return (seed, protection);
    }

    private async Task ProveAsync(Seed seed, int size)
    {
        await using var db = fixture.CreateContext();
        await new HepsiburadaListingPageSizes(db, TimeProvider.System).SaveAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, size, HepsiburadaListingPageSizes.ProbeSource, null, CancellationToken.None);
    }

    private static HepsiburadaHttpClient SizedClient(HepsiburadaListingServer server, AppDbContext db, HepsiburadaAuthenticationHandler authentication) =>
        new(server.Factory(), authentication, HepsiburadaListingServer.Settings, TimeProvider.System, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<HepsiburadaHttpClient>.Instance, new HepsiburadaListingPageSizes(db, TimeProvider.System));

    private sealed class HepsiburadaPageStatements : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
