using System.Text.Json;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The Hepsiburada product update by the fields "Platformlarda Güncelle" picks (owner, 12 Dec 2026: a narrow request for
// pictures alone). Every pick but Görseller alone builds today's whole ticket-api package; this golden pins it per pick
// so the narrow request can never change it.
public sealed partial class ModelComposerGoldenPostgreSqlTests
{
    internal static readonly string[][] HepsiburadaFullPackagePicks =
    [
        ["IMAGES", "DESCRIPTION"],
        ["IMAGES", "TITLE"],
        ["IMAGES", "DELIVERY"],
        ["TITLE"],
        ["DESCRIPTION", "ATTRIBUTES", "WARRANTY", "DESI", "VAT_RATE"]
    ];

    [PostgreSqlFact]
    public async Task HepsiburadaUpdateBuildsTheWholePackageForEveryPickButPicturesAlone()
    {
        var seeded = await SeedAsync(fixture, "same");
        var payloads = await HepsiburadaUpdatePayloadsAsync(fixture, seeded, [null, .. HepsiburadaFullPackagePicks]);
        Assert.All(payloads, payload => Assert.Contains("\"Succeeded\":true", payload, StringComparison.Ordinal));
        ContractFixture.MatchesGolden("Catalog/hepsiburada-update-full-package.golden.json", Normalize(payloads, seeded));
    }

    internal static async Task<List<string>> HepsiburadaUpdatePayloadsAsync(PostgreSqlTenantIsolationFixture fixture, Seeded seeded, IReadOnlyList<string[]?> picks)
    {
        await using var db = fixture.CreateContext();
        var configuration = new ConfigurationBuilder().Build();
        var connection = seeded.Connections.Single(x => x.PlatformCode == "HEPSIBURADA");
        var payloads = new List<string>();
        foreach (var pick in picks)
            foreach (var (card, index) in seeded.Cards.Select((card, index) => (card, index)))
            {
                var sections = MarketplaceHub.Application.ProductUpdateFields.Sections(pick);
                Assert.True(sections.Succeeded);
                var result = await new HepsiburadaProductUpdateComposer(db, configuration).BuildAsync(seeded.Tenant.Id, card.Id, connection.Id, CancellationToken.None, sections.Value);
                payloads.Add($"HEPSIBURADA card{index} update [{(pick is null ? "all" : string.Join(",", pick))}]: {JsonSerializer.Serialize(result)}");
            }
        return payloads;
    }
}
