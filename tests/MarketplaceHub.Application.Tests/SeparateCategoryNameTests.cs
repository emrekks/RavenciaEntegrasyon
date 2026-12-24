using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L12-N: the name an import gives a panel category of its own carries no middle dot.
public sealed class SeparateCategoryNameTests
{
    [Theory]
    [InlineData(0, "Bluz (Hepsiburada)")]
    [InlineData(1, "Bluz (Hepsiburada, Kadın Giyim)")]
    [InlineData(2, "Bluz (Hepsiburada, 77)")]
    public void ATakenNameGetsTheParentThenTheId(int taken, string expected)
    {
        var remote = new ReferenceItem { Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), ConnectionId = Guid.NewGuid(), SnapshotId = Guid.NewGuid(), ResourceType = "CATEGORIES", ExternalId = "77", Name = "Bluz", NormalizedName = "BLUZ", Path = "Moda > Kadın Giyim > Bluz", PayloadHash = "h" };
        var names = new[] { "Bluz (Hepsiburada)", "Bluz (Hepsiburada, Kadın Giyim)" }.Take(taken);
        var roots = names.Select(name => new Category { Id = Guid.NewGuid(), TenantId = remote.TenantId, Name = name, NormalizedName = name.ToUpperInvariant(), Path = name }).ToList();

        Assert.Equal(expected, CatalogImportService.SeparateCategoryName(roots, "Bluz", "Hepsiburada", remote));
    }
}
