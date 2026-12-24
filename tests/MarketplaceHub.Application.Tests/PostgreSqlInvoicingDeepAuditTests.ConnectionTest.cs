using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    // A failed E-Faturam connection test takes the connection out of use only when the credential was refused; a test that did not reach
    // E-Faturam, or was answered with something else, is recorded and leaves the working connection as it was.
    [PostgreSqlTheory]
    [InlineData(AdapterErrorClass.TransientNetwork, "ACTIVE")]
    [InlineData(AdapterErrorClass.Remote5xx, "ACTIVE")]
    [InlineData(AdapterErrorClass.RateLimit, "ACTIVE")]
    [InlineData(AdapterErrorClass.Validation, "ACTIVE")]
    [InlineData(AdapterErrorClass.Authentication, "DRAFT")]
    // The panel's own recovery test never takes the connection out of use.
    [InlineData(AdapterErrorClass.Authentication, "ACTIVE", "auto-recovery")]
    public async Task AFailedConnectionTestTakesTheConnectionOutOfUseOnlyWhenTheCredentialWasRefused(AdapterErrorClass error, string expected, string trigger = "user")
    {
        var seed = NewUnsentSeed($"conn-test-{error}-{trigger}");
        seed.Provider.Status = "ACTIVE";
        seed.Provider.LastSuccessAt = fixture.Now.AddDays(-1);
        seed.Provider.LastErrorCode = "EFATURAM_TIMEOUT";
        await SeedAsync(seed, _ => { });
        try
        {
            var provider = new ScriptedProvider { TestError = new(error, "TEST_ERROR", "Test yapılamadı.", null, null, null) };
            await using (var db = fixture.CreateContext())
            {
                var result = await InvoicingJobProcessorGraph.Create(db, provider, UnverifiedRead(), null!, fixture.TimeProvider, new ConfigurationBuilder().Build(), new EphemeralDataProtectionProvider())
                    .ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.ConnectionTest, $$"""{"trigger":"{{trigger}}"}""", "conn-test", CancellationToken.None);
                Assert.Equal((false, "TEST_ERROR"), (result.Succeeded, result.ErrorCode));
            }
            await using var verification = fixture.CreateContext();
            var stored = await verification.PlatformConnections.SingleAsync(item => item.Id == seed.Provider.Id);
            Assert.Equal((expected, expected == "ACTIVE", "TEST_ERROR", error.ToString()), (stored.Status, stored.LastSuccessAt is not null, stored.LastErrorCode, stored.LastErrorClass));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }
}
