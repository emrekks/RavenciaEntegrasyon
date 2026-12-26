using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class InvoiceWorkspaceActionPolicyTests
{
    [Theory]
    [InlineData("REMOTE_PACKAGE_NOT_FOUND", false)]
    [InlineData("TIMEOUT", true)]
    [InlineData(null, true)]
    public void HistoricalPackageNotFoundIsNotShownAsAnActionableWorkspaceError(string? code, bool expected)
    {
        Assert.Equal(expected, InvoiceWorkspaceReadIssuePolicy.ShouldDisplay(code));
    }

    [Fact]
    public void UnknownMarketplaceStateAllowsReadCheckOnly()
    {
        var actions = InvoiceWorkspaceActionPolicy.Resolve(
            MarketplaceInvoiceStatus.Unknown, false, null, false, false, false);

        Assert.Equal(["CHECK_PLATFORM"], actions);
    }

    [Fact]
    public void ExistingMarketplaceInvoiceBlocksDeliveryUntilReviewed()
    {
        var actions = InvoiceWorkspaceActionPolicy.Resolve(
            MarketplaceInvoiceStatus.Invoiced, false, null, false, false, false);

        Assert.Equal(["CHECK_PLATFORM"], actions);
    }

    [Fact]
    public void AMissingInvoiceWithoutADocumentLeavesTheReadCheckOnly()
    {
        var actions = InvoiceWorkspaceActionPolicy.Resolve(
            MarketplaceInvoiceStatus.NotInvoiced, false, null, false, false, false);

        Assert.Equal(["CHECK_PLATFORM"], actions);
    }

    [Fact]
    public void ExistingAcceptedFiscalDocumentAllowsDelivery()
    {
        var actions = InvoiceWorkspaceActionPolicy.Resolve(
            MarketplaceInvoiceStatus.NotInvoiced, true, InvoiceStatus.Accepted, true, false, false);

        Assert.Equal(["CHECK_PLATFORM", "DELIVER_EXISTING"], actions);
    }

    [Fact]
    public void ReadErrorPreventsDelivery()
    {
        var actions = InvoiceWorkspaceActionPolicy.Resolve(
            MarketplaceInvoiceStatus.NotInvoiced, true, InvoiceStatus.Accepted, true, false, true);

        Assert.Equal(["CHECK_PLATFORM"], actions);
    }

    [Fact]
    public void ManualDocumentCanOnlyBeDeliveredAfterMarketplaceAbsenceIsVerified()
    {
        var allowed = InvoiceWorkspaceActionPolicy.Resolve(
            MarketplaceInvoiceStatus.NotInvoiced, false, null, false, true, false);
        var blocked = InvoiceWorkspaceActionPolicy.Resolve(
            MarketplaceInvoiceStatus.Unknown, false, null, false, true, false);

        Assert.Equal(["CHECK_PLATFORM", "DELIVER_EXISTING"], allowed);
        Assert.Equal(["CHECK_PLATFORM"], blocked);
    }
}
