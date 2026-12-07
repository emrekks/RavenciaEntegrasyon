using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace MarketplaceHub.Application.Tests;

// The panel's one search rule on PostgreSQL (TurkishSearchText, 7 Dec 2026): the database decides what the in-memory rule
// decides for every value and term over the Turkish and ASCII letters, whatever the database locale; the customer
// snapshot pattern reads the JSON escapes the stored snapshots carry; and the list searches that use the rule (marketplace
// comparison rows, commission tariff rows) find names in any case.
[Collection("postgres-integration")]
public sealed class TurkishListSearchPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture, ITestOutputHelper output) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly string[] Pieces =
        ["İ", "I", "ı", "i", "Ş", "ş", "Ğ", "ğ", "Ü", "ü", "Ö", "ö", "Ç", "ç", "Â", "â", "Î", "î", "Û", "û", "É", "é", "i\u0307", "I\u0307", "\u0307", "a", "A", "k", "K", "z", "Z", "s", "S", "g", "G", "u", "U", "o", "O", "c", "C", "0", "7", " ", "%", "_", "\\", "-"];

    private static (List<string> Values, List<string> Terms) RandomPairs(int seed, int count)
    {
        var random = new Random(seed);
        string Random(int length) => string.Concat(Enumerable.Range(0, length).Select(_ => Pieces[random.Next(Pieces.Length)]));
        var values = new List<string>();
        var terms = new List<string>();
        for (var index = 0; index < count; index++)
        {
            var value = Random(random.Next(1, 14));
            values.Add(value);
            var start = random.Next(value.Length);
            var cut = value.Substring(start, random.Next(1, Math.Min(4, value.Length - start) + 1));
            terms.Add(random.Next(4) switch
            {
                0 => cut,
                1 => cut.ToUpper(System.Globalization.CultureInfo.GetCultureInfo("tr-TR")),
                2 => cut.ToLowerInvariant(),
                _ => Random(random.Next(1, 4))
            });
        }
        return (values, terms);
    }

    // Folded ILIKE (TurkishSearchText.FoldedSql and the EF mapping of Folded give the same SQL) equals TurkishSearchText.Contains.
    [PostgreSqlFact]
    public async Task The_folded_ilike_equals_the_in_memory_rule()
    {
        var (values, terms) = RandomPairs(20261207, 6000);
        await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"SELECT {TurkishSearchText.FoldedSql("v")} ILIKE p ESCAPE E'\\\\' FROM unnest(@values, @patterns) WITH ORDINALITY AS t(v, p, n) ORDER BY n", connection);
        command.Parameters.AddWithValue("values", values.ToArray());
        command.Parameters.AddWithValue("patterns", terms.Select(TurkishSearchText.LikePattern).ToArray());
        var hits = 0;
        var index = 0;
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
            {
                var expected = TurkishSearchText.Contains(values[index], terms[index]);
                Assert.True(expected == reader.GetBoolean(0), $"'{values[index]}' / '{terms[index]}': {expected} expected");
                if (expected) hits++;
                index++;
            }
        Assert.Equal(values.Count, index);
        Assert.True(hits > 1000, $"{hits} hits");
        output.WriteLine($"{index} pairs, {hits} hits");
    }

    // The Returns search's regular expression (ReturnSearchText.SearchPattern: the claim, order line and kept customer name
    // columns) equals the in-memory rule over the same letters, the circumflex and the combining dot above included.
    [PostgreSqlFact]
    public async Task The_returns_search_pattern_equals_the_in_memory_rule()
    {
        var (values, terms) = RandomPairs(20261209, 6000);
        var patterns = terms.Select(term => ReturnSearchText.SearchPattern(ReturnSearchText.Needle(term))).ToList();
        var kept = Enumerable.Range(0, values.Count).Where(index => patterns[index] is not null).ToList();
        await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT v ~ ('(?p)' || p) FROM unnest(@values, @patterns) WITH ORDINALITY AS t(v, p, n) ORDER BY n", connection);
        command.Parameters.AddWithValue("values", kept.Select(index => values[index]).ToArray());
        command.Parameters.AddWithValue("patterns", kept.Select(index => patterns[index]!).ToArray());
        var hits = 0;
        var at = 0;
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
            {
                var index = kept[at++];
                var expected = TurkishSearchText.Contains(values[index], terms[index]);
                Assert.True(expected == reader.GetBoolean(0), $"'{values[index]}' / '{terms[index]}': {expected} expected");
                if (expected) hits++;
            }
        Assert.Equal(kept.Count, at);
        Assert.True(hits > 1000, $"{hits} hits");
        output.WriteLine($"{at} pairs, {hits} hits");
    }

    // The customer snapshot pattern on PostgreSQL, sent as the provider sends Regex.IsMatch, over snapshots written by
    // System.Text.Json's default writer (every non-ASCII letter escaped, as live) and unescaped: a match exactly when the
    // in-memory rule finds the term in the name.
    [PostgreSqlFact]
    public async Task The_customer_snapshot_pattern_reads_escaped_snapshots_like_the_in_memory_rule()
    {
        var (names, terms) = RandomPairs(20261208, 3000);
        var relaxed = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var snapshots = names.Select((name, index) => index % 2 == 0 ? JsonSerializer.Serialize(new { customerFirstName = name }) : JsonSerializer.Serialize(new { customerFirstName = name }, relaxed)).ToList();
        var patterns = terms.Select(term => MarketplaceSalesService.CustomerSnapshotSearchPattern(term)).ToList();
        var kept = Enumerable.Range(0, names.Count).Where(index => patterns[index] is not null).ToList();
        await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT v ~ ('(?p)' || p) FROM unnest(@values, @patterns) WITH ORDINALITY AS t(v, p, n) ORDER BY n", connection);
        command.Parameters.AddWithValue("values", kept.Select(index => snapshots[index]).ToArray());
        command.Parameters.AddWithValue("patterns", kept.Select(index => patterns[index]!).ToArray());
        var hits = 0;
        var at = 0;
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
            {
                var index = kept[at++];
                var expected = TurkishSearchText.Contains(names[index], terms[index].Trim());
                Assert.True(expected == reader.GetBoolean(0), $"'{names[index]}' / '{terms[index]}' in {snapshots[index]}: {expected} expected");
                if (expected) hits++;
            }
        Assert.Equal(kept.Count, at);
        Assert.True(hits > 500, $"{hits} hits");
        output.WriteLine($"{at} snapshots, {hits} hits");
    }

    // The marketplace comparison rows and the commission tariff rows find a product name in any case and i letter.
    [PostgreSqlFact]
    public async Task Comparison_and_commission_rows_find_names_the_Turkish_way()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"tr-srch-{Guid.NewGuid():N}"[..20], DisplayName = "tr-srch", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Trendyol", ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V2" };
        var run = new MarketplaceComparisonRun { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, BatchId = Guid.CreateVersion7(), Scope = "ALL", Fields = "STOCK", Status = "COMPLETED", CreatedAt = now };
        var tariff = new CommissionTariff { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, PlatformCode = "TRENDYOL", PeriodStart = now, PeriodEnd = now.AddDays(3), PeriodText = "3 gün", FileName = "t.xlsx", FileHash = Guid.NewGuid().ToString("N"), UploadedAt = now, RowCount = 2 };
        string[] titles = ["IŞIKLI ÇİÇEK ELBİSE", "Gömlek Şık"];
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            seed.MarketplaceComparisonRuns.Add(run);
            seed.CommissionTariffs.Add(tariff);
            for (var i = 0; i < titles.Length; i++)
            {
                seed.MarketplaceComparisonRows.Add(new MarketplaceComparisonRow { Id = Guid.CreateVersion7(), TenantId = tenant.Id, RunId = run.Id, Outcome = MarketplaceComparisonOutcomes.Different, Field = "STOCK", Sku = $"TR-{i}", Barcode = $"8680{i}", Title = titles[i] });
                seed.CommissionTariffRows.Add(new CommissionTariffRow { Id = Guid.CreateVersion7(), TenantId = tenant.Id, TariffId = tariff.Id, Barcode = $"8680{i}", SellerSku = $"TR-{i}", ModelCode = $"TRM-{i}", ProductName = titles[i] });
            }
            await seed.SaveChangesAsync();
        }
        try
        {
            await using var db = fixture.CreateContext();
            var comparison = new MarketplaceComparisonService(db, TimeProvider.System);
            var commission = new CommissionTariffService(db, TimeProvider.System);
            foreach (var (term, expected) in new[] { ("ışıklı çiçek", 0), ("işikli", 0), ("Işıklı Çiçek Elbise", 0), ("ELBİSE", 0), ("elbise", 0), ("ıŞıKlI", 0), ("gömlek şık", 1), ("GÖMLEK ŞIK", 1), ("gomlek", -1) })
            {
                var rows = (await comparison.RowsAsync(tenant.Id, run.Id, new MarketplaceComparisonRowQuery(Search: term), 1, 50, CancellationToken.None)).Value!;
                var tariffRows = (await commission.RowsAsync(tenant.Id, connection.Id, tariff.Id, term, 0, 50, new CommissionTariffRowFilter(null, null), CancellationToken.None)).Value!;
                var byName = (await commission.RowsAsync(tenant.Id, connection.Id, tariff.Id, null, 0, 50, new CommissionTariffRowFilter(null, null, Name: term), CancellationToken.None)).Value!;
                var wanted = expected < 0 ? Array.Empty<string>() : [$"TR-{expected}"];
                Assert.True(wanted.SequenceEqual(rows.Items.Select(x => x.Sku!)), $"comparison '{term}': {string.Join(",", rows.Items.Select(x => x.Sku))}");
                Assert.True(wanted.SequenceEqual(tariffRows.Items.Select(x => x.SellerSku!)), $"tariff '{term}': {string.Join(",", tariffRows.Items.Select(x => x.SellerSku))}");
                Assert.True(wanted.SequenceEqual(byName.Items.Select(x => x.SellerSku!)), $"tariff name '{term}': {string.Join(",", byName.Items.Select(x => x.SellerSku))}");
            }
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.CommissionTariffRows.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.CommissionTariffs.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.MarketplaceComparisonRows.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.MarketplaceComparisonRuns.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.PlatformConnections.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }
}
