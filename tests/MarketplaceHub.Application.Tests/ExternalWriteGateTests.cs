using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// One table for the two write rules the adapters use (see ExternalWriteGate). ADAPTOR-DIGER-9 (owner, 16 Nov 2026): a
// VERIFIED production connection writes under neither rule (it used to under the n11/Pazarama/PTT AVM rule); the one
// difference left is that a manual write to an operational STAGE connection passes the runtime rule only, with both
// switches on (the generic "X" rows below; no environment skips the switches since 10 Dec 2026, see the second table).
public sealed class ExternalWriteGateTests
{
    private const string On = """{"ExternalWritesEnabled":true}""";
    private const string Off = """{"ExternalWritesEnabled":false}""";

    [Theory]
    //          environment   status      global  settings  manual  production  runtime
    [InlineData("PRODUCTION", "ACTIVE", true, On, false, true, true)]
    [InlineData("PRODUCTION", "ACTIVE", true, On, true, true, true)]
    [InlineData("PRODUCTION", "VERIFIED", true, On, false, false, false)]
    [InlineData("PRODUCTION", "VERIFIED", true, On, true, false, false)]
    [InlineData("PRODUCTION", "ACTIVE", false, On, false, false, false)]
    [InlineData("PRODUCTION", "ACTIVE", true, Off, false, false, false)]
    [InlineData("PRODUCTION", "ACTIVE", true, "bozuk", false, false, false)]
    [InlineData("PRODUCTION", "DRAFT", true, On, true, false, false)]
    [InlineData("STAGE", "VERIFIED", false, Off, true, false, false)]
    [InlineData("STAGE", "VERIFIED", true, On, true, false, true)]
    [InlineData("STAGE", "VERIFIED", true, On, false, false, false)]
    public void BothRulesAnswerAsTheAdaptersDid(string environment, string status, bool global, string settings, bool manual, bool production, bool runtime)
    {
        var connection = new PlatformConnection { Id = Guid.NewGuid(), Environment = environment, Status = status, SettingsJson = settings, PlatformCode = "X", DisplayName = "X", ExternalStoreId = "1", ApiVersion = "V1" };
        var context = new AdapterContext(Guid.NewGuid(), connection.Id, "c", "k", DateTimeOffset.UtcNow.AddMinutes(1), Operation: manual ? IntegrationOperation.Manual : IntegrationOperation.Automatic);

        Assert.Equal(production, ExternalWriteGate.AllowsProductionWrite(connection, global));
        Assert.Equal(runtime, ExternalWriteGate.AllowsRuntimeWrite(connection, context, global));
    }

    // Owner decision, 10 Dec 2026: Hepsiburada's test environment (SIT) meets the write switches like a live connection, for a
    // manual write as for an automatic one, and so does Trendyol's test environment; every Hepsiburada adapter write asks this one rule (the architecture guard keeps
    // the adapter from reading the environment itself).
    [Theory]
    //          platform       environment  status      global  settings  manual  runtime
    [InlineData("HEPSIBURADA", "STAGE", "VERIFIED", false, Off, true, false)]
    [InlineData("HEPSIBURADA", "STAGE", "ACTIVE", false, On, true, false)]
    [InlineData("HEPSIBURADA", "STAGE", "ACTIVE", true, Off, true, false)]
    [InlineData("HEPSIBURADA", "STAGE", "ACTIVE", true, "bozuk", true, false)]
    [InlineData("HEPSIBURADA", "STAGE", "ACTIVE", true, On, true, true)]
    [InlineData("HEPSIBURADA", "STAGE", "VERIFIED", true, On, true, true)]
    [InlineData("HEPSIBURADA", "STAGE", "ACTIVE", true, On, false, false)]
    [InlineData("HEPSIBURADA", "PRODUCTION", "ACTIVE", false, On, true, false)]
    [InlineData("HEPSIBURADA", "PRODUCTION", "ACTIVE", true, Off, true, false)]
    [InlineData("HEPSIBURADA", "PRODUCTION", "ACTIVE", true, On, true, true)]
    [InlineData("TRENDYOL", "STAGE", "VERIFIED", false, Off, true, false)]
    [InlineData("TRENDYOL", "STAGE", "VERIFIED", true, Off, true, false)]
    [InlineData("TRENDYOL", "STAGE", "VERIFIED", false, On, true, false)]
    [InlineData("TRENDYOL", "STAGE", "VERIFIED", true, On, true, true)]
    [InlineData("TRENDYOL", "STAGE", "VERIFIED", false, Off, false, false)]
    public void EveryTestEnvironmentNeedsBothSwitches(string platform, string environment, string status, bool global, string settings, bool manual, bool runtime)
    {
        var connection = new PlatformConnection { Id = Guid.NewGuid(), Environment = environment, Status = status, SettingsJson = settings, PlatformCode = platform, DisplayName = "X", ExternalStoreId = "1", ApiVersion = "V1" };
        var context = new AdapterContext(Guid.NewGuid(), connection.Id, "c", "k", DateTimeOffset.UtcNow.AddMinutes(1), Operation: manual ? IntegrationOperation.Manual : IntegrationOperation.Automatic);

        Assert.Equal(runtime, ExternalWriteGate.AllowsRuntimeWrite(connection, context, global));
    }

    [Fact]
    public void TheSwitchesAreReadStrictly()
    {
        Assert.True(ExternalWriteGate.ConnectionWritesEnabled(On));
        Assert.False(ExternalWriteGate.ConnectionWritesEnabled("""{"ExternalWritesEnabled":"true"}"""));
        Assert.False(ExternalWriteGate.ConnectionWritesEnabled("{}"));
        Assert.False(ExternalWriteGate.GlobalWritesEnabled(new ConfigurationBuilder().Build()));
        Assert.True(ExternalWriteGate.GlobalWritesEnabled(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [ExternalWriteGate.GlobalFlag] = "true" }).Build()));
    }
}
