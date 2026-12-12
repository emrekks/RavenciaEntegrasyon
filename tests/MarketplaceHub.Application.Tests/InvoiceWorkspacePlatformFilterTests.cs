using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class InvoiceWorkspacePlatformFilterTests
{
    [Fact]
    public void SelectedHepsiburadaShowsOnlyHepsiburadaRows()
    {
        var selected = new[] { "HEPSIBURADA" };

        Assert.True(InvoiceWorkspaceReader.MatchesWorkspacePlatformFilter(selected, "HEPSIBURADA"));
        Assert.False(InvoiceWorkspaceReader.MatchesWorkspacePlatformFilter(selected, "TRENDYOL"));
    }

    [Fact]
    public void EmptyPlatformSelectionShowsEveryPlatform()
    {
        Assert.True(InvoiceWorkspaceReader.MatchesWorkspacePlatformFilter([], "HEPSIBURADA"));
        Assert.True(InvoiceWorkspaceReader.MatchesWorkspacePlatformFilter(null, "TRENDYOL"));
    }

    [Fact]
    public void PlatformSelectionIgnoresLetterCaseAndSurroundingWhitespace()
    {
        Assert.True(InvoiceWorkspaceReader.MatchesWorkspacePlatformFilter([" hepsiburada "], "HEPSIBURADA"));
    }
}
