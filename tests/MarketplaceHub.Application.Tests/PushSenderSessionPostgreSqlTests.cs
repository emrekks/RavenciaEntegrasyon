using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Push;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A phone and the session that registered it: an ended session's phone gets nothing and goes, any other phone stays.
[Collection("postgres-integration")]
public sealed class PushSenderSessionPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IDisposable
{
    private readonly PushSenderWorld world = new(fixture);

    public void Dispose() => world.Dispose();

    // One person with a phone of an ended and one of a live session: only the live one's phone rings. The ended session's record may be gone.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APhoneOfAnEndedSessionGetsNothingAndIsRemoved(bool recordDeleted)
    {
        var tenant = await world.TenantAsync();
        var user = await world.MemberAsync(tenant);
        var session = await world.SessionAsync(tenant, user, SessionState.Revoked);
        var ended = await world.DeviceAsync(tenant, user, sessionId: session);
        var live = await world.DeviceAsync(tenant, user, sessionId: await world.SessionAsync(tenant, user));
        if (recordDeleted)
            await using (var db = world.Db()) await db.UserSessions.Where(x => x.Id == session).ExecuteDeleteAsync();
        await world.WriteAsync(world.OrderNotice(tenant));

        Assert.Equal(new PushPassResult(1, 1, 1, 0), await world.PassAsync());

        Assert.Equal(live.DeviceToken, Assert.Single(world.Apns.Calls).DeviceToken);
        Assert.Equal((false, true), (await world.DeviceExistsAsync(ended.Id), await world.DeviceExistsAsync(live.Id)));
        var line = Assert.Single(world.Log.Lines).Message;
        Assert.Contains("removed 1 phone(s)", line, StringComparison.Ordinal);
        Assert.DoesNotContain(ended.DeviceToken, line, StringComparison.OrdinalIgnoreCase);
    }

    [PostgreSqlFact]
    public async Task APhoneOfAnExpiredSessionOrOfNoneOnRecordStillGetsItsNotices()
    {
        var tenant = await world.TenantAsync();
        var user = await world.MemberAsync(tenant);
        var expired = await world.DeviceAsync(tenant, user, sessionId: await world.SessionAsync(tenant, user, expiresAt: world.Clock.Now.AddDays(-3)));
        var none = await world.DeviceAsync(tenant, user);
        await world.WriteAsync(world.OrderNotice(tenant));

        Assert.Equal(new PushPassResult(1, 2, 2, 0), await world.PassAsync());

        Assert.Equal(new[] { expired.DeviceToken, none.DeviceToken }.Order(StringComparer.Ordinal), world.Apns.Calls.Select(x => x.DeviceToken).Order(StringComparer.Ordinal));
        foreach (var phone in new[] { expired, none }) Assert.True(await world.DeviceExistsAsync(phone.Id));
    }

    [PostgreSqlFact]
    public async Task AnEndedSessionTakesNoOtherPersonsOrWorkspacesPhone()
    {
        var tenant = await world.TenantAsync();
        var (user, colleague) = (await world.MemberAsync(tenant), await world.MemberAsync(tenant));
        var other = await world.TenantAsync();
        await world.MemberAsync(other, userId: user);
        var ended = await world.DeviceAsync(tenant, user, sessionId: await world.SessionAsync(tenant, user, SessionState.Revoked));
        var colleagues = await world.DeviceAsync(tenant, colleague, sessionId: await world.SessionAsync(tenant, colleague));
        var elsewhere = await world.DeviceAsync(other, user, sessionId: await world.SessionAsync(other, user));
        var elsewhereEnded = await world.DeviceAsync(other, user, sessionId: await world.SessionAsync(other, user, SessionState.Revoked));

        // One tenant's turn is that tenant's phones only.
        await using (var db = world.Db()) Assert.Equal(1, await PushDeviceStore.RemoveOfEndedSessionsAsync(db, tenant, CancellationToken.None));

        Assert.False(await world.DeviceExistsAsync(ended.Id));
        foreach (var phone in new[] { colleagues, elsewhere, elsewhereEnded }) Assert.True(await world.DeviceExistsAsync(phone.Id));
    }

    // Eleven pushes are two rounds: the session ends during the first, so the second sends nothing and the next pass removes the phones.
    [PostgreSqlFact]
    public async Task ASessionEndedDuringThePassStopsTheRestOfItsPushes()
    {
        var tenant = await world.TenantAsync();
        var user = await world.MemberAsync(tenant);
        var session = await world.SessionAsync(tenant, user);
        for (var index = 0; index <= PushSender.Parallel; index++) await world.DeviceAsync(tenant, user, sessionId: session);
        await world.WriteAsync(world.OrderNotice(tenant));
        world.Apns.Answer = async (_, _) =>
        {
            await using var ending = world.Db();
            await ending.UserSessions.Where(x => x.Id == session).ExecuteUpdateAsync(set => set.SetProperty(x => x.State, SessionState.Revoked));
            return FakeApns.Reply(200);
        };

        Assert.Equal(new PushPassResult(1, 11, 10, 1), await world.PassAsync());
        Assert.Equal("NOT_WANTED", Assert.Single(await world.DeliveriesAsync(tenant), x => x.State == PushDeliveryStates.Dropped).LastErrorCode);

        await world.PassAsync();
        await using var db = world.Db();
        Assert.False(await db.PushDevices.AnyAsync(x => x.TenantId == tenant));
        Assert.Equal(10, world.Apns.Calls.Count);
    }

    // Signed in again on the phone after the pass found it: the new session is younger than the pass's first look, and the phone stays.
    [PostgreSqlFact]
    public async Task APhoneThatPassesToANewSessionMeanwhileStays()
    {
        var tenant = await world.TenantAsync();
        var user = await world.MemberAsync(tenant);
        var phone = await world.DeviceAsync(tenant, user, sessionId: await world.SessionAsync(tenant, user, SessionState.Revoked));
        await world.WriteAsync(world.OrderNotice(tenant));

        await using var registering = world.Db();
        await using var transaction = await registering.Database.BeginTransactionAsync();
        var backend = (await registering.Database.SqlQuery<int>($"""SELECT pg_backend_pid() AS "Value" """).ToListAsync())[0];
        await registering.Database.ExecuteSqlAsync($"""SELECT 1 FROM ops.push_devices WHERE "Id" = {phone.Id} FOR UPDATE""");
        var pass = world.PassAsync();
        await UntilAStatementWaitsForAsync(backend);
        await PushDeviceStore.RegisterAsync(registering, tenant, user, await world.SessionAsync(tenant, user), phone.DeviceToken, phone.Environment, world.Clock.Now, CancellationToken.None);
        await transaction.CommitAsync();

        Assert.Equal(new PushPassResult(1, 1, 1, 0), await pass);
        Assert.True(await world.DeviceExistsAsync(phone.Id));
    }

    private async Task UntilAStatementWaitsForAsync(int backend)
    {
        await using var db = world.Db();
        for (var until = DateTime.UtcNow.AddSeconds(10); DateTime.UtcNow < until; await Task.Delay(25))
            if ((await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE {backend} = ANY(pg_blocking_pids(pid))""").ToListAsync())[0] > 0) return;
        Assert.Fail("The pass did not wait for the registration.");
    }
}
