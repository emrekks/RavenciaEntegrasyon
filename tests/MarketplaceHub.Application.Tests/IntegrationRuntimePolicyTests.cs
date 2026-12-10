using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class IntegrationRuntimePolicyTests
{
    [Fact]
    public void AutomaticPriceInventoryWriteIsBlockedForStageEvenWhenSwitchesAreOn()
    {
        var connection = Connection("STAGE");
        var context = Context(IntegrationOperation.Automatic);

        Assert.False(IntegrationRuntimePolicy.AllowsExternalWrite(connection, context, globalWritesEnabled: true, connectionWritesEnabled: true));
    }

    [Fact]
    public void AutomaticPriceInventoryWriteRequiresBothSwitchesInProduction()
    {
        var connection = Connection("PRODUCTION");
        var context = Context(IntegrationOperation.Automatic);

        Assert.False(IntegrationRuntimePolicy.AllowsExternalWrite(connection, context, globalWritesEnabled: false, connectionWritesEnabled: true));
        Assert.False(IntegrationRuntimePolicy.AllowsExternalWrite(connection, context, globalWritesEnabled: true, connectionWritesEnabled: false));
        Assert.True(IntegrationRuntimePolicy.AllowsExternalWrite(connection, context, globalWritesEnabled: true, connectionWritesEnabled: true));
    }

    // Owner decision, 10 Dec 2026: with external writes off no call goes to a marketplace, a test environment included. The
    // whole table, on every platform: a manual write passes on an operational STAGE connection or an ACTIVE PRODUCTION one,
    // an automatic one on an ACTIVE PRODUCTION one only, and each of them only with both switches on.
    [Theory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("SHOPIFY")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    [InlineData("TRENDYOL_EFATURAM")]
    public void EveryEnvironmentNeedsBothWriteSwitchesForEveryWrite(string platformCode)
    {
        foreach (var environment in new[] { "STAGE", "PRODUCTION" })
            foreach (var operation in new[] { IntegrationOperation.Manual, IntegrationOperation.Automatic })
                foreach (var global in new[] { false, true })
                    foreach (var connectionSwitch in new[] { false, true })
                    {
                        var expected = global && connectionSwitch && (environment == "PRODUCTION" || operation == IntegrationOperation.Manual);
                        Assert.True(expected == IntegrationRuntimePolicy.AllowsExternalWrite(Connection(environment, platformCode), Context(operation), global, connectionSwitch),
                            $"{platformCode} {environment} {operation} global={global} connection={connectionSwitch}: expected {expected}");
                        Assert.True(expected == (operation == IntegrationOperation.Manual
                            ? IntegrationRuntimePolicy.AllowsManualWrite(Connection(environment, platformCode), Context(operation), global, connectionSwitch)
                            : IntegrationRuntimePolicy.AllowsExternalWrite(Connection(environment, platformCode), Context(operation), global, connectionSwitch)),
                            $"{platformCode} {environment} {operation} global={global} connection={connectionSwitch}: manual and general gate disagree");
                    }
    }

    // The PRODUCTION rows are what they were before the STAGE exception went: both switches and an ACTIVE connection.
    [Fact]
    public void ProductionWritesAreUnchanged()
    {
        foreach (var operation in new[] { IntegrationOperation.Manual, IntegrationOperation.Automatic })
            foreach (var status in new[] { "ACTIVE", "VERIFIED", "DRAFT" })
                foreach (var global in new[] { false, true })
                    foreach (var connectionSwitch in new[] { false, true })
                    {
                        var connection = Connection("PRODUCTION");
                        connection.Status = status;
                        var before = status == "ACTIVE" && global && connectionSwitch;
                        Assert.True(before == IntegrationRuntimePolicy.AllowsExternalWrite(connection, Context(operation), global, connectionSwitch),
                            $"PRODUCTION {status} {operation} global={global} connection={connectionSwitch}");
                    }
    }

    // STAGE keeps its own readiness rule (an operational connection: no last error, ACTIVE or VERIFIED); the switches come on top.
    [Theory]
    [InlineData("ACTIVE", null, true)]
    [InlineData("VERIFIED", null, true)]
    [InlineData("DRAFT", null, false)]
    [InlineData("ACTIVE", "CONNECTION_TEST_FAILED", false)]
    public void ARunningStageWriteStillNeedsAnOperationalConnectionAndBothSwitches(string status, string? lastErrorCode, bool operational)
    {
        var connection = Connection("STAGE");
        connection.Status = status;
        connection.LastErrorCode = lastErrorCode;

        Assert.Equal(operational, IntegrationRuntimePolicy.AllowsExternalWrite(connection, Context(IntegrationOperation.Manual), globalWritesEnabled: true, connectionWritesEnabled: true));
        Assert.False(IntegrationRuntimePolicy.AllowsExternalWrite(connection, Context(IntegrationOperation.Manual), globalWritesEnabled: false, connectionWritesEnabled: true));
        Assert.False(IntegrationRuntimePolicy.AllowsExternalWrite(connection, Context(IntegrationOperation.Manual), globalWritesEnabled: true, connectionWritesEnabled: false));
    }

    [Fact]
    public void OneTimeHepsiburadaInvoiceWriteIsNarrowAndDoesNotOpenGeneralWrites()
    {
        var connection = Connection("PRODUCTION", "HEPSIBURADA");
        var context = Context(IntegrationOperation.Manual) with
        {
            ConnectionId = connection.Id,
            IsOneTimeInvoiceDeliveryAuthorized = true,
            OneTimeInvoiceDeliveryOrderNumber = OneTimeInvoiceDeliveryPolicy.TargetOrderNumber
        };

        Assert.False(IntegrationRuntimePolicy.AllowsExternalWrite(connection, context, globalWritesEnabled: false, connectionWritesEnabled: false));
        Assert.True(IntegrationRuntimePolicy.AllowsOneTimeHepsiburadaInvoiceDelivery(connection, context, OneTimeInvoiceDeliveryPolicy.TargetOrderNumber));
        Assert.False(IntegrationRuntimePolicy.AllowsOneTimeHepsiburadaInvoiceDelivery(connection, context, "OTHER-ORDER"));
        Assert.False(IntegrationRuntimePolicy.AllowsOneTimeHepsiburadaInvoiceDelivery(connection, context with { Operation = IntegrationOperation.Automatic }, OneTimeInvoiceDeliveryPolicy.TargetOrderNumber));
        Assert.False(IntegrationRuntimePolicy.AllowsOneTimeHepsiburadaInvoiceDelivery(Connection("STAGE", "HEPSIBURADA"), context, OneTimeInvoiceDeliveryPolicy.TargetOrderNumber));
        Assert.False(IntegrationRuntimePolicy.AllowsOneTimeHepsiburadaInvoiceDelivery(Connection("PRODUCTION"), context, OneTimeInvoiceDeliveryPolicy.TargetOrderNumber));
        Assert.False(IntegrationRuntimePolicy.AllowsOneTimeHepsiburadaInvoiceDelivery(connection, context with { IsOneTimeInvoiceDeliveryAuthorized = false }, OneTimeInvoiceDeliveryPolicy.TargetOrderNumber));
    }

    [Theory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("SHOPIFY")]
    public void DedicatedInvoiceDeliveryPermissionDoesNotEnableOtherMarketplaceWrites(string platformCode)
    {
        var connection = Connection("PRODUCTION", platformCode);
        var context = Context(IntegrationOperation.Automatic) with
        {
            ConnectionId = connection.Id,
            IsAutomaticInvoiceMarketplaceDelivery = true
        };
        var stageConnection = Connection("STAGE", platformCode);
        stageConnection.Id = connection.Id;
        var verifiedConnection = Connection("PRODUCTION", platformCode);
        verifiedConnection.Id = connection.Id;
        verifiedConnection.Status = "VERIFIED";
        var shopifyConnection = Connection("PRODUCTION", "SHOPIFY");
        shopifyConnection.Id = connection.Id;

        Assert.False(IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDelivery(connection, context, invoiceMarketplaceDeliveryWritesEnabled: false));
        Assert.True(IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDelivery(connection, context, invoiceMarketplaceDeliveryWritesEnabled: true));
        Assert.False(IntegrationRuntimePolicy.AllowsExternalWrite(connection, context, globalWritesEnabled: false, connectionWritesEnabled: false));
        Assert.False(IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDelivery(connection, context with { IsAutomaticInvoiceMarketplaceDelivery = false }, invoiceMarketplaceDeliveryWritesEnabled: true));
        Assert.False(IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDelivery(connection, context with { ConnectionId = Guid.NewGuid() }, invoiceMarketplaceDeliveryWritesEnabled: true));
        Assert.False(IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDelivery(stageConnection, context, invoiceMarketplaceDeliveryWritesEnabled: true));
        Assert.False(IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDelivery(verifiedConnection, context, invoiceMarketplaceDeliveryWritesEnabled: true));
        Assert.True(IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDelivery(shopifyConnection, context, invoiceMarketplaceDeliveryWritesEnabled: true));
        Assert.False(IntegrationRuntimePolicy.AllowsExternalWrite(shopifyConnection, context, globalWritesEnabled: false, connectionWritesEnabled: false));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void AutomaticInvoiceDeliveryQueueRequiresBothWriteSwitches(
        bool globalWritesEnabled,
        bool invoiceMarketplaceDeliveryWritesEnabled,
        bool expected) =>
        Assert.Equal(expected, IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDeliveryQueue(
            globalWritesEnabled,
            invoiceMarketplaceDeliveryWritesEnabled));

    private static PlatformConnection Connection(string environment, string platformCode = "TRENDYOL") => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Guid.NewGuid(),
        PublicId = Guid.NewGuid(),
        PlatformCode = platformCode,
        Environment = environment,
        DisplayName = "Test",
        ExternalStoreId = "2738",
        Status = "ACTIVE",
        ApiVersion = "V2",
        LastErrorCode = null
    };

    private static AdapterContext Context(IntegrationOperation operation) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "test", "test", DateTimeOffset.UtcNow.AddMinutes(1), Operation: operation);
}
