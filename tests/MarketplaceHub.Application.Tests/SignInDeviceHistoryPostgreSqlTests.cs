using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Xunit;

namespace MarketplaceHub.Application.Tests;

[Collection("postgres-integration")]
public sealed class SignInDeviceHistoryPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);

    // L30-3: nobody signed in for 90 days, then an unknown device did.
    [PostgreSqlFact]
    public async Task AfterALongSilence_AnUnknownDeviceIsNew_AndAKnownOneIsNot()
    {
        await using var db = fixture.CreateContext();
        var (silent, first, active) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        SignedIn(db, silent, "old-phone", Now.AddDays(-200));
        SignedIn(db, active, "old-phone", Now.AddDays(-200));
        SignedIn(db, active, "laptop", Now.AddDays(-3));
        await db.SaveChangesAsync();

        Assert.True(await IsNewAsync(db, silent, "stranger"));
        Assert.False(await IsNewAsync(db, silent, "old-phone"));
        // Someone signed in lately: only the last 90 days count, as before.
        Assert.True(await IsNewAsync(db, active, "old-phone"));
        Assert.False(await IsNewAsync(db, active, "laptop"));
        // The first sign-in of an account only starts its history.
        Assert.False(await IsNewAsync(db, first, "stranger"));
    }

    private static Task<bool> IsNewAsync(AppDbContext db, Guid userId, string device) =>
        new SignInDeviceHistory(db).IsNewDeviceAsync(userId, Guid.CreateVersion7(), $"device={device};", Now - NewSignInNotice.Lookback, AuthAudit.LoginSucceeded, AuthAudit.MfaSucceeded, CancellationToken.None);

    private static void SignedIn(AppDbContext db, Guid userId, string device, DateTimeOffset at) => db.AuditLogs.Add(new AuditLog
    {
        Id = Guid.CreateVersion7(),
        ActorUserId = userId,
        Action = AuthAudit.LoginSucceeded,
        TargetType = "SESSION",
        TargetId = Guid.CreateVersion7().ToString("D"),
        Outcome = "SUCCEEDED",
        Reason = $"device={device};",
        CorrelationId = "t",
        CreatedAt = at
    });
}
