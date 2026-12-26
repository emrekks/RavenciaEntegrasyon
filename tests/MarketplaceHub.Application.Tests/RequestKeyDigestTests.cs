using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The digests stored behind a request key outlive a release: an honest repeat is known by them (RequestKeyMatches). The goldens mask
// them, so their format is pinned here; the values were computed outside this code. A failing line means that every repeat of a
// request stored before the change would be refused: keep the format, or accept the older form too.
public sealed class RequestKeyDigestTests
{
    private static Guid Id(int number) => Guid.Parse($"0e7d0000-0000-7000-8000-00000000000{number}");

    [Fact]
    public void A_package_request_keeps_its_digest()
    {
        const string expected = "asked:608DEE0717CE9F1A975914B97C4DA063E2AF1833D6DBFDD8608ADA9AF6DA1DF2";
        Assert.Equal(expected, RequestKeyMatches.PackageOf(new("PKG-1", "HX", "HepsiJet", " ", 3, 1, " Depo Şişli ", "Standart", [new(Id(2), 1), new(Id(1), 2)])));
        Assert.Equal(expected, RequestKeyMatches.PackageOf(new("PKG-1", "HX", "HepsiJet", null, 3, 1, "Depo Şişli", "Standart", [new(Id(1), 2), new(Id(2), 1)])));
    }

    [Fact]
    public void A_return_decision_keeps_its_digest()
    {
        Assert.Equal("asked:2C664D527D8B322F361C41D6C4C7A23A260CC0013B1655E1F62C05AD58E40D9F",
            RequestKeyMatches.ReturnDecisionOf(new(" reject", "R-1", "Kusurlu değil ", [Id(3), Id(3)], [Id(2), Id(1)], "", true, [Id(1)], [new(Id(1), 1.50m)], new("7", "TN-1"))));
        Assert.Equal("asked:C9A07C70962E3F55C899BC359C07D58D3EFB07FC34B12CCB7A5B5E26542148EA", RequestKeyMatches.ReturnDecisionOf(new("APPROVE", null, null, null)));
    }

    [Fact]
    public void A_reconcile_start_keeps_its_digest() =>
        Assert.Equal("KEY:EBE552830FA3A0CEFA7C13BE51CAD19C", RequestKeyMatches.ReconcileStart("KEY", [Id(2), Id(1), Id(2)], "STOCK_PRICE"));

    [Fact]
    public void A_sale_status_request_keeps_its_digest() =>
        Assert.Equal(":r43578A396E39A2A7", SaleStatusService.RequestOf(["869000000011", "869000000111"]));
}
