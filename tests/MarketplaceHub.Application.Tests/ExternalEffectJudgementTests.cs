using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The check of an unclear answer calls an action "not applied" only when the read shows the state it would have changed.
public sealed class ExternalEffectJudgementTests
{
    private static RemotePackage Read(string rawStatus = "Created", string? cargo = "ARAS") =>
        new("P1", null, rawStatus, DateTimeOffset.UnixEpoch, cargo, null, []);

    [Theory]
    [InlineData(ShipmentPackageStatus.Processing, true, "Picking", EffectVerdict.Applied)]
    [InlineData(ShipmentPackageStatus.New, true, "Created", EffectVerdict.NotApplied)]
    // The order came without the package, or the package without a status: nothing was seen of the action.
    [InlineData(ShipmentPackageStatus.New, false, "", EffectVerdict.Unknown)]
    [InlineData(ShipmentPackageStatus.New, true, "", EffectVerdict.Unknown)]
    [InlineData(ShipmentPackageStatus.OnHold, true, "OnHold", EffectVerdict.Unknown)]
    [InlineData(ShipmentPackageStatus.ManualReview, true, "BrandNewWord", EffectVerdict.Unknown)]
    public void A_picking_is_judged_by_the_package_the_read_brought(ShipmentPackageStatus stored, bool inRead, string rawStatus, EffectVerdict expected) =>
        Assert.Equal(expected, ExternalEffectJudgement.Package("PICKING", null, inRead ? Read(rawStatus) : null, stored, "ARAS"));

    [Fact]
    public void A_carrier_change_is_not_applied_only_when_the_read_names_another_carrier()
    {
        Assert.Equal(EffectVerdict.Applied, ExternalEffectJudgement.Package("CHANGE_CARGO_PROVIDER", "YURTICI", Read(cargo: "yurtici"), ShipmentPackageStatus.New, "yurtici"));
        Assert.Equal(EffectVerdict.NotApplied, ExternalEffectJudgement.Package("CHANGE_CARGO_PROVIDER", "YURTICI", Read(), ShipmentPackageStatus.New, "ARAS"));
        Assert.Equal(EffectVerdict.Unknown, ExternalEffectJudgement.Package("CHANGE_CARGO_PROVIDER", "YURTICI", Read(cargo: null), ShipmentPackageStatus.New, "ARAS"));
        Assert.Equal(EffectVerdict.Unknown, ExternalEffectJudgement.Package("CHANGE_CARGO_PROVIDER", "YURTICI", null, ShipmentPackageStatus.New, "ARAS"));
    }

    [Theory]
    [InlineData("WaitingInAction", EffectVerdict.NotApplied)]
    [InlineData("WaitingFraudCheck", EffectVerdict.Unknown)]
    [InlineData("InAnalysis", EffectVerdict.Unknown)]
    [InlineData("Accepted", EffectVerdict.Applied)]
    public void A_return_the_marketplace_still_looks_at_says_nothing_of_the_decision(string rawStatus, EffectVerdict expected)
    {
        Assert.Equal(expected, ExternalEffectJudgement.ReturnLines([rawStatus]));
        Assert.Equal(expected, ExternalEffectJudgement.ReturnClaim(MarketplaceReturnStatus.Canonicalize(rawStatus), rawStatus));
    }
}
