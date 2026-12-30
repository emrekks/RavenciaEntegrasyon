using MarketplaceHub.Api.Security;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// G5: operations users keep editing a connection, but only owners and administrators change what it does on the marketplace.
public sealed class ConnectionSettingsChangePolicyTests
{
    private static bool Touches(UpdateConnectionCommand command) =>
        ConnectionSettingsChangePolicy.TouchesProtectedSettings(command, currentExternalWrites: false, currentInvoiceCreation: true, currentInvoiceTracking: true);

    [Fact]
    public void ANameEditIsNotAProtectedChange()
    {
        Assert.False(Touches(new UpdateConnectionCommand("Yeni ad")));
        Assert.False(Touches(new UpdateConnectionCommand("Yeni ad", N11ShipmentTemplate: "Şablon", N11PreparingDay: 2)));
    }

    // L11-02: the audit line of a settings save names each changed setting, old → new.
    [Fact]
    public void TheAuditLineNamesEachChangedSetting()
    {
        var before = new ConnectionView(Guid.Empty, Guid.Empty, "N11", "PRODUCTION", "Ad", "1", "ACTIVE", "v1", null, null, null, true, false, 3, true, null, 3);
        Assert.Equal("", ConnectionAuditTrail.SettingChanges(before, before with { Version = 4 }));
        Assert.Equal("N11: dış yazma kapalı → açık; N11 hazırlık günü 3 → 5; N11 kargo şablonu boş → Depo.",
            ConnectionAuditTrail.SettingChanges(before, before with { ExternalWritesEnabled = true, N11PreparingDay = 5, N11ShipmentTemplate = "Depo" }));
        Assert.Equal("N11: fatura takibi açık → kapalı.", ConnectionAuditTrail.SettingChanges(before, before with { InvoiceTrackingEnabled = false }));
    }

    [Fact]
    public void ValuesSentBackUnchangedAreNotAChange()
    {
        Assert.False(Touches(new UpdateConnectionCommand("Ad", Environment: "production", ExternalStoreId: "store-1", ExternalWritesEnabled: false, InvoiceCreationEnabled: true, InvoiceTrackingEnabled: true)));
    }

    [Fact]
    public void WritesAndInvoicesAreProtected()
    {
        Assert.True(Touches(new UpdateConnectionCommand("Ad", ExternalWritesEnabled: true)));
        Assert.True(Touches(new UpdateConnectionCommand("Ad", InvoiceCreationEnabled: false)));
        Assert.True(Touches(new UpdateConnectionCommand("Ad", InvoiceTrackingEnabled: false)));
    }

    [Theory]
    [InlineData("OWNER", true)]
    [InlineData("ADMINISTRATOR", true)]
    [InlineData("OPERATIONS", false)]
    [InlineData("ACCOUNTING", false)]
    [InlineData("READONLY", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void OnlyOwnersAndAdministratorsAreElevated(string? role, bool elevated)
    {
        Assert.Equal(elevated, RoleAuthorizationMiddleware.IsElevated(role));
    }
}
