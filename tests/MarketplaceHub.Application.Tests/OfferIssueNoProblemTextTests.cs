using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The "Sorun Yok" mark keeps a fingerprint in the stored summary; the owner reads the mark in words only.
public sealed class OfferIssueNoProblemTextTests
{
    [Theory]
    [InlineData("Teklif gönderilemedi.", "Teklif gönderilemedi. Sorun Yok olarak işaretlendi.")]
    [InlineData("Teklif gönderilemedi", "Teklif gönderilemedi. Sorun Yok olarak işaretlendi.")]
    public void AMarkedIssue_IsShownWithoutTheFingerprint(string summary, string shown)
    {
        var stored = summary + OfferIssueNoProblem.Mark("v2:0123456789abcdef");
        Assert.Equal("v2:0123456789abcdef", OfferIssueNoProblem.FingerprintOf(stored));
        Assert.Equal(shown, OfferIssueNoProblem.Shown(stored));
        var issue = new OperationalIssue { Id = Guid.CreateVersion7(), DedupeKey = "k", Code = "CHANNEL_OFFER_INVALID", Summary = stored, Status = IssueStatus.Resolved };
        Assert.Equal(shown, OperationalIssueService.View(issue).Summary);
    }

    // A mark stored before 23 Dec 2026 has a middle dot before it.
    [Theory]
    [InlineData("Teklif gönderilemedi. · Sorun Yok olarak işaretlendi [değerler: v2:0123456789abcdef]")]
    [InlineData("Teklif gönderilemedi · Sorun Yok olarak işaretlendi [değerler: 0123456789abcdef]")]
    public void AnOlderMark_IsShownWithoutItsMiddleDot(string stored)
    {
        Assert.NotNull(OfferIssueNoProblem.FingerprintOf(stored));
        Assert.Equal("Teklif gönderilemedi. Sorun Yok olarak işaretlendi.", OfferIssueNoProblem.Shown(stored));
    }

    [Fact]
    public void AnUnmarkedIssue_IsShownAsItIs() => Assert.Equal("Teklif gönderilemedi.", OfferIssueNoProblem.Shown("Teklif gönderilemedi."));
}
