using System.Globalization;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ProductTagNameKeyExact on PostgreSQL, through EF's own migrator (owner, 16 Dec 2026: "Şal" and "Sal" are separate tags). Up
// gives every tag stored with the catalogue key the tags' own key, exactly the one ProductTagNamePolicy.Key computes, without
// touching its name or UpdatedAt and without ever breaking the unique index: tags unique by the old key get different new keys,
// and a row another writer keyed differently (two rows that would share a new key, a new key another row holds now) is left as
// it is instead of failing the deploy. The SQL key and the C# key agree on every Latin, Greek and Cyrillic character.
[Collection("postgres-integration")]
public sealed class ProductTagNameKeyExactPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Previous = "20261214225637_AddProductTags";

    private Tenant NewTenant() => new() { Id = Guid.CreateVersion7(), Code = $"tag-key-{Guid.NewGuid():N}"[..30], DisplayName = "tag key", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };

    private ProductTag Tag(Guid tenantId, string name, string key) => new() { Id = Guid.CreateVersion7(), TenantId = tenantId, Name = name, NameKey = key, CreatedAt = fixture.Now, UpdatedAt = fixture.Now };

    private async Task MigrateAsync(string? target)
    {
        if (target is not null) await MigrationWayBack.FillUnknownOfferVatAsync(fixture);
        await using var db = fixture.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync(target);
    }

    private async Task<Dictionary<string, ProductTag>> TagsAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return await db.Set<ProductTag>().AsNoTracking().Where(tag => tag.TenantId == tenantId).ToDictionaryAsync(tag => tag.Name, StringComparer.Ordinal);
    }

    [PostgreSqlFact]
    public async Task Up_ThroughTheMigrator_GivesEveryStoredTagItsOwnKey_AndNeverBreaksTheUniqueIndex()
    {
        // Names as the release of 15 Dec stored them: trimmed, single spaces, any normalisation form, unique by the catalogue key.
        string[] names =
        [
            "Şal", "Kış Sezonu", "40+", "İnce Kumaş", "IŞIK", "ıslak mendil", "Penye-Bluz", "Yaz/Kış (2026)", "İndirim %20", "Çağla Yeşili & Şık",
            "Café", "Straße", "οδος", "Ёлка", "S\u0327apka", "I\u0307pek", "i\u0307plik", "MINI", "midi", "ß", new string('ş', 40), "Bluz \uD83D\uDD25"
        ];
        var oldKeys = names.ToDictionary(name => name, name => CatalogKeyNormalizer.Key(name), StringComparer.Ordinal);
        Assert.Equal(names.Length, oldKeys.Values.Distinct(StringComparer.Ordinal).Count());
        var (first, second, odd) = (NewTenant(), NewTenant(), NewTenant());
        var tenants = new[] { first.Id, second.Id, odd.Id };
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.AddRange(first, second, odd);
            db.Set<ProductTag>().AddRange(names.Select(name => Tag(first.Id, name, oldKeys[name])));
            // Another tenant holds the same name; its key is its own.
            db.Set<ProductTag>().Add(Tag(second.Id, "Şal", oldKeys["Şal"]));
            // Rows the old key could not have produced (another writer): two that would share the new key ŞAL, and one whose
            // new key BLUZ another row holds at the moment.
            db.Set<ProductTag>().AddRange(Tag(odd.Id, "Şal", "ODD-1"), Tag(odd.Id, "şal", "ODD-2"), Tag(odd.Id, "Bluz", "ODD-3"), Tag(odd.Id, "Etek", "BLUZ"));
            await db.SaveChangesAsync();
        }
        try
        {
            // The schema is the same before and after (data only): going back needs no change of the rows above.
            var before = await TagsAsync(first.Id);
            await MigrateAsync(Previous);
            await MigrateAsync(null);

            var stored = await TagsAsync(first.Id);
            Assert.Equal(names.Length, stored.Count);
            Assert.All(names, name =>
            {
                Assert.Equal(ProductTagNamePolicy.Key(name), stored[name].NameKey);
                Assert.Equal(before[name].UpdatedAt, stored[name].UpdatedAt);
            });
            Assert.Equal("ŞAL", stored["Şal"].NameKey);
            Assert.Equal("40+", stored["40+"].NameKey);
            Assert.Equal("IŞIK", stored["IŞIK"].NameKey);
            Assert.Equal("ISLAK MENDİL", stored["ıslak mendil"].NameKey);
            Assert.Equal("MINI", stored["MINI"].NameKey);
            Assert.Equal("MİDİ", stored["midi"].NameKey);
            Assert.Equal("\u015EAPKA", stored["S\u0327apka"].NameKey);
            Assert.Equal("İPEK", stored["I\u0307pek"].NameKey);
            Assert.Equal("İPLİK", stored["i\u0307plik"].NameKey);
            Assert.Equal("ŞAL", (await TagsAsync(second.Id))["Şal"].NameKey);

            // The rows that could collide were left alone, the one beside them was rekeyed, and nothing failed.
            var left = await TagsAsync(odd.Id);
            Assert.Equal(("ODD-1", "ODD-2", "ODD-3", "ETEK"), (left["Şal"].NameKey, left["şal"].NameKey, left["Bluz"].NameKey, left["Etek"].NameKey));

            // A second run changes nothing of what was keyed and takes the row that had to wait (BLUZ is free now).
            await using (var db = fixture.CreateContext())
                await db.Database.ExecuteSqlRawAsync(ProductTagNameKeyExact.Rekey);
            Assert.All(await TagsAsync(first.Id), pair => Assert.Equal(ProductTagNamePolicy.Key(pair.Key), pair.Value.NameKey));
            left = await TagsAsync(odd.Id);
            Assert.Equal(("ODD-1", "ODD-2", "BLUZ", "ETEK"), (left["Şal"].NameKey, left["şal"].NameKey, left["Bluz"].NameKey, left["Etek"].NameKey));

            // Down writes nothing: the keys stay.
            await MigrateAsync(Previous);
            Assert.Equal("ŞAL", (await TagsAsync(first.Id))["Şal"].NameKey);
        }
        finally
        {
            await MigrateAsync(null);
            await using var db = fixture.CreateContext();
            await db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM catalog.product_tags WHERE "TenantId" = ANY({tenants}); DELETE FROM iam.tenants WHERE "Id" = ANY({tenants});""");
        }
    }

    // The migration's key and the service's key are two programs (SQL and C#); a name keyed by one must be found by the other.
    // Every assigned, visible character of Basic Latin to Latin Extended-B, Greek and Cyrillic, alone and after "i", plus the
    // names of the test above. One known exception, below.
    [PostgreSqlFact]
    public async Task TheSqlKey_IsTheServiceKey_ForEveryLatinGreekAndCyrillicCharacter()
    {
        var names = new List<string> { "Şal", "ŞAL", "şal", "Sal", "Kış", "KIŞ", "kiş", "40+", "40", "i\u0307nce", "I\u0307nce", "İnce", "ınce", "S\u0327al", "cafe\u0301", "Penye Bluz", "ΟΔΟΣ", "οδος", "Bluz \uD83D\uDD25" };
        foreach (var (from, to) in new[] { (0x21, 0x24F), (0x370, 0x3FF), (0x400, 0x52F) })
            for (var code = from; code <= to; code++)
            {
                var ch = (char)code;
                if (char.GetUnicodeCategory(ch) is UnicodeCategory.OtherNotAssigned or UnicodeCategory.Control or UnicodeCategory.Format || char.IsWhiteSpace(ch)) continue;
                // U+019B got an upper case in Unicode 16 (U+A7DC): PostgreSQL 18 knows it, an older ICU under .NET does not. The two
                // keys may differ there until the runtime catches up; the service finds a tag by its name, never by the stored
                // key alone (ProductTagService.HolderAsync), so such a tag is still one tag.
                if (code == 0x19B) continue;
                names.Add($"a{ch}b");
                names.Add($"i{ch}");
            }
        await using var db = fixture.CreateContext();
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"""SELECT t."Name", {ProductTagNameKeyExact.NewKey} FROM unnest(@names) AS t("Name")""", connection);
        command.Parameters.AddWithValue("names", names.ToArray());
        var differences = new List<string>();
        var read = 0;
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
            {
                read++;
                var (name, sql) = (reader.GetString(0), reader.GetString(1));
                var service = ProductTagNamePolicy.Key(name);
                if (!string.Equals(sql, service, StringComparison.Ordinal))
                    differences.Add($"{string.Join(' ', name.Select(ch => $"U+{(int)ch:X4}"))}: sql {string.Join(' ', sql.Select(ch => $"U+{(int)ch:X4}"))}, service {string.Join(' ', service.Select(ch => $"U+{(int)ch:X4}"))}");
            }
        Assert.Equal(names.Count, read);
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences.Take(40)));
    }
}
